using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

[assembly: AssemblyTitle("路舟")]
[assembly: AssemblyDescription("OpenWrt / iStoreOS / ImmortalWrt / FanchmWrt 启动介质制作")]
[assembly: AssemblyVersion("0.5.7.0")]
[assembly: AssemblyFileVersion("0.5.7.0")]

namespace RouterFirmwareInstaller
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--write-media") return MediaWorker.Run(args[1]);
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            AppContext.SetSwitch("Switch.System.Windows.DoNotUsePresentationDpiCapabilityTier2OrGreater", false);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            try
            {
                using (var files = new FirmwareFiles())
                    application.Run(new InstallerWindow(FirmwareCatalog.Load(), files).Window);
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "无法启动软路由固件安装器", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    internal sealed class InstallerWindow
    {
        private static readonly string[] CommonIstore = { "r4s", "x86_64", "rpi5", "r4s-1g", "r6s" };
        private readonly FirmwareCatalog catalog;
        private readonly FirmwareFiles files;
        private readonly TextBox search;
        private readonly ListBox devices;
        private readonly ListBox images;
        private readonly RadioButton[] sourceTabs;
        private readonly CheckBox confirmed;
        private readonly Button download;
        private readonly Button import;
        private readonly Button write;
        private readonly ComboBox media;
        private readonly Border dropZone;
        private Brush accent;
        private Brush muted;
        private Brush ink;
        private Brush error;
        private Brush success;
        private CancellationTokenSource request;
        private string readyImage;
        private bool writing;
        private bool writeComplete;
        private bool ejecting;
        private bool ejected;
        private MediaDisk completedDisk;
        private bool detectingMedia;
        private string mediaProblem;
        private bool updating;
        private int percentage;
        private RadioButton alternateTab;
        private string currentTheme = "midnight";
        private bool sshHostEdited;

        public Window Window { get; private set; }

        public InstallerWindow(FirmwareCatalog catalog, FirmwareFiles files)
        {
            this.catalog = catalog;
            this.files = files;
            using (var layout = OpenResource("InstallerLayout")) Window = (Window)XamlReader.Load(layout);
            Window.Resources["UiTypeface"] = new FontFamily(new Uri("pack://application:,,,/"),
                "Microsoft YaHei, Microsoft YaHei UI, /RouterFirmwareInstaller;component/fonts/#Router Firmware Sans, Segoe UI");
            using (var logo = OpenResource("InstallerLogo"))
            {
                var mark = BitmapFrame.Create(logo, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Get<System.Windows.Controls.Image>("BrandMark").Source = mark;
                Window.Icon = mark;
            }
            accent = (Brush)Window.FindResource("Accent");
            muted = (Brush)Window.FindResource("Muted");
            ink = (Brush)Window.FindResource("Ink");
            error = (Brush)Window.FindResource("Error");
            success = (Brush)Window.FindResource("Success");
            search = Get<TextBox>("SearchBox");
            devices = Get<ListBox>("DeviceList");
            images = Get<ListBox>("ImageList");
            sourceTabs = new[] { Get<RadioButton>("IstoreTab"), Get<RadioButton>("OpenWrtTab"), Get<RadioButton>("ImmortalWrtTab"), Get<RadioButton>("FanchmWrtTab") };
            sourceTabs[0].Tag = catalog.istore;
            sourceTabs[1].Tag = catalog.openwrt;
            sourceTabs[2].Tag = catalog.immortalwrt;
            sourceTabs[3].Tag = catalog.fanchmwrt;
            confirmed = Get<CheckBox>("Confirmed");
            download = Get<Button>("DownloadButton");
            import = Get<Button>("ImportButton");
            write = Get<Button>("WriteButton");
            media = Get<ComboBox>("MediaList");
            dropZone = Get<Border>("PreparePanel");

            BindEvents();
            ApplyTheme(LoadSavedTheme());
            Label("CatalogStamp").Text = "目录快照  " + catalog.generated.Substring(0, 10);
            RefreshDevices(false);
        }

        private FirmwareSource Source { get { return (FirmwareSource)sourceTabs.First(tab => tab.IsChecked == true).Tag; } }
        private FirmwareDevice Device { get { var row = devices.SelectedItem as DeviceRow; return row == null ? null : row.Device; } }
        private FirmwareImage Image { get { var row = images.SelectedItem as ImageRow; return row == null ? null : row.Image; } }
        private bool Busy { get { return request != null || writing || ejecting; } }
        private string Boot { get { return Get<RadioButton>("UefiOption").IsChecked == true ? "uefi" :
            Get<RadioButton>("BiosOption").IsChecked == true ? "bios" : ""; } }

        internal T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private TextBlock Label(string name) { return Get<TextBlock>(name); }
        private void Show(string name, bool visible) { Get<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        private static Stream OpenResource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

        private void BindEvents()
        {
            Window.SourceInitialized += (sender, args) =>
            {
                var handle = new WindowInteropHelper(Window).Handle;
                int darkMode = IsDarkTheme(currentTheme) ? 1 : 0;
                DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int));
            };
            Get<Grid>("LayoutRoot").SizeChanged += (sender, args) =>
            {
                var grid = (ColumnDefinition)Window.FindName("CatalogColumn");
                grid.Width = new GridLength(args.NewSize.Width < 1040 ? 320 : 380);
            };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Busy)
                {
                    search.Focus(); search.SelectAll(); args.Handled = true;
                }
            };
            Window.Closing += (sender, args) =>
            {
                if (!Busy) return;
                args.Cancel = true;
                if (request != null) request.Cancel();
                SetStatus(request != null ? "正在取消镜像准备。" :
                    ejecting ? "正在请求 Windows 安全弹出。" : "请等待介质写入和校验结束。", muted);
            };
            foreach (var tab in sourceTabs) tab.Checked += (sender, args) => RefreshDevices(false);
            search.TextChanged += (sender, args) => RefreshDevices(true);
            search.PreviewKeyDown += SearchKeyDown;
            Get<Button>("ClearSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            Get<Button>("SwitchSource").Click += (sender, args) =>
            {
                if (alternateTab != null) alternateTab.IsChecked = true;
                search.Focus();
            };
            Get<Button>("R4SShortcut").Click += (sender, args) => SearchFor("R4S");
            Get<Button>("X86Shortcut").Click += (sender, args) => SearchFor("x86/64");
            devices.SelectionChanged += (sender, args) => { if (!updating) SelectDevice(); };
            Get<RadioButton>("UefiOption").Checked += (sender, args) => { if (!updating) RefreshImages(); };
            Get<RadioButton>("BiosOption").Checked += (sender, args) => { if (!updating) RefreshImages(); };
            images.SelectionChanged += (sender, args) => { if (!updating) { ResetFirstBoot(); ResetPreparation(); } };
            confirmed.Checked += (sender, args) => UpdateActions();
            confirmed.Unchecked += (sender, args) => UpdateActions();
            media.SelectionChanged += (sender, args) =>
            {
                confirmed.IsChecked = false;
                if (!writing) Show("MediaProgressRow", false);
                UpdateActions();
            };
            Get<Button>("RefreshMedia").Click += async (sender, args) => await RefreshMediaAsync();
            Get<Button>("EjectMedia").Click += async (sender, args) => await EjectCompletedAsync();
            Get<Button>("RepeatWrite").Click += async (sender, args) =>
            {
                if (Busy || !writeComplete) return;
                ResetCompletion();
                media.ItemsSource = null;
                SetStatus("请选择要写入的介质。", muted);
                await RefreshMediaAsync();
            };
            Get<Button>("GuideButton").Click += (sender, args) => OpenGuide();
            Get<Button>("AboutButton").Click += (sender, args) => ShowAbout();
            Get<Button>("ThemeButton").Click += (sender, args) => ShowThemeMenu();
            Get<Button>("DownloadsButton").Click += (sender, args) => ShowDownloads();
            Get<RadioButton>("FlashModeTab").Checked += (sender, args) => SwitchAppMode(false);
            Get<RadioButton>("SshModeTab").Checked += (sender, args) => SwitchAppMode(true);
            Get<Button>("SshConnectButton").Click += (sender, args) => LaunchSsh();
            Get<Button>("SshCopyButton").Click += (sender, args) => CopySshCommand();
            Get<TextBox>("SshHost").TextChanged += (sender, args) => { if (!updating) sshHostEdited = true; };
            Get<Button>("WinMinButton").Click += (sender, args) => Window.WindowState = WindowState.Minimized;
            Get<Button>("WinMaxButton").Click += (sender, args) => Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            Get<Button>("WinCloseButton").Click += (sender, args) => Window.Close();
            Window.StateChanged += (sender, args) => { var icon = Get<System.Windows.Shapes.Path>("WinMaxIcon"); icon.Data = Geometry.Parse(Window.WindowState == WindowState.Maximized ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z" : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z"); };
            Get<Button>("GotoSshFromImage").Click += (sender, args) => { Get<RadioButton>("SshModeTab").IsChecked = true; };
            Get<Button>("GotoSshFromComplete").Click += (sender, args) => { Get<RadioButton>("SshModeTab").IsChecked = true; };
            Get<Button>("ExportImageButton").Click += async (sender, args) => await ExportImageAsync();
            Get<Button>("SshProbeButton").Click += async (sender, args) => await ProbeSshAsync();
            Get<Button>("SshAutoRunButton").Click += async (sender, args) => await RunSshInitAsync(false, false);
            Get<Button>("SshPreflightButton").Click += async (sender, args) => await RunSshInitAsync(true, false);
            Get<Button>("SshCopyInitButton").Click += async (sender, args) => await RunSshInitAsync(false, true);
            Get<Button>("FirstBootToggle").Click += (sender, args) =>
            {
                bool expand = Get<StackPanel>("FirstBootFields").Visibility != Visibility.Visible;
                Show("FirstBootFields", expand);
                UpdateActions();
                if (expand)
                {
                    var address = Get<TextBox>("FirstBootAddress");
                    address.Focus();
                    address.BringIntoView();
                }
            };
            Get<TextBox>("FirstBootAddress").TextChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("FirstBootPassword").PasswordChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("FirstBootConfirmation").PasswordChanged += (sender, args) => UpdateActions();
            var pppoe = Get<CheckBox>("FirstBootPppoe");
            pppoe.Checked += (sender, args) => { Show("PppoeCredentials", true); UpdateActions(); };
            pppoe.Unchecked += (sender, args) =>
            {
                Show("PppoeCredentials", false);
                Get<TextBox>("PppoeUser").Clear();
                Get<PasswordBox>("PppoePassword").Clear();
                UpdateActions();
            };
            Get<TextBox>("PppoeUser").TextChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("PppoePassword").PasswordChanged += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootEth0Wan").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootEth0Wan").Unchecked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootHttps").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootHttps").Unchecked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootExpandDisk").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootExpandDisk").Unchecked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootZhCn").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootZhCn").Unchecked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootTempMonitor").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootTempMonitor").Unchecked += (sender, args) => UpdateActions();
            var openBox = Get<CheckBox>("FirstBootOpenBox");
            openBox.Checked += (sender, args) => { Show("OpenBoxPortRow", true); UpdateActions(); };
            openBox.Unchecked += (sender, args) => { Show("OpenBoxPortRow", false); UpdateActions(); };
            Get<TextBox>("OpenBoxPort").TextChanged += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootOpenClash").Checked += (sender, args) => UpdateActions();
            Get<CheckBox>("FirstBootOpenClash").Unchecked += (sender, args) => UpdateActions();
            download.Click += async (sender, args) => await PrepareAsync(null);
            import.Click += async (sender, args) =>
            {
                var picker = new OpenFileDialog { Title = "选择固件镜像", Filter = "磁盘镜像 (*.img;*.img.gz)|*.img;*.img.gz|所有文件 (*.*)|*.*" };
                if (picker.ShowDialog(Window) == true) await PrepareAsync(picker.FileName);
            };
            write.Click += async (sender, args) => await WriteAsync();
            Get<Button>("CancelButton").Click += (sender, args) => { if (request != null) request.Cancel(); };
            dropZone.DragEnter += HighlightDrop;
            dropZone.DragOver += HighlightDrop;
            dropZone.DragLeave += (sender, args) => SetDropHighlight(false);
            dropZone.Drop += HandleDrop;
            Get<Grid>("ProgressTrack").SizeChanged += (sender, args) => RenderProgress(false);
        }

        private void SearchFor(string query)
        {
            search.Text = query;
            search.Focus();
            search.SelectAll();
        }

        private void SearchKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape) { search.Clear(); args.Handled = true; return; }
            if ((args.Key != Key.Enter && args.Key != Key.Down) || devices.Items.Count == 0) return;
            if (devices.SelectedIndex < 0) devices.SelectedIndex = 0;
            devices.ScrollIntoView(devices.SelectedItem);
            devices.UpdateLayout();
            var item = devices.ItemContainerGenerator.ContainerFromItem(devices.SelectedItem) as ListBoxItem;
            if (item != null) item.Focus();
            args.Handled = true;
        }

        private void RefreshDevices(bool keepSelection)
        {
            var previous = Device;
            var query = search.Text.Trim();
            var source = Source;
            var matches = source.Search(query);
            if (query.Length == 0 && source == catalog.istore)
                matches = matches.OrderBy(device =>
                {
                    int index = Array.IndexOf(CommonIstore, device.id);
                    return index < 0 ? CommonIstore.Length : index;
                });
            var found = matches.Select(device => new DeviceRow(device, source == catalog.istore)).ToArray();
            alternateTab = query.Length > 0 && found.Length == 0 ? sourceTabs.FirstOrDefault(tab =>
                tab.Tag != source && ((FirmwareSource)tab.Tag).Search(query).Any()) : null;
            Show("SearchHint", search.Text.Length == 0);
            Show("SearchShortcut", search.Text.Length == 0);
            Show("ClearSearch", search.Text.Length > 0);
            Label("SearchCount").Text = String.Format(query.Length == 0 ? "全部 {0:N0} 个型号" : "找到 {0:N0} 个型号", found.Length);
            Show("NoMatches", found.Length == 0);
            if (found.Length == 0 && source == catalog.fanchmwrt && (source.devices == null || source.devices.Length == 0))
                Label("NoMatches").Text = "尚未索引 FanchmWrt 目录。请联网运行 python update_catalog.py --only fanchmwrt 更新，或直接访问 https://download.ttcoder.cn/ 。";
            else if (found.Length == 0)
                Label("NoMatches").Text = "试试设备标签上的型号，例如 R4S、H68K 或 N100。";
            Show("SwitchSource", alternateTab != null);
            if (alternateTab != null)
                Get<Button>("SwitchSource").Content = "在 " + ((FirmwareSource)alternateTab.Tag).Name + " 查看";
            updating = true;
            try
            {
                devices.ItemsSource = found;
                if (keepSelection) devices.SelectedItem = found.FirstOrDefault(row => row.Device == previous);
            }
            finally { updating = false; }
            if (found.Length != 0) devices.ScrollIntoView(devices.SelectedItem ?? found[0]);
            SyncSshHostDefault();
            if (previous != Device || Device == null) SelectDevice();
        }

        private void SelectDevice()
        {
            var device = Device;
            SyncWorkspaceVisibility();
            updating = true;
            try
            {
                Get<RadioButton>("UefiOption").IsChecked = false;
                Get<RadioButton>("BiosOption").IsChecked = false;
            }
            finally { updating = false; }
            if (device != null)
            {
                Label("ModelTitle").Text = device.Name;
                var source = Source;
                Get<Button>("GuideButton").Content = source == catalog.immortalwrt ? "官方固件选择器" : source == catalog.fanchmwrt ? "打开下载站" : "官方安装说明";
                Label("ModelDetails").Text = String.Join("  ·  ", new[] { source.Name,
                    DeviceRow.Platform(device), device.variants == null ? null : String.Join(" / ", device.variants) }
                    .Where(value => !String.IsNullOrWhiteSpace(value)));
                Show("BootPanel", device.IsX86);
            }
            RefreshImages();
        }

        private void RefreshImages()
        {
            var device = Device;
            var available = device == null ? new FirmwareImage[0] : device.StartupImages(Boot, Source == catalog.istore).ToArray();
            bool compareFormats = available.Any(image => image.filesystem == "squashfs") &&
                available.Any(image => image.filesystem == "ext4");
            var candidates = available.Select(image => new ImageRow(image, Source.version, compareFormats, device.IsX86, Source.DefaultInfo)).ToArray();
            updating = true;
            try
            {
                images.ItemsSource = candidates;
                if (candidates.Length == 1) images.SelectedIndex = 0;
            }
            finally { updating = false; }
            Show("ImageList", candidates.Length > 0);
            Show("WritePanel", candidates.Length > 0);
            Label("ImageHeading").Text = candidates.Length == 0 && device != null && !device.IsX86 ? "安装资料" : "启动镜像";
            Label("ImageHelp").Text = device == null ? "" : device.IsX86 && Boot.Length == 0 ? "选择目标机器的启动方式后查看镜像。" :
                candidates.Length == 0 ? "此型号请按官方安装说明准备镜像和介质。" :
                candidates.Length > 1 && !compareFormats ? "选择适合目标设备的镜像。" : "";
            Show("ImageHelp", Label("ImageHelp").Text.Length > 0);
            Label("MediaHint").Text = candidates.Length == 0 || device == null ? "" : device.installNote ?? (device.IsX86 ?
                "介质  ·  USB 闪存盘。写完后用目标机器从 U 盘启动。" : "介质  ·  TF 卡和读卡器。写完后断电插卡，再给设备上电。");
            ResetFirstBoot();
            ResetPreparation();
        }

        private void ResetFirstBoot()
        {
            // A preset belongs to the selected image and hardware.
            Get<TextBox>("FirstBootAddress").Clear();
            Get<PasswordBox>("FirstBootPassword").Clear();
            Get<PasswordBox>("FirstBootConfirmation").Clear();
            Get<CheckBox>("FirstBootPppoe").IsChecked = false;
            Get<CheckBox>("FirstBootEth0Wan").IsChecked = false;
            Get<CheckBox>("FirstBootHttps").IsChecked = false;
            Get<CheckBox>("FirstBootExpandDisk").IsChecked = false;
            Get<CheckBox>("FirstBootZhCn").IsChecked = false;
            Get<CheckBox>("FirstBootTempMonitor").IsChecked = false;
            Get<CheckBox>("FirstBootOpenBox").IsChecked = false;
            Get<TextBox>("OpenBoxPort").Text = "3036";
            Show("OpenBoxPortRow", false);
            Get<CheckBox>("FirstBootOpenClash").IsChecked = false;
            Show("FirstBootBroadband", FirstBootImage.SupportsPppoe(Image));
            Show("FirstBootOpenWrtExtras", Source == catalog.openwrt);
            Show("FirstBootFields", false);
            bool fbSupported = FirstBootImage.Supports(Image);
            Show("FirstBootPane", fbSupported);
            Show("FirstBootUnavailablePane", Image != null && !fbSupported);
        }

        internal bool TryReadFirstBoot(out FirstBootSettings settings, out string problem)
        {
            settings = null;
            problem = null;
            if (!FirstBootImage.Supports(Image)) return true;
            try
            {
                var entered = FirstBootSettings.Parse(Get<TextBox>("FirstBootAddress").Text,
                    Get<PasswordBox>("FirstBootPassword").Password, Get<PasswordBox>("FirstBootConfirmation").Password);
                if (FirstBootImage.SupportsPppoe(Image) && Get<CheckBox>("FirstBootPppoe").IsChecked == true)
                    entered.SetPppoe(Get<TextBox>("PppoeUser").Text, Get<PasswordBox>("PppoePassword").Password);
                entered.SetNetworkOptions(
                    Get<CheckBox>("FirstBootEth0Wan").IsChecked == true,
                    Get<CheckBox>("FirstBootHttps").IsChecked == true);
                if (Source == catalog.openwrt)
                {
                    entered.SetOpenWrtExtras(
                        Get<CheckBox>("FirstBootExpandDisk").IsChecked == true,
                        Get<CheckBox>("FirstBootZhCn").IsChecked == true,
                        Get<CheckBox>("FirstBootTempMonitor").IsChecked == true,
                        Get<CheckBox>("FirstBootOpenBox").IsChecked == true,
                        Get<TextBox>("OpenBoxPort").Text,
                        Get<CheckBox>("FirstBootOpenClash").IsChecked == true);
                }
                if (!entered.IsEmpty) settings = entered;
                return true;
            }
            catch (FormatException failure) { problem = failure.Message; return false; }
        }

        private bool RenderFirstBoot()
        {
            FirstBootSettings settings;
            string problem;
            bool valid = TryReadFirstBoot(out settings, out problem);
            bool expanded = Get<StackPanel>("FirstBootFields").Visibility == Visibility.Visible;
            var toggle = Get<Button>("FirstBootToggle");
            toggle.Content = expanded ? "首次启动设置　收起" :
                !valid ? "首次启动设置　需要修改" : settings != null ? "首次启动设置　已填写" :
                FirstBootImage.SupportsPppoe(Image) ? "首次启动设置 · 内网与宽带拨号" : "首次启动设置 · 内网地址与密码";
            System.Windows.Automation.AutomationProperties.SetName(toggle, toggle.Content.ToString());
            var feedback = Label("FirstBootFeedback");
            feedback.Foreground = valid ? (settings == null ? muted : success) : error;
            feedback.Text = !valid ? problem : settings == null ? "留空的项目使用固件默认值。密码在本机转成带盐哈希。" :
                FirstBootSummary(settings);
            return valid;
        }

        private static string FirstBootSummary(FirstBootSettings settings)
        {
            return String.Join("  ·  ", new[] {
                settings.ManageUrl.Length == 0 ? null : "新后台 " + settings.ManageUrl,
                settings.HasPassword ? "首次启动时更新后台密码" : null,
                settings.HasPppoe ? "已预设宽带拨号" : null,
                settings.Eth0AsWan ? "eth0 设为 WAN" : null,
                settings.UseHttps ? "HTTPS 访问后台" : null,
                settings.ExpandDisk ? "磁盘扩容" : null,
                settings.InstallZhCn ? "中文语言包" : null,
                settings.InstallTempMonitor ? "温度监控" : null,
                settings.InstallOpenBox ? "Open-Box:" + settings.OpenBoxPort : null,
                settings.InstallOpenClash ? "OpenClash" : null
            }.Where(line => line != null));
        }

        private void ResetPreparation()
        {
            readyImage = null;
            ResetCompletion();
            media.ItemsSource = null;
            mediaProblem = null;
            Show("MediaProgressRow", false);
            confirmed.IsChecked = false;
            Show("PreparePanel", Image != null);
            Show("PrepareProgressRow", false);
            SetProgress(0, false);
            SetStatus(Device == null ? "选择设备开始制作。" : Image == null ? "选择适用的启动镜像。" : "可以下载镜像，也可以校验本地文件。", muted);
            UpdateActions();
        }

        private void ResetCompletion()
        {
            writeComplete = false;
            ejected = false;
            completedDisk = null;
            Show("EjectStatus", false);
        }

        private void UpdateActions()
        {
            bool idle = !Busy;
            bool hasImage = Image != null;
            bool validated = readyImage != null;
            bool selectedMedia = media.SelectedItem is MediaDisk;
            Get<Grid>("CatalogPane").IsEnabled = idle;
            Get<StackPanel>("BootPanel").IsEnabled = idle;
            Get<Border>("FirstBootPane").IsEnabled = idle;
            images.IsEnabled = idle;
            download.IsEnabled = import.IsEnabled = idle && hasImage;
            Show("WriteHint", !writeComplete);
            Show("MediaControls", validated && !writeComplete);
            Show("WriteComplete", writeComplete);
            media.IsEnabled = idle && validated && !writeComplete && !detectingMedia && media.HasItems;
            Get<Button>("RefreshMedia").IsEnabled = idle && validated && !writeComplete && !detectingMedia;
            var eject = Get<Button>("EjectMedia");
            eject.IsEnabled = idle && completedDisk != null && !ejected;
            eject.Content = ejected ? "已安全弹出" : ejecting ? "正在弹出…" : "安全弹出";
            Get<Button>("RepeatWrite").IsEnabled = idle && writeComplete;
            confirmed.IsEnabled = media.IsEnabled && selectedMedia;
            bool presetValid = RenderFirstBoot();
            write.IsEnabled = confirmed.IsEnabled && confirmed.IsChecked == true && presetValid;
            var exportBtn = Get<Button>("ExportImageButton");
            exportBtn.IsEnabled = idle && validated && presetValid && !writeComplete;
            Show("CancelButton", request != null);
            download.Content = request != null ? "正在准备…" : validated ? "重新校验" : "下载并校验";
            download.Style = (Style)Window.FindResource(validated ? typeof(Button) : (object)"Primary");
            import.Content = validated ? "更换本地镜像" : "选择本地文件";
            write.Content = writing ? "制作中…" : "开始写入";
            Label("WriteHint").Text = !validated ? "镜像通过 SHA-256 后可写入。" : !presetValid ? "请修正首次启动设置。" :
                detectingMedia ? "正在检测 U 盘和 TF 卡…" : mediaProblem ??
                (media.HasItems ? "请选择目标 U 盘或 TF 卡，或点「导出映像文件…」保存用于内置硬盘/虚拟机。" : "未发现可写的 U 盘或 TF 卡（插入后点刷新，或直接点「导出映像文件…」保存用于内置硬盘/闪存）。");
            Label("TargetStage").Foreground = Device == null ? accent : ink;
            Label("ImageStage").Foreground = Device == null ? muted : validated ? ink : accent;
            Label("MediaStage").Foreground = writeComplete ? success : validated ? accent : muted;
            SetDropHighlight(false);
        }

        private static string GetDroppedFile(DragEventArgs args)
        {
            var paths = args.Data.GetData(DataFormats.FileDrop, false) as string[];
            if (paths == null || paths.Length != 1) return null;
            string path = paths[0];
            return path.EndsWith(".img", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".img.gz", StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        private void SetDropHighlight(bool active)
        {
            bool validated = readyImage != null;
            dropZone.BorderBrush = active ? accent : validated ? success : (Brush)Window.FindResource("ControlStroke");
            dropZone.Background = (Brush)Window.FindResource(active ? "Hover" : validated ? "ReadySurface" : "Inset");
            Label("DropTitle").Text = active ? "松开后校验此镜像" : validated ? "SHA-256 校验通过" : "已有镜像？拖到这里";
            Label("DropTitle").Foreground = active ? accent : validated ? success : ink;
            Get<Rectangle>("ProgressFill").Fill = validated ? success : accent;
        }

        private void HighlightDrop(object sender, DragEventArgs args)
        {
            bool valid = !Busy && Image != null && GetDroppedFile(args) != null;
            args.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
            SetDropHighlight(valid);
        }

        internal async void HandleDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            SetDropHighlight(false);
            if (Busy || Image == null) return;
            string path = GetDroppedFile(args);
            if (path == null) { SetStatus("请选择一个 .img 或 .img.gz 文件。", error); return; }
            await PrepareAsync(path);
        }

        private void SetStatus(string message, Brush brush)
        {
            var status = Label("StatusText");
            status.Text = message;
            status.ToolTip = message;
            status.Foreground = brush;
            Get<Ellipse>("StatusDot").Fill = brush;
            var peer = UIElementAutomationPeer.FromElement(status);
            if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void SetProgress(int percent, bool animate)
        {
            percentage = Math.Max(0, Math.Min(100, percent));
            Label("PercentLabel").Text = percentage + "%";
            RenderProgress(animate);
        }

        private void RenderProgress(bool animate)
        {
            var fill = Get<Rectangle>("ProgressFill");
            double width = Get<Grid>("ProgressTrack").ActualWidth * percentage / 100;
            if (animate && SystemParameters.ClientAreaAnimation)
                fill.BeginAnimation(FrameworkElement.WidthProperty,
                    new DoubleAnimation(fill.Width, width, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else { fill.BeginAnimation(FrameworkElement.WidthProperty, null); fill.Width = width; }
        }

        internal async Task PrepareAsync(string path)
        {
            if (Busy || Image == null || Device == null) return;
            ResetPreparation();
            request = new CancellationTokenSource();
            var current = request;
            Show("PrepareProgressRow", true);
            SetStatus(path == null ? "正在从官方目录下载并校验镜像…" : "正在校验本地镜像…", muted);
            UpdateActions();
            try
            {
                readyImage = await files.PrepareAsync(Source, Device, Image, path,
                    new Progress<int>(value => { if (request == current) SetProgress(value, true); }), current.Token);
                SetProgress(100, true);
                SetStatus("SHA-256 校验通过。核对硬件后即可制作启动介质。", success);
            }
            catch (OperationCanceledException)
            {
                SetStatus(current.IsCancellationRequested ? "已取消镜像准备。" : "下载超时，请重试。", muted);
                Show("PrepareProgressRow", false);
            }
            catch (Exception failure)
            {
                SetStatus(failure.Message, error);
                Show("PrepareProgressRow", false);
            }
            finally { current.Dispose(); request = null; UpdateActions(); }
            if (readyImage != null) await RefreshMediaAsync();
        }

        private async Task RefreshMediaAsync()
        {
            if (detectingMedia || Busy || writeComplete || readyImage == null) return;
            string imagePath = readyImage;
            var previous = media.SelectedItem as MediaDisk;
            detectingMedia = true;
            mediaProblem = null;
            UpdateActions();
            try
            {
                var disks = await Task.Run(() => MediaDisk.List());
                if (readyImage == imagePath)
                {
                    media.ItemsSource = disks;
                    media.SelectedItem = previous == null ? null : disks.FirstOrDefault(previous.Matches);
                    confirmed.IsChecked = false;
                }
            }
            catch (Exception failure)
            {
                if (readyImage == imagePath)
                {
                    media.ItemsSource = null;
                    mediaProblem = "无法读取磁盘列表。请点刷新重试。";
                    SetStatus(failure.Message, error);
                }
            }
            finally
            {
                detectingMedia = false;
                UpdateActions();
            }
            if (readyImage != null && readyImage != imagePath) await RefreshMediaAsync();
        }

        private void SetMediaProgress(string message, Brush color, int percentage, bool indeterminate)
        {
            Show("MediaProgressRow", true);
            var bar = Get<ProgressBar>("MediaProgress");
            bar.IsIndeterminate = indeterminate;
            bar.Value = percentage;
            bar.Foreground = color;
            Label("MediaStatus").Text = message;
            Label("MediaStatus").Foreground = color;
            SetStatus(message, color);
        }

        private void ShowWriteComplete(MediaDisk disk, FirstBootSettings settings)
        {
            media.SelectedItem = null;
            writeComplete = true;
            Label("CompleteDisk").Text = disk.Display;
            Label("CompleteStep").Text = Device.IsX86 ? "已通过读回校验。弹出后，用此介质启动目标机器。" :
                "已通过读回校验。弹出后，按机型说明插卡并启动。";
            string address = settings == null ? "" : settings.ManageUrl;
            string broadband = settings != null && settings.HasPppoe ? "将光猫接到 WAN 口，路由器启动后会尝试拨号。" : null;
            string httpsNote = settings != null && settings.UseHttps ? "已启用 HTTPS（首次访问自签证书时浏览器会提示不安全，确认继续即可）。" : null;
            string fallback = address.Length == 0 ? Source.DefaultInfo : null;
            Label("CompleteAddress").Text = String.Join("\n", new[] {
                address.Length > 0 ? "启动后访问 " + address : fallback,
                broadband, httpsNote
            }.Where(line => line != null && line.Length > 0));
            Show("CompleteAddress", Label("CompleteAddress").Text.Length > 0);
            Show("GotoSshFromComplete", !FirstBootImage.Supports(Image));
            Show("MediaProgressRow", false);
            UpdateActions();
            SetStatus("写入完成，已通过读回校验。", success);
        }

        private void SetEjectStatus(string message, Brush color)
        {
            Show("EjectStatus", true);
            Label("EjectStatus").Text = message;
            Label("EjectStatus").Foreground = color;
            SetStatus(message, color);
        }

        private async Task EjectCompletedAsync()
        {
            if (Busy || !writeComplete || completedDisk == null || ejected) return;
            var disk = completedDisk;
            ejecting = true;
            UpdateActions();
            SetEjectStatus("正在请求 Windows 安全弹出…", muted);
            try
            {
                await Task.Run(() => MediaEject.Eject(disk));
                ejected = true;
                SetEjectStatus("已安全弹出，可以拔出介质。", success);
            }
            catch (Exception failure) { SetEjectStatus(failure.Message, error); }
            finally { ejecting = false; UpdateActions(); }
        }

        private async Task WriteAsync()
        {
            FirstBootSettings settings;
            string problem;
            var disk = media.SelectedItem as MediaDisk;
            if (!write.IsEnabled || Busy || disk == null || readyImage == null || Image == null ||
                !TryReadFirstBoot(out settings, out problem)) return;
            writing = true;
            UpdateActions();
            bool rescan = false;
            try
            {
                SetMediaProgress("正在准备写入镜像…", accent, 0, true);
                StagedImage staged;
                request = new CancellationTokenSource();
                UpdateActions();
                try
                {
                    staged = settings == null ? await files.PrepareRawAsync(readyImage, String.IsNullOrEmpty(Image.sha256) ? FirmwareFiles.HashFile(readyImage) : Image.sha256, disk.Size, request.Token) :
                        await files.PrepareFirstBootAsync(readyImage, Image, settings, request.Token);
                    if (request.IsCancellationRequested)
                    {
                        staged.Dispose();
                        request.Token.ThrowIfCancellationRequested();
                    }
                }
                finally { request.Dispose(); request = null; UpdateActions(); }
                using (staged)
                {
                    RawMedia.CheckLength(new FileInfo(staged.Path).Length, disk.Size);
                    SetMediaProgress("等待 Windows 管理员授权…", accent, 0, true);
                    await MediaWorker.StartAsync(staged.Path, staged.Digest, disk, new Progress<MediaReport>(status =>
                    {
                        if (status.Phase == "rescan") { rescan = true; return; }
                        if (status.Phase == "check") SetMediaProgress("正在核对目标介质和镜像…", accent, 0, true);
                        if (status.Phase == "write") SetMediaProgress("正在写入磁盘 " + disk.Number + "  ·  " + status.Percent + "%", accent, status.Percent, false);
                        if (status.Phase == "verify") SetMediaProgress("正在读回校验  ·  " + status.Percent + "%", accent, status.Percent, false);
                    }));
                }
                ShowWriteComplete(disk, settings);
                // The image changes the partition identity. Capture it again before offering eject.
                try { completedDisk = await Task.Run(() => MediaDisk.List().SingleOrDefault(disk.SameDevice)); }
                catch (Exception) { completedDisk = null; }
                if (completedDisk == null)
                    SetEjectStatus("无法重新识别该介质。可在 Windows 任务栏查看安全删除选项。", muted);
                else if (rescan)
                    SetEjectStatus("Windows 未能刷新盘符。可先安全弹出介质。", muted);
            }
            catch (OperationCanceledException) { SetMediaProgress("已取消准备镜像。", muted, 0, false); }
            catch (Win32Exception failure)
            {
                SetMediaProgress(failure.NativeErrorCode == 1223 ? "已取消管理员授权。重新勾选确认即可重试。" : failure.Message, error, 0, false);
            }
            catch (Exception failure) { SetMediaProgress(failure.Message, error, 0, false); }
            finally { confirmed.IsChecked = false; writing = false; UpdateActions(); }
        }

        private void OpenGuide()
        {
            if (Device == null) return;
            try { Process.Start(new ProcessStartInfo(Device.Guide(Boot, Source)) { UseShellExecute = true }); }
            catch (Win32Exception failure) { SetStatus(failure.Message, error); }
        }

        private Window Dialog(string title, double width)
        {
            var dialog = new Window { Title = title, Owner = Window, Width = width, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                Background = (Brush)Window.FindResource("Panel"), Foreground = ink, FontFamily = Window.FontFamily, FontSize = Window.FontSize,
                Language = Window.Language, UseLayoutRounding = true, SnapsToDevicePixels = true };
            dialog.Resources.MergedDictionaries.Add(Window.Resources);
            TextOptions.SetTextFormattingMode(dialog, TextOptions.GetTextFormattingMode(Window));
            TextOptions.SetTextRenderingMode(dialog, TextOptions.GetTextRenderingMode(Window));
            TextOptions.SetTextHintingMode(dialog, TextOptions.GetTextHintingMode(Window));
            dialog.SourceInitialized += (sender, args) => { int darkFlag = IsDarkTheme(currentTheme) ? 1 : 0; DwmSetWindowAttribute(new WindowInteropHelper(dialog).Handle, 20, ref darkFlag, sizeof(int)); };
            return dialog;
        }

        private void ShowAbout()
        {
            var dialog = Dialog("关于路舟", 460);
            dialog.Background = (Brush)Window.Resources["Panel"];
            dialog.Foreground = (Brush)Window.Resources["Ink"];
            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock {
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Window.Resources["Ink"],
                FontSize = 15,
                LineHeight = 23,
                Text = "路舟（基于开源 v0.5.7 增强 · 复刻 v0.9.7 主题界面）\n内部版本 " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) +
                    "\n\nOpenWrt / iStoreOS / ImmortalWrt / FanchmWrt\n使用 Windows 原生接口写入启动镜像并校验。"
            });
            using (var reader = new StreamReader(OpenResource("UiFontLicense")))
            {
                var box = new TextBox {
                    Text = reader.ReadToEnd(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 200, FontSize = 13,
                    Padding = new Thickness(10, 8, 10, 8),
                    Background = (Brush)Window.Resources["Inset"],
                    Foreground = (Brush)Window.Resources["Ink"],
                    BorderBrush = (Brush)Window.Resources["Stroke"],
                    BorderThickness = new Thickness(1)
                };
                var expander = new Expander {
                    Header = "字体许可", Margin = new Thickness(0, 14, 0, 0),
                    Foreground = (Brush)Window.Resources["Ink"],
                    Content = box
                };
                content.Children.Add(expander);
            }
            dialog.Content = content;
            dialog.ShowDialog();
        }


        private static string ThemeConfigPath
        {
            get
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuzhouInstaller");
                Directory.CreateDirectory(dir);
                return System.IO.Path.Combine(dir, "theme.txt");
            }
        }

        private static string LoadSavedTheme()
        {
            try
            {
                if (File.Exists(ThemeConfigPath))
                {
                    string id = File.ReadAllText(ThemeConfigPath).Trim();
                    if (id == "sky" || id == "pine" || id == "sand" || id == "midnight" || id == "slate" || id == "aurora")
                        return id;
                }
            }
            catch (IOException) { }
            return "midnight";
        }

        private static bool IsDarkTheme(string id)
        {
            return id == "midnight" || id == "slate" || id == "aurora";
        }

        private void ApplyTheme(string id)
        {
            currentTheme = id;
            try { File.WriteAllText(ThemeConfigPath, id); } catch (IOException) { }
            bool dark = IsDarkTheme(id);
            string canvas, panel, inset, inkHex, mutedHex, stroke, controlStroke;
            string acc, accHover, accPress, onAcc, hover, hoverStroke, pressed, sel, selStroke, dis, readyBg, err, ok;

            if (id == "pine")
            {
                canvas = "#EDF4F0"; panel = "#FFFFFF"; inset = "#F2F7F4"; inkHex = "#142B22"; mutedHex = "#3E5A4E";
                stroke = "#CBE0D5"; controlStroke = "#739485"; acc = "#1B6B4D"; accHover = "#14523B"; accPress = "#0E3B2A";
                onAcc = "#FFFFFF"; hover = "#DCF0E7"; hoverStroke = "#4E9A7D"; pressed = "#C6E5D7"; sel = "#E6F5EE"; selStroke = "#5E9F86";
                dis = "#E7ECE9"; readyBg = "#E4F5EC"; err = "#9B3029"; ok = "#0B6E4F";
            }
            else if (id == "sand")
            {
                canvas = "#F5F0E8"; panel = "#FFFFFF"; inset = "#FAF6F0"; inkHex = "#2F2418"; mutedHex = "#63513E";
                stroke = "#E3D6C5"; controlStroke = "#9E8A74"; acc = "#9C5A21"; accHover = "#7F4717"; accPress = "#61350F";
                onAcc = "#FFFFFF"; hover = "#F3E4D2"; hoverStroke = "#C2834A"; pressed = "#E9D2B7"; sel = "#F8ECE0"; selStroke = "#BD8350";
                dis = "#ECE7E0"; readyBg = "#E8F4EB"; err = "#A22F26"; ok = "#1D6B4A";
            }
            else if (id == "slate")
            {
                canvas = "#111A1B"; panel = "#172325"; inset = "#1C2B2D"; inkHex = "#E6F2F0"; mutedHex = "#94ABA8";
                stroke = "#283B3E"; controlStroke = "#47666B"; acc = "#76E3CA"; accHover = "#98ECD8"; accPress = "#55CFAF";
                onAcc = "#0C1A17"; hover = "#213639"; hoverStroke = "#4D8E84"; pressed = "#284448"; sel = "#1E3A38"; selStroke = "#54B5A0";
                dis = "#182426"; readyBg = "#17352D"; err = "#FF8B84"; ok = "#6CE5B6";
            }
            else if (id == "aurora")
            {
                canvas = "#13111E"; panel = "#1A1728"; inset = "#221E34"; inkHex = "#EEEAF9"; mutedHex = "#A299BD";
                stroke = "#322B4A"; controlStroke = "#5A4F7D"; acc = "#CFA8FF"; accHover = "#DFC4FF"; accPress = "#B684F5";
                onAcc = "#1A102B"; hover = "#2A2442"; hoverStroke = "#7D66B0"; pressed = "#352D54"; sel = "#2E254B"; selStroke = "#9A7CE0";
                dis = "#1D192B"; readyBg = "#1C3530"; err = "#FF8B9A"; ok = "#74E2B8";
            }
            else if (id == "midnight")
            {
                canvas = "#11161F"; panel = "#18202C"; inset = "#1E2836"; inkHex = "#E6EDF7"; mutedHex = "#96A5BA";
                stroke = "#2A3648"; controlStroke = "#495B75"; acc = "#8AB4FF"; accHover = "#A8C7FF"; accPress = "#6C9DF5";
                onAcc = "#0E1726"; hover = "#243247"; hoverStroke = "#5576A8"; pressed = "#2C3E57"; sel = "#21324B"; selStroke = "#5C83BF";
                dis = "#1A222E"; readyBg = "#16332D"; err = "#FF8A80"; ok = "#6FE0B3";
            }
            else
            {
                canvas = "#ECF2F9"; panel = "#FFFFFF"; inset = "#F1F6FC"; inkHex = "#172A43"; mutedHex = "#354A64";
                stroke = "#CEDBEB"; controlStroke = "#7B8FAA"; acc = "#1451AC"; accHover = "#103D85"; accPress = "#092A62";
                onAcc = "#FFFFFF"; hover = "#D9E8FF"; hoverStroke = "#4F7BC6"; pressed = "#C7DBFC"; sel = "#EAF2FF"; selStroke = "#6487C0";
                dis = "#E8EDF4"; readyBg = "#E8F7F0"; err = "#9B3029"; ok = "#086757";
            }

            SetBrush("CanvasSurface", canvas); SetBrush("Panel", panel); SetBrush("Inset", inset);
            SetBrush("Ink", inkHex); SetBrush("Muted", mutedHex); SetBrush("Stroke", stroke);
            SetBrush("ControlStroke", controlStroke); SetBrush("Accent", acc); SetBrush("AccentHover", accHover);
            SetBrush("AccentPressed", accPress); SetBrush("OnAccent", onAcc); SetBrush("Hover", hover);
            SetBrush("HoverStroke", hoverStroke); SetBrush("Pressed", pressed); SetBrush("Selected", sel);
            SetBrush("SelectedStroke", selStroke); SetBrush("DisabledSurface", dis); SetBrush("ReadySurface", readyBg);
            SetBrush("Error", err); SetBrush("Success", ok);
            var ws = new LinearGradientBrush(ColorFromHex(panel), ColorFromHex(canvas), new Point(0, 0), new Point(1, 1));
            ws.Freeze();
            Window.Resources["Workspace"] = ws;
            accent = (Brush)Window.Resources["Accent"];
            muted = (Brush)Window.Resources["Muted"];
            ink = (Brush)Window.Resources["Ink"];
            error = (Brush)Window.Resources["Error"];
            success = (Brush)Window.Resources["Success"];
            if (devices != null && devices.ItemsSource != null)
            {
                UpdateActions();
                Label("StatusText").Foreground = muted;
                Get<Ellipse>("StatusDot").Fill = muted;
            }

            var handle = new WindowInteropHelper(Window).Handle;
            if (handle != IntPtr.Zero)
            {
                int darkFlag = dark ? 1 : 0;
                DwmSetWindowAttribute(handle, 20, ref darkFlag, sizeof(int));
            }
        }

        private void SetBrush(string key, string hex)
        {
            var b = new SolidColorBrush(ColorFromHex(hex));
            b.Freeze();
            Window.Resources[key] = b;
        }

        private static Color ColorFromHex(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        private void ShowThemeMenu()
        {
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = Get<Button>("ThemeButton"),
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
                HorizontalOffset = -90,
                VerticalOffset = 6
            };
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = (Brush)Window.Resources["Panel"],
                BorderBrush = (Brush)Window.Resources["Stroke"],
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6),
                MinWidth = 186
            };
            var list = new StackPanel();
            var entries = new[]
            {
                new[] { "sky", "晴蓝", "#FFFFFF", "#E6EEF8", "#1D5CC6" },
                new[] { "pine", "松绿", "#FFFFFF", "#DCEFE6", "#1B6B4D" },
                new[] { "sand", "暖砂", "#FFFFFF", "#F2E5D3", "#9C5A21" },
                new[] { "-", "", "", "", "" },
                new[] { "midnight", "深夜", "#151C26", "#2B3B52", "#8AB4FF" },
                new[] { "slate", "石墨青", "#141F21", "#283E40", "#76E3CA" },
                new[] { "aurora", "极光紫", "#181526", "#372C54", "#CFA8FF" }
            };
            foreach (var entry in entries)
            {
                if (entry[0] == "-")
                {
                    list.Children.Add(new Border { Height = 1, Background = (Brush)Window.Resources["Stroke"], Margin = new Thickness(8, 5, 8, 5) });
                    continue;
                }
                string themeId = entry[0];
                bool active = currentTheme == themeId;
                var row = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 12, 7),
                    Background = active ? (Brush)Window.Resources["Selected"] : Brushes.Transparent,
                    Cursor = Cursors.Hand
                };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (active)
                {
                    var mark = new TextBlock { Text = "✓", Foreground = (Brush)Window.Resources["Accent"], FontWeight = FontWeights.Bold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(mark, 0);
                    grid.Children.Add(mark);
                }
                var swatches = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                for (int i = 2; i <= 4; i++)
                {
                    swatches.Children.Add(new Border
                    {
                        Width = 12, Height = 12, CornerRadius = new CornerRadius(3),
                        Background = new SolidColorBrush(ColorFromHex(entry[i])),
                        BorderBrush = (Brush)Window.Resources["ControlStroke"],
                        BorderThickness = new Thickness(0.8),
                        Margin = new Thickness(0, 0, 3, 0)
                    });
                }
                Grid.SetColumn(swatches, 1);
                grid.Children.Add(swatches);
                var label = new TextBlock { Text = entry[1], Foreground = (Brush)Window.Resources["Ink"], FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(label, 2);
                grid.Children.Add(label);
                row.Child = grid;
                row.MouseEnter += (sender, args) => { if (currentTheme != themeId) row.Background = (Brush)Window.Resources["Hover"]; };
                row.MouseLeave += (sender, args) => { row.Background = currentTheme == themeId ? (Brush)Window.Resources["Selected"] : Brushes.Transparent; };
                row.MouseLeftButtonUp += (sender, args) => { popup.IsOpen = false; ApplyTheme(themeId); };
                list.Children.Add(row);
            }
            card.Child = list;
            popup.Child = card;
            popup.IsOpen = true;
        }

        private bool IsSshMode
        {
            get
            {
                var tab = Window == null ? null : (RadioButton)Window.FindName("SshModeTab");
                return tab != null && tab.IsChecked == true;
            }
        }

        private void SyncWorkspaceVisibility()
        {
            if (Window == null) return;
            bool ssh = IsSshMode;
            Show("StageBar", !ssh);
            Show("SshPane", ssh);
            Show("Welcome", !ssh && Device == null);
            Show("SelectionPane", !ssh && Device != null);
        }

        private void SyncSshHostDefault()
        {
            if (Window == null || sshHostEdited) return;
            var hostBox = (TextBox)Window.FindName("SshHost");
            if (hostBox == null) return;
            string expected = Source == catalog.istore ? "192.168.100.1" : "192.168.1.1";
            if (hostBox.Text != expected)
            {
                bool prev = updating;
                updating = true;
                try { hostBox.Text = expected; }
                finally { updating = prev; }
            }
        }

        private void SwitchAppMode(bool ssh)
        {
            if (Window == null) return;
            SyncSshHostDefault();
            SyncWorkspaceVisibility();
        }

        private bool TryBuildSshCommand(out string command, out string args, out string feedback)
        {
            command = null;
            args = null;
            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            string portText = Get<TextBox>("SshPort").Text.Trim();
            int port;
            if (String.IsNullOrEmpty(host) || host.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"', '\'' }) >= 0)
            {
                feedback = "请填写有效的主机 IP 或域名。";
                return false;
            }
            if (String.IsNullOrEmpty(user) || user.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"', '\'' }) >= 0)
            {
                feedback = "请填写有效的 SSH 用户名（通常为 root）。";
                return false;
            }
            if (!Int32.TryParse(portText, out port) || port < 1 || port > 65535)
            {
                feedback = "端口需在 1–65535 之间。";
                return false;
            }
            args = (port == 22 ? "" : "-p " + port + " ") + user + "@" + host;
            command = "ssh " + args;
            feedback = null;
            return true;
        }

        private void LaunchSsh()
        {
            string command, args, feedback;
            if (!TryBuildSshCommand(out command, out args, out feedback))
            {
                Label("SshFeedback").Foreground = error;
                Label("SshFeedback").Text = feedback;
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/k " + command) { UseShellExecute = true });
                Label("SshFeedback").Foreground = success;
                Label("SshFeedback").Text = "已启动 SSH 终端：" + command;
            }
            catch (Exception failure)
            {
                Label("SshFeedback").Foreground = error;
                Label("SshFeedback").Text = "启动终端失败：" + failure.Message;
            }
        }

        private void CopySshCommand()
        {
            string command, args, feedback;
            if (!TryBuildSshCommand(out command, out args, out feedback))
            {
                Label("SshFeedback").Foreground = error;
                Label("SshFeedback").Text = feedback;
                return;
            }
            Clipboard.SetText(command);
            Label("SshFeedback").Foreground = success;
            Label("SshFeedback").Text = "已复制命令：" + command;
        }

        private async Task ExportImageAsync()
        {
            FirstBootSettings settings;
            string problem = null;
            if (Busy || readyImage == null || Image == null || !TryReadFirstBoot(out settings, out problem))
            {
                if (!String.IsNullOrEmpty(problem)) SetStatus(problem, error);
                return;
            }
            string baseName = System.IO.Path.GetFileName(Image.name);
            if (baseName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - 3);
            if (settings != null && baseName.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - 4) + "-preset.img";

            var picker = new SaveFileDialog
            {
                Title = "导出可刷写映像文件（用于内置硬盘 / 闪存 / 虚拟机）",
                FileName = baseName,
                Filter = "磁盘映像 (*.img)|*.img|所有文件 (*.*)|*.*"
            };
            if (picker.ShowDialog(Window) != true) return;

            writing = true;
            request = new CancellationTokenSource();
            UpdateActions();
            SetStatus("正在导出可刷写映像文件…", accent);
            try
            {
                StagedImage staged;
                try
                {
                    staged = settings == null
                        ? await files.PrepareRawAsync(readyImage, String.IsNullOrEmpty(Image.sha256) ? FirmwareFiles.HashFile(readyImage) : Image.sha256, RawMedia.MaxSize, request.Token)
                        : await files.PrepareFirstBootAsync(readyImage, Image, settings, request.Token);
                }
                finally { request.Dispose(); request = null; UpdateActions(); }
                using (staged)
                {
                    string target = picker.FileName;
                    string digest = staged.Digest;
                    await Task.Run(() => File.Copy(staged.Path, target, true));
                    try { File.WriteAllText(target + ".sha256", digest + "  " + System.IO.Path.GetFileName(target) + "\n"); } catch (IOException) { }
                    SetStatus("已导出映像文件（含 SHA-256 校验文件）：" + System.IO.Path.GetFileName(target), success);
                    MessageBox.Show(Window,
                        "已成功导出可直接刷写的映像文件：\n" + target + "\n\nSHA-256: " + digest + "\n\n可用于写入内置 SSD/eMMC、dd、Etcher 或导入 PVE/ESXi 虚拟机。",
                        "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (OperationCanceledException) { SetStatus("已取消导出映像。", muted); }
            catch (Exception failure) { SetStatus("导出失败：" + failure.Message, error); }
            finally { writing = false; UpdateActions(); }
        }

        private async Task<bool> CheckTcpReachableAsync(string host, int port)
        {
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var connect = client.ConnectAsync(host, port);
                    var done = await Task.WhenAny(connect, Task.Delay(3000));
                    return done == connect && client.Connected;
                }
            }
            catch (Exception) { return false; }
        }

        private async Task ProbeSshAsync()
        {
            string host = Get<TextBox>("SshHost").Text.Trim();
            string portText = Get<TextBox>("SshPort").Text.Trim();
            int port;
            if (String.IsNullOrEmpty(host) || !Int32.TryParse(portText, out port) || port < 1 || port > 65535)
            {
                Label("SshFeedback").Foreground = error;
                Label("SshFeedback").Text = "请填写有效的主机 IP/域名和端口（1–65535）。";
                return;
            }
            Label("SshFeedback").Foreground = muted;
            Label("SshFeedback").Text = "正在检测 " + host + ":" + port + " 连通性…";
            bool ok = await CheckTcpReachableAsync(host, port);
            if (ok)
            {
                Label("SshFeedback").Foreground = success;
                Label("SshFeedback").Text = "[OK] " + host + ":" + port + " 端口可达，可以直接连接或一键执行初始化。";
            }
            else
            {
                Label("SshFeedback").Foreground = error;
                Label("SshFeedback").Text = "[不可达] 无法连接 " + host + ":" + port + "。请检查：1) 网线是否插在 LAN 口；2) 电脑是否拿到同网段 IP（如 iStoreOS 为 192.168.100.x）；3) 路由器是否已完成启动且开启了 Dropbear SSH。";
            }
        }

        private async Task RunSshInitAsync(bool dryRun, bool copyOnly)
        {
            string lanIp = Get<TextBox>("SshInitLanIp").Text.Trim();
            if (lanIp.Length > 0)
            {
                System.Net.IPAddress parsed;
                if (!System.Net.IPAddress.TryParse(lanIp, out parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    Label("SshInitFeedback").Foreground = error;
                    Label("SshInitFeedback").Text = "LAN IP 格式无效，请填写如 192.168.8.1 的 IPv4 地址（或留空）。";
                    return;
                }
            }
            bool eth0Wan = Get<CheckBox>("SshInitEth0Wan").IsChecked == true;
            bool https = Get<CheckBox>("SshInitHttps").IsChecked == true;
            bool zhCn = Get<CheckBox>("SshInitZhCn").IsChecked == true;
            bool temp = Get<CheckBox>("SshInitTemp").IsChecked == true;
            bool expand = Get<CheckBox>("SshInitExpand").IsChecked == true;

            if (!dryRun && lanIp.Length == 0 && !eth0Wan && !https && !zhCn && !temp && !expand)
            {
                Label("SshInitFeedback").Foreground = muted;
                Label("SshInitFeedback").Text = "请先勾选至少一项操作（或填写新 LAN IP）。";
                return;
            }

            string script = BuildSshInitScript(lanIp, eth0Wan, https, zhCn, temp, expand, dryRun);
            if (copyOnly)
            {
                Clipboard.SetText(script);
                Label("SshInitFeedback").Foreground = success;
                Label("SshInitFeedback").Text = "已复制初始化脚本，可在任意 SSH 终端粘贴执行。";
                return;
            }

            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            int port;
            if (String.IsNullOrEmpty(host) || String.IsNullOrEmpty(user) || !Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out port) || port < 1 || port > 65535)
            {
                Label("SshInitFeedback").Foreground = error;
                Label("SshInitFeedback").Text = "请先在上方填写有效的 SSH 主机、端口和用户名。";
                return;
            }

            Label("SshInitFeedback").Foreground = muted;
            Label("SshInitFeedback").Text = "正在检测 SSH 连通性 (" + host + ":" + port + ")…";
            bool reachable = await CheckTcpReachableAsync(host, port);
            if (!reachable)
            {
                Label("SshInitFeedback").Foreground = error;
                Label("SshInitFeedback").Text = "[无法执行] 无法连接 " + host + ":" + port + "。请确认网线连接 LAN 口、IP 正确且路由器已启动。";
                return;
            }

            string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script));
            string remoteCmd = "sh -c 'echo " + b64 + " | (base64 -d 2>/dev/null || openssl base64 -d -A) | sh'";
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/k ssh -t -p " + port + " " + user + "@" + host + " \"" + remoteCmd + "\"") { UseShellExecute = true });
                Label("SshInitFeedback").Foreground = success;
                Label("SshInitFeedback").Text = dryRun
                    ? "已在终端启动自动预检：输入密码后会自动检测系统/依赖/冲突（不会改动配置）。"
                    : "已在终端启动全自动初始化：输入密码后将自动完成预检与所选配置（无需手动粘贴）。";
            }
            catch (Win32Exception failure)
            {
                Label("SshInitFeedback").Foreground = error;
                Label("SshInitFeedback").Text = "启动系统终端失败：" + failure.Message;
            }
        }

        private static string BuildSshInitScript(string lanIp, bool eth0Wan, bool https, bool zhCn, bool temp, bool expand, bool dryRun)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("set -u\n");
            sb.Append("[ \"$(id -u)\" = 0 ] || { echo '[ERROR] 请使用 root 账号执行'; exit 1; }\n");
            sb.Append("command -v uci >/dev/null 2>&1 || { echo '[ERROR] 未检测到 OpenWrt/uci 环境'; exit 1; }\n");
            sb.Append("echo '=== 系统信息 ==='\n");
            sb.Append("[ -r /etc/openwrt_release ] && grep -E '^(DISTRIB_ID|DISTRIB_RELEASE|DISTRIB_TARGET|DISTRIB_ARCH)=' /etc/openwrt_release || uname -a\n");
            sb.Append("PKG=''; command -v apk >/dev/null 2>&1 && PKG=apk || { command -v opkg >/dev/null 2>&1 && PKG=opkg; }\n");
            sb.Append("echo \"[INFO] 包管理器: ${PKG:-未找到}\"\n");
            sb.Append("ONLINE=0; ping -c1 -W2 223.5.5.5 >/dev/null 2>&1 && ONLINE=1\n");
            sb.Append("echo \"[INFO] 外网连通性: $([ \"$ONLINE\" = 1 ] && echo '正常' || echo '离线')\"\n");
            sb.Append("FREE_KB=$(df -k /overlay 2>/dev/null | awk 'NR==2{print $4}'); [ -n \"${FREE_KB:-}\" ] || FREE_KB=$(df -k / | awk 'NR==2{print $4}')\n");
            sb.Append("echo \"[INFO] 可用空间: ${FREE_KB:-0} KiB\"\n");
            sb.Append("wc=0; for l in /sys/class/net/*; do [ -d \"$l/device\" ] && [ \"$(cat \"$l/type\" 2>/dev/null)\" = 1 ] && [ ! -e \"$l/phy80211\" ] && [ ! -e \"$l/wireless\" ] && wc=$((wc+1)); done\n");
            sb.Append("echo \"[INFO] 物理有线网口数: $wc\"\n");
            sb.Append("DRY=").Append(dryRun ? "1" : "0").Append("; NET_CHG=0; HTTP_CHG=0\n");
            sb.Append("pkg_install() { if [ \"$PKG\" = apk ]; then apk update && apk add \"$@\"; elif [ \"$PKG\" = opkg ]; then opkg update && opkg install \"$@\"; else return 1; fi; }\n");

            if (lanIp.Length > 0)
            {
                sb.Append("echo \"[CHECK] 计划修改 LAN IP -> ").Append(lanIp).Append("\"\n");
                sb.Append("if [ \"$DRY\" = 0 ]; then cp -f /etc/config/network /etc/config/network.rfi.bak 2>/dev/null || true; uci set network.lan.ipaddr='").Append(lanIp).Append("' && uci commit network && NET_CHG=1 && echo '[OK] LAN IP 已更新'; fi\n");
            }
            if (eth0Wan)
            {
                sb.Append("if [ ! -d /sys/class/net/eth0/device ] || [ -e /sys/class/net/eth0/phy80211 ] || [ -e /sys/class/net/eth0/wireless ]; then echo '[SKIP] 未找到有线 eth0 接口';\n");
                sb.Append("elif [ \"$wc\" -lt 2 ]; then echo '[SKIP] 单网口设备，已禁止 eth0->WAN 以防失联';\n");
                sb.Append("else echo '[CHECK] eth0->WAN 依赖满足'; [ \"$DRY\" = 0 ] && { [ -f /etc/config/network.rfi.bak ] || cp -f /etc/config/network /etc/config/network.rfi.bak 2>/dev/null || true; uci -q del_list network.@device[0].ports='eth0' || true; uci set network.wan=interface && uci set network.wan.device='eth0' && uci commit network && NET_CHG=1 && echo '[OK] 已将 eth0 设为 WAN 口'; }; fi\n");
            }
            if (https)
            {
                sb.Append("if [ ! -f /etc/config/uhttpd ]; then echo '[SKIP] 未找到 uhttpd 配置';\n");
                sb.Append("else\n");
                sb.Append("  echo '[CHECK] HTTPS 后台检测中...'\n");
                sb.Append("  if [ \"$DRY\" = 1 ]; then [ -s /etc/uhttpd.crt ] && [ -s /etc/uhttpd.key ] && echo '[OK] 已有证书，可直接开启 HTTPS' || echo '[INFO] 暂无证书，正式执行时将自动联网安装 px5g-mbedtls/luci-ssl 或 openssl-util 生成证书';\n");
                sb.Append("  else\n");
                sb.Append("    if [ ! -s /etc/uhttpd.crt ] || [ ! -s /etc/uhttpd.key ]; then\n");
                sb.Append("      if [ \"$ONLINE\" = 1 ]; then\n");
                sb.Append("        pkg_install px5g-mbedtls libustream-mbedtls luci-ssl || pkg_install openssl-util || true\n");
                sb.Append("        /etc/init.d/uhttpd restart >/dev/null 2>&1 || true\n");
                sb.Append("        if [ ! -s /etc/uhttpd.crt ] || [ ! -s /etc/uhttpd.key ]; then\n");
                sb.Append("          command -v openssl >/dev/null 2>&1 && openssl req -x509 -newkey rsa:2048 -nodes -keyout /etc/uhttpd.key -out /etc/uhttpd.crt -days 3650 -subj '/CN=OpenWrt' >/dev/null 2>&1 || true\n");
                sb.Append("        fi\n");
                sb.Append("      else echo '[WARN] 离线且无证书，无法安装证书工具，已保留 HTTP 防止失联'; fi\n");
                sb.Append("    fi\n");
                sb.Append("    if [ -s /etc/uhttpd.crt ] && [ -s /etc/uhttpd.key ]; then\n");
                sb.Append("      uci set uhttpd.main.redirect_https='1' && uci commit uhttpd && HTTP_CHG=1 && echo '[OK] 证书就绪，已开启 HTTPS 强制跳转'\n");
                sb.Append("    else echo '[WARN] 证书仍缺失，已保留 HTTP 访问'; fi\n");
                sb.Append("  fi\n");
                sb.Append("fi\n");
            }
            if (zhCn || temp)
            {
                var pkgs = new System.Collections.Generic.List<string>();
                if (zhCn) pkgs.Add("luci-i18n-base-zh-cn");
                if (temp) { pkgs.Add("collectd-mod-thermal"); pkgs.Add("luci-app-statistics"); pkgs.Add("luci-i18n-statistics-zh-cn"); }
                string pkgStr = String.Join(" ", pkgs.ToArray());
                sb.Append("if [ \"$ONLINE\" = 0 ]; then echo '[SKIP] 未联网，跳过安装: ").Append(pkgStr).Append("';\n");
                sb.Append("elif [ -z \"$PKG\" ]; then echo '[SKIP] 未找到 apk/opkg';\n");
                sb.Append("elif [ \"${FREE_KB:-0}\" -lt 8192 ]; then echo '[WARN] 可用空间不足 8MiB，建议先扩容再装插件';\n");
                sb.Append("else echo '[CHECK] 计划安装: ").Append(pkgStr).Append("'; [ \"$DRY\" = 0 ] && { pkg_install ").Append(pkgStr).Append(" && echo '[OK] 软件包安装完成' || echo '[WARN] 安装存在失败项，请检查软件源'; }; fi\n");
            }
            if (expand)
            {
                sb.Append("rdev=$(mount | awk '$3==\"/\"{print $1;exit}')\n");
                sb.Append("rkb=$(df -k / | awk 'NR==2{print $2}')\n");
                sb.Append("if [ \"${rkb:-0}\" -gt 1048576 ]; then echo \"[SKIP] 根分区已 >1GiB ($rdev)，无需重复扩容\";\n");
                sb.Append("else echo \"[INFO] 根分区: $rdev (${rkb}KiB)，建议使用 parted + resize2fs/resize.f2fs 扩容或直接刷入 -expand-root- 镜像\"; fi\n");
            }
            sb.Append("[ \"$HTTP_CHG\" = 1 ] && /etc/init.d/uhttpd restart >/dev/null 2>&1 || true\n");
            sb.Append("[ \"$NET_CHG\" = 1 ] && echo '[TIP] 网络配置已保存，确认无误后执行: /etc/init.d/network restart 或 reboot'\n");
            sb.Append("echo '=== 完成 ==='\n");
            return sb.ToString();
        }

        private void ShowDownloads()
        {
            var dialog = Dialog("已下载镜像", 560);
            dialog.Background = (Brush)Window.Resources["Panel"];
            dialog.Foreground = (Brush)Window.Resources["Ink"];
            var panel = new StackPanel { Margin = new Thickness(20) };
            string dir = files.CacheDirectory;
            string[] cached = Directory.Exists(dir) ? Directory.GetFiles(dir) : new string[0];
            panel.Children.Add(new TextBlock { Text = "当前会话缓存目录（" + cached.Length + " 个文件）：", Foreground = (Brush)dialog.FindResource("Muted"), Margin = new Thickness(0, 0, 0, 8) });
            var box = new ListBox { Height = 200, Background = (Brush)Window.Resources["Inset"], Foreground = (Brush)Window.Resources["Ink"], BorderBrush = (Brush)Window.Resources["Stroke"], BorderThickness = new Thickness(1), ItemsSource = cached.Length == 0 ? new[] { "暂无已下载镜像" } : cached.Select(System.IO.Path.GetFileName).ToArray() };
            panel.Children.Add(box);
            var openBtn = new Button { Content = "打开缓存文件夹", Style = (Style)dialog.FindResource("Primary"), HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 148, Margin = new Thickness(0, 14, 0, 0) };
            openBtn.Click += (sender, args) => { try { Process.Start("explorer.exe", dir); } catch (Win32Exception) { } };
            panel.Children.Add(openBtn);
            dialog.Content = panel;
            dialog.ShowDialog();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }

    internal sealed class DeviceRow
    {
        public FirmwareDevice Device { get; private set; }
        public string Title { get { return Device.Name; } }
        public string Detail { get; private set; }

        public DeviceRow(FirmwareDevice device, bool istore)
        {
            Device = device;
            bool canWrite = device.StartupImages(device.IsX86 ? "uefi" : "", istore).Any() ||
                (device.IsX86 && device.StartupImages("bios", istore).Any());
            var architecture = Architecture(device);
            var identity = device.variants != null && device.variants.Length > 0 ? String.Join(" / ", device.variants) :
                String.IsNullOrEmpty(architecture) ? device.target : architecture;
            Detail = String.Join("  ·  ", new[] { identity, canWrite ? (device.IsX86 ? "U 盘" : "TF 卡") : "官方资料" }
                .Where(value => !String.IsNullOrEmpty(value)));
        }

        internal static string Platform(FirmwareDevice device)
        {
            return String.Join("  ·  ", new[] { device.target, Architecture(device) }.Where(value => !String.IsNullOrEmpty(value)));
        }

        private static string Architecture(FirmwareDevice device)
        {
            string abi = device.arch ?? device.abi ?? "";
            return (abi.StartsWith("aarch64", StringComparison.Ordinal) || abi == "arm64") ? "ARM64" :
                abi.StartsWith("arm", StringComparison.Ordinal) ? "ARM 32 位" : abi;
        }
    }

    internal sealed class ImageRow
    {
        public FirmwareImage Image { get; private set; }
        public string Title { get; private set; }
        public string FileName { get { return Image.name; } }
        public string Size { get { return Image.size <= 0 ? "" : (Image.size / 1048576d).ToString("0.0") + " MiB"; } }
        public string FormatHelp { get; private set; }
        public string DefaultInfo { get; private set; }

        public ImageRow(FirmwareImage image, string release, bool compareFormats, bool x86, string defaultInfo)
        {
            Image = image;
            DefaultInfo = defaultInfo ?? "";
            Title = String.Join("  ·  ", new[] { image.version ?? release, image.filesystem == "squashfs" ? "SquashFS" : image.filesystem }
                .Where(value => !String.IsNullOrEmpty(value)));
            FormatHelp = "";
            if (!compareFormats) return;
            if (image.filesystem == "squashfs")
                FormatHelp = x86 ? "想保留恢复默认设置的方式时选。系统底层只读，设置和插件另存。" :
                    "首次安装优先选。系统底层只读，设置和插件另存，方便恢复默认。";
            if (image.filesystem == "ext4")
                FormatHelp = x86 ? "x86 常用选择。系统分区可读写，方便后续扩容。" :
                    "需要直接修改系统文件或自行扩容时选。系统分区可读写。";
        }
    }
}
