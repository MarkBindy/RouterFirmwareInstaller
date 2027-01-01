using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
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
        private PluginCatalogRoot pluginCatalog;
        private readonly HashSet<string> pluginSelectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string pluginCategory = "all";
        private string pluginSourceFilter = "all";
        private RadioButton pluginSelectedTabButton;
        private readonly ObservableCollection<PluginRow> pluginCurrentRows = new ObservableCollection<PluginRow>();
        private string pluginLastPreflightKey = null;
        private PluginBatchCheckResult pluginLastPreflightResult = null;
        private bool syncingSshFields;
        private ConPtySession terminalSession;
        private AnsiStreamParser terminalParser;
        private readonly System.Text.StringBuilder terminalLineProbe = new System.Text.StringBuilder();
        private Paragraph terminalCurrentParagraph;
        private bool terminalPasswordMode;
        private bool terminalPasswordPromptActive;
        private bool terminalExpanded;
        private int terminalLineCount;
        private const int TerminalMaxLines = 1200;
        private readonly Queue<string> terminalPendingChunks = new Queue<string>();
        private readonly object terminalQueueLock = new object();
        private int terminalFlushScheduled;
        private bool terminalHostKeyPromptShown;
        private bool terminalHostChangedShown;
        private bool terminalOpenBeforeFlash;
        private bool wasFlashMode = true;
        private SshSnippetStore snippetStore;
        private bool sshSysInfoProbing;
        private bool sshSysInfoAutoCapturedForSession;
        private bool sshSysInfoCaptureActive;
        private readonly System.Text.StringBuilder sshSysInfoCaptureBuffer = new System.Text.StringBuilder();
        private SshDeviceStore sshDeviceStore;
        private SshDeviceItem activeSshDevice;
        private bool isSshDeviceDialogOpen;
        private string activeSshSessionKey;
        private string activeTerminalTaskKind;
        private string activeTerminalFeedbackTarget;
        private string pendingTerminalAutoScript;
        private bool pluginProbeCaptureActive;
        private string pluginProbeCaptureTarget;
        private bool pluginProbeNeedsSysInfoAfter;
        private readonly System.Text.StringBuilder pluginProbeCaptureBuffer = new System.Text.StringBuilder();
        private bool terminalAutoPasswordSent;
        private bool terminalAwaitingInitialAuth;
        private string terminalSessionEncryptedPassword;
        private string pendingTempCmdFile;
        private bool rfiNeedRebootPromptShown;
        private bool rfiRebootPolling;
        private System.Windows.Threading.DispatcherTimer sshFeedbackClearTimer;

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

            ApplyTheme(LoadSavedTheme());
            if (Application.Current != null)
            {
                if (Window.Resources.Contains(typeof(ContextMenu))) Application.Current.Resources[typeof(ContextMenu)] = Window.Resources[typeof(ContextMenu)];
                if (Window.Resources.Contains(typeof(MenuItem))) Application.Current.Resources[typeof(MenuItem)] = Window.Resources[typeof(MenuItem)];
                if (Window.Resources.Contains(MenuItem.SeparatorStyleKey)) Application.Current.Resources[MenuItem.SeparatorStyleKey] = Window.Resources[MenuItem.SeparatorStyleKey];
            }
            BindEvents();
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
                int cornerPref = 2; // DWMWCP_ROUND
                try { DwmSetWindowAttribute(handle, 33, ref cornerPref, sizeof(int)); } catch { }
            };
            Get<Grid>("LayoutRoot").SizeChanged += (sender, args) =>
            {
                double catalogWidth = args.NewSize.Width < 1040 ? 320 : 380;
                var grid = (ColumnDefinition)Window.FindName("CatalogColumn");
                if (grid != null && !IsSshMode && !IsPluginsMode) grid.Width = new GridLength(catalogWidth);
                var spacer = (ColumnDefinition)Window.FindName("TitleCatalogSpacer");
                if (spacer != null) spacer.Width = new GridLength(catalogWidth + 22);
            };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Busy && !IsSshMode && !IsPluginsMode)
                {
                    search.Focus(); search.SelectAll(); args.Handled = true;
                }
            };
            Window.Closing += (sender, args) =>
            {
                if (Busy)
                {
                    args.Cancel = true;
                    if (request != null) request.Cancel();
                    SetStatus(request != null ? "正在取消镜像准备。" :
                        ejecting ? "正在请求 Windows 安全弹出。" : "请等待介质写入和校验结束。", "Muted");
                    return;
                }
                StopTerminalSession(true);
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
                SetStatus("请选择要写入的介质。", "Muted");
                await RefreshMediaAsync();
            };
            Get<Button>("GuideButton").Click += (sender, args) => OpenGuide();
            Get<Button>("AboutButton").Click += (sender, args) => ShowAbout();
            Get<Button>("ThemeButton").Click += (sender, args) => ShowThemeMenu();
            Get<Button>("DownloadsButton").Click += (sender, args) => ShowDownloads();
            Get<RadioButton>("FlashModeTab").Checked += (sender, args) => SwitchAppMode(false);
            Get<RadioButton>("SshModeTab").Checked += (sender, args) => SwitchAppMode(true);
            InitPluginsPane();
            InitSshWorkspace();
            Get<Button>("SshConnectButton").Click += (sender, args) => LaunchSsh();
            Get<Button>("SshCopyButton").Click += (sender, args) => CopySshCommand();
            Get<Button>("SshFillGatewayButton").Click += (sender, args) => FillGatewayIntoSsh("SshFeedback");
            Get<Button>("PluginFillGatewayButton").Click += (sender, args) => FillGatewayIntoSsh("PluginFeedback");
            Get<Button>("PluginInlineProbeButton").Click += async (sender, args) => await ProbeInlineSshAsync();
            WireSshFieldSync("SshHost", "PluginSshHost", true);
            WireSshFieldSync("SshPort", "PluginSshPort", false);
            WireSshFieldSync("SshUser", "PluginSshUser", false);
            WireTextHint("PluginCustomBox", "PluginCustomHint");
            var pluginCustomBox = Window.FindName("PluginCustomBox") as TextBox;
            var pluginCustomClear = Window.FindName("PluginCustomClear") as Button;
            if (pluginCustomBox != null && pluginCustomClear != null)
            {
                pluginCustomBox.TextChanged += (s, a) =>
                {
                    pluginCustomClear.Visibility = string.IsNullOrEmpty(pluginCustomBox.Text) ? Visibility.Collapsed : Visibility.Visible;
                };
                pluginCustomClear.Click += (s, a) =>
                {
                    pluginCustomBox.Text = "";
                    pluginCustomBox.Focus();
                };
            }
            WireTextHint("FirstBootAddress", "FirstBootAddressHint");
            WireTextHint("PppoeUser", "PppoeUserHint");
            WirePasswordReveal("FirstBootPassword", "FirstBootPasswordVisible", "FirstBootPasswordHint", "FirstBootPasswordToggle");
            WirePasswordReveal("FirstBootConfirmation", "FirstBootConfirmationVisible", "FirstBootConfirmationHint", "FirstBootConfirmationToggle");
            AttachNestedScrollWheelForwarding(images, Window.FindName("SelectionScroll") as ScrollViewer);
            WirePasswordReveal("PppoePassword", "PppoePasswordVisible", "PppoePasswordHint", "PppoePasswordToggle");
            AttachThemedContextMenuByNames(
                "SearchBox", "PluginSearchBox", "PluginCustomBox",
                "FirstBootAddress", "FirstBootPassword", "FirstBootPasswordVisible",
                "FirstBootConfirmation", "FirstBootConfirmationVisible",
                "PppoeUser", "PppoePassword", "PppoePasswordVisible",
                "SshHost", "SshPort", "SshUser",
                "PluginSshHost", "PluginSshPort", "PluginSshUser");
            InitTerminalDrawer();
            Get<Button>("WinMinButton").Click += (sender, args) => Window.WindowState = WindowState.Minimized;
            Get<Button>("WinMaxButton").Click += (sender, args) => Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            Get<Button>("WinCloseButton").Click += (sender, args) => Window.Close();
            Window.StateChanged += (sender, args) => { var icon = Get<System.Windows.Shapes.Path>("WinMaxIcon"); icon.Data = Geometry.Parse(Window.WindowState == WindowState.Maximized ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z" : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z"); };
            Get<Button>("GotoSshFromImage").Click += (sender, args) => { Get<RadioButton>("SshModeTab").IsChecked = true; ShowSshInitScriptDialog(); };
            Get<Button>("GotoSshFromComplete").Click += (sender, args) => { Get<RadioButton>("SshModeTab").IsChecked = true; };
            Get<Button>("ExportImageButton").Click += async (sender, args) => await ExportImageAsync();
            Get<Button>("SshProbeButton").Click += async (sender, args) => await ProbeSshAsync();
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
            Get<TextBox>("FirstBootAddress").TextChanged += (sender, args) =>
            {
                var fbClear = Window.FindName("FirstBootAddressClearBtn") as Button;
                if (fbClear != null)
                    fbClear.Visibility = string.IsNullOrEmpty(Get<TextBox>("FirstBootAddress").Text) ? Visibility.Collapsed : Visibility.Visible;
                UpdateActions();
            };
            var fbClearBtn = Window.FindName("FirstBootAddressClearBtn") as Button;
            if (fbClearBtn != null)
            {
                fbClearBtn.Click += (sender, args) =>
                {
                    var addrBox = Get<TextBox>("FirstBootAddress");
                    addrBox.Text = "";
                    addrBox.Focus();
                };
            }
            var fbGwBtn = Window.FindName("FirstBootFillGatewayBtn") as Button;
            if (fbGwBtn != null)
            {
                fbGwBtn.Click += (sender, args) =>
                {
                    string gw = NetworkGatewayHelper.GetPrimaryIpv4Gateway();
                    if (string.IsNullOrEmpty(gw))
                    {
                        SetInlineFieldHint("FirstBootAddressErr", "未检测到活动网关", "Accent");
                        return;
                    }
                    var addrBox = Get<TextBox>("FirstBootAddress");
                    addrBox.Text = gw + "/24";
                    addrBox.Focus();
                    addrBox.CaretIndex = addrBox.Text.Length;
                };
            }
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

        private static void AttachNestedScrollWheelForwarding(UIElement innerHost, ScrollViewer outerScroll)
        {
            if (innerHost == null || outerScroll == null) return;
            innerHost.PreviewMouseWheel += (sender, e) =>
            {
                if (e.Handled || e.Delta == 0) return;
                ScrollViewer inner = FindDescendantScrollViewer(innerHost);
                bool canInnerScroll = false;
                if (inner != null && inner.ScrollableHeight > 0.5)
                {
                    if (e.Delta < 0)
                        canInnerScroll = inner.VerticalOffset < inner.ScrollableHeight - 0.5;
                    else
                        canInnerScroll = inner.VerticalOffset > 0.5;
                }
                if (canInnerScroll) return;

                e.Handled = true;
                var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = sender
                };
                outerScroll.RaiseEvent(forwarded);
            };
        }

        private static ScrollViewer FindDescendantScrollViewer(DependencyObject root)
        {
            if (root == null) return null;
            var direct = root as ScrollViewer;
            if (direct != null) return direct;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var found = FindDescendantScrollViewer(child);
                if (found != null) return found;
            }
            return null;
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
            Show("FirstBootBroadband", FirstBootImage.SupportsPppoe(Image));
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
                entered.EnsureFitsScriptBlock();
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
            string pwd = Get<PasswordBox>("FirstBootPassword").Password;
            string confirm = Get<PasswordBox>("FirstBootConfirmation").Password;
            bool waitingConfirm = !valid && !string.IsNullOrEmpty(pwd) && string.IsNullOrEmpty(confirm) && problem == "两次输入的后台密码不一致。";
            bool expanded = Get<StackPanel>("FirstBootFields").Visibility == Visibility.Visible;
            var toggle = Get<Button>("FirstBootToggle");
            var toggleTitle = Window.FindName("FirstBootToggleTitle") as TextBlock;
            var statusBadge = Window.FindName("FirstBootStatusBadge") as Border;
            var statusText = Window.FindName("FirstBootStatusText") as TextBlock;
            string autoLabel;
            if (expanded)
            {
                if (toggleTitle != null) toggleTitle.Text = "首次启动设置　收起";
                if (statusBadge != null) { statusBadge.Visibility = Visibility.Collapsed; statusBadge.ToolTip = null; }
                autoLabel = "收起首次启动设置";
            }
            else
            {
                if (toggleTitle != null) toggleTitle.Text = "首次启动设置";
                if (statusBadge != null && statusText != null)
                {
                    statusBadge.Visibility = Visibility.Visible;
                    if (!valid && !waitingConfirm)
                    {
                        statusBadge.SetResourceReference(Border.BackgroundProperty, "Error");
                        statusBadge.Padding = new Thickness(8, 2, 8, 2);
                        statusBadge.ToolTip = problem;
                        statusText.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
                        statusText.Text = "需要修改";
                        autoLabel = "首次启动设置 需要修改：" + problem;
                    }
                    else if (waitingConfirm)
                    {
                        statusBadge.SetResourceReference(Border.BackgroundProperty, "Accent");
                        statusBadge.Padding = new Thickness(8, 2, 8, 2);
                        statusBadge.ToolTip = "请再次输入后台密码以确认。";
                        statusText.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
                        statusText.Text = "待确认密码";
                        autoLabel = "首次启动设置 待确认密码";
                    }
                    else if (settings != null)
                    {
                        statusBadge.SetResourceReference(Border.BackgroundProperty, "ReadySurface");
                        statusBadge.Padding = new Thickness(8, 2, 8, 2);
                        statusBadge.ToolTip = FirstBootSummary(settings);
                        statusText.SetResourceReference(TextBlock.ForegroundProperty, "Success");
                        statusText.Text = "已填写";
                        autoLabel = "首次启动设置 已填写";
                    }
                    else
                    {
                        statusBadge.Background = Brushes.Transparent;
                        statusBadge.Padding = new Thickness(0, 2, 0, 2);
                        statusBadge.ToolTip = null;
                        statusText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                        string subtitle = FirstBootImage.SupportsPppoe(Image) ? "· 内网与宽带拨号" : "· 内网地址与密码";
                        statusText.Text = subtitle;
                        autoLabel = "首次启动设置 " + subtitle;
                    }
                }
                else
                {
                    autoLabel = "展开首次启动设置";
                }
            }
            System.Windows.Automation.AutomationProperties.SetName(toggle, autoLabel);
            var feedback = Label("FirstBootFeedback");
            if (waitingConfirm)
            {
                feedback.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                feedback.Text = "请再次输入后台密码以确认。";
            }
            else
            {
                feedback.SetResourceReference(TextBlock.ForegroundProperty, valid ? (settings == null ? "Muted" : "Success") : "Error");
                feedback.Text = !valid ? problem : settings == null ? "留空的项目使用固件默认值。密码在本机转成带盐哈希。" :
                    FirstBootSummary(settings);
            }
            UpdateFirstBootFieldBorders();
            return valid;
        }

        private void SetValidationBorder(FrameworkElement target, string state)
        {
            if (target == null) return;
            DependencyProperty prop = target is Border ? Border.BorderBrushProperty : Control.BorderBrushProperty;
            if (state == "error")
                target.SetResourceReference(prop, "Error");
            else if (state == "waiting")
                target.SetResourceReference(prop, "Accent");
            else if (state == "ok")
                target.SetResourceReference(prop, "Success");
            else
                target.ClearValue(prop);
        }

        private void SetInlineFieldHint(string name, string text, string brushKey)
        {
            var tb = Window.FindName(name) as TextBlock;
            if (tb == null) return;
            if (string.IsNullOrEmpty(text))
            {
                tb.Text = "";
                tb.ToolTip = null;
                tb.Visibility = Visibility.Collapsed;
            }
            else
            {
                tb.Text = text;
                tb.ToolTip = text;
                tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
                tb.Visibility = Visibility.Visible;
            }
        }

        private static string ShortFieldError(string fullError)
        {
            if (string.IsNullOrEmpty(fullError)) return "";
            if (fullError.Contains("至少 8 个字符")) return "需 8–128 字节，无控制字符";
            if (fullError.Contains("不能包含空格")) return "不能含空格或换行";
            if (fullError.Contains("最多 128 个字节")) return "超出 128 字节";
            if (fullError.Contains("不支持中文")) return "不支持中文或全角";
            if (fullError.Contains("保留范围")) return "属于保留地址";
            if (fullError.Contains("网络地址或广播地址")) return "不能用网络/广播地址";
            if (fullError.Contains("有效的 IPv4")) return "IPv4 格式无效";
            return fullError;
        }

        private void UpdateFirstBootFieldBorders()
        {
            var addrBox = Window.FindName("FirstBootAddress") as TextBox;
            var addrBorder = Window.FindName("FirstBootAddressBorder") as Border;
            var pwdBox = Window.FindName("FirstBootPassword") as PasswordBox;
            var confirmBox = Window.FindName("FirstBootConfirmation") as PasswordBox;
            var pwdBorder = Window.FindName("FirstBootPasswordBorder") as Border;
            var confirmBorder = Window.FindName("FirstBootConfirmationBorder") as Border;
            var pppoeCheck = Window.FindName("FirstBootPppoe") as CheckBox;
            var pppoeUserBox = Window.FindName("PppoeUser") as TextBox;
            var pppoePwdBox = Window.FindName("PppoePassword") as PasswordBox;
            var pppoePwdBorder = Window.FindName("PppoePasswordBorder") as Border;

            string addr = addrBox != null ? addrBox.Text : "";
            string addrErr = string.IsNullOrEmpty(addr.Trim()) ? null : FirstBootSettings.ValidateAddress(addr);
            string addrState = string.IsNullOrEmpty(addr.Trim()) ? "default" : (addrErr == null ? "ok" : "error");
            SetValidationBorder(addrBorder, addrState);
            SetInlineFieldHint("FirstBootAddressErr", addrErr != null ? ShortFieldError(addrErr) : null, "Error");

            string pwd = pwdBox != null ? pwdBox.Password : "";
            string confirm = confirmBox != null ? confirmBox.Password : "";
            if (string.IsNullOrEmpty(pwd) && !string.IsNullOrEmpty(confirm) && confirmBox != null)
            {
                confirmBox.Clear();
                confirm = "";
            }
            if (confirmBorder != null) confirmBorder.IsEnabled = !string.IsNullOrEmpty(pwd);
            string pwdErr = FirstBootSettings.ValidateAdminPassword(pwd);
            string pwdState;
            string confirmState;
            if (string.IsNullOrEmpty(pwd))
            {
                pwdState = "default";
                confirmState = "default";
                SetInlineFieldHint("FirstBootPasswordErr", null, "Muted");
                SetInlineFieldHint("FirstBootConfirmationErr", null, "Muted");
            }
            else
            {
                pwdState = pwdErr == null ? "ok" : "error";
                SetInlineFieldHint("FirstBootPasswordErr", pwdErr != null ? ShortFieldError(pwdErr) : null, "Error");
                if (string.IsNullOrEmpty(confirm))
                {
                    confirmState = "waiting";
                    SetInlineFieldHint("FirstBootConfirmationErr", "请再输一次", "Accent");
                }
                else if (confirm != pwd)
                {
                    confirmState = "error";
                    SetInlineFieldHint("FirstBootConfirmationErr", "两次不一致", "Error");
                }
                else
                {
                    confirmState = pwdErr == null ? "ok" : "error";
                    SetInlineFieldHint("FirstBootConfirmationErr", null, "Muted");
                }
            }
            SetValidationBorder(pwdBorder, pwdState);
            SetValidationBorder(confirmBorder, confirmState);

            bool pppoeEnabled = FirstBootImage.SupportsPppoe(Image) && pppoeCheck != null && pppoeCheck.IsChecked == true;
            if (!pppoeEnabled)
            {
                if (pppoePwdBorder != null) pppoePwdBorder.IsEnabled = false;
                SetValidationBorder(pppoeUserBox, "default");
                SetValidationBorder(pppoePwdBorder, "default");
                SetInlineFieldHint("PppoeUserErr", null, "Muted");
                SetInlineFieldHint("PppoePasswordErr", null, "Muted");
            }
            else
            {
                string u = pppoeUserBox != null ? pppoeUserBox.Text : "";
                string p = pppoePwdBox != null ? pppoePwdBox.Password : "";
                if (pppoePwdBorder != null) pppoePwdBorder.IsEnabled = !string.IsNullOrEmpty(u);
                string uErr = FirstBootSettings.ValidatePppoeField(u, "宽带账号");
                string pErr = FirstBootSettings.ValidatePppoeField(p, "拨号密码");
                string uState = string.IsNullOrEmpty(u) ? (string.IsNullOrEmpty(p) ? "default" : "waiting") : (uErr == null ? "ok" : "error");
                string pState = string.IsNullOrEmpty(u) ? "default" : (string.IsNullOrEmpty(p) ? "waiting" : (pErr == null ? "ok" : "error"));
                SetValidationBorder(pppoeUserBox, uState);
                SetValidationBorder(pppoePwdBorder, pState);
                SetInlineFieldHint("PppoeUserErr",
                    !string.IsNullOrEmpty(u) ? (uErr != null ? ShortFieldError(uErr) : null) :
                    (!string.IsNullOrEmpty(p) ? "请填写账号" : null),
                    !string.IsNullOrEmpty(u) ? "Error" : "Accent");
                SetInlineFieldHint("PppoePasswordErr",
                    string.IsNullOrEmpty(u) ? null :
                    (!string.IsNullOrEmpty(p) ? (pErr != null ? ShortFieldError(pErr) : null) : "请填写密码"),
                    !string.IsNullOrEmpty(p) ? "Error" : "Accent");
            }
        }

        private static string FirstBootSummary(FirstBootSettings settings)
        {
            return String.Join("  ·  ", new[] {
                settings.ManageUrl.Length == 0 ? null : "新后台 " + settings.ManageUrl,
                settings.HasPassword ? "首次启动时更新后台密码" : null,
                settings.HasPppoe ? "已预设宽带拨号" : null,
                settings.Eth0AsWan ? "eth0 设为 WAN" : null,
                settings.UseHttps ? "HTTPS 访问后台" : null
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
            SetStatus(Device == null ? "选择设备开始制作。" : Image == null ? "选择适用的启动镜像。" : "可以下载镜像，也可以校验本地文件。", "Muted");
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
            Label("TargetStage").SetResourceReference(TextBlock.ForegroundProperty, Device == null ? "Accent" : "Ink");
            Label("ImageStage").SetResourceReference(TextBlock.ForegroundProperty, Device == null ? "Muted" : validated ? "Ink" : "Accent");
            Label("MediaStage").SetResourceReference(TextBlock.ForegroundProperty, writeComplete ? "Success" : validated ? "Accent" : "Muted");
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
            bool hasUpstreamSha = Image != null && Image.HasTrustedPublisherDigest;
            dropZone.SetResourceReference(Border.BorderBrushProperty, active ? "Accent" : validated ? (hasUpstreamSha ? "Success" : "Accent") : "ControlStroke");
            dropZone.SetResourceReference(Border.BackgroundProperty, active ? "Hover" : validated ? (hasUpstreamSha ? "ReadySurface" : "Inset") : "Inset");
            Label("DropTitle").Text = active ? "松开后校验此镜像" : validated ? (hasUpstreamSha ? "SHA-256 校验通过" : "已就绪（未提供上游 SHA-256）") : "已有镜像？拖到这里";
            Label("DropTitle").SetResourceReference(TextBlock.ForegroundProperty, active ? "Accent" : validated ? (hasUpstreamSha ? "Success" : "Muted") : "Ink");
            Get<Rectangle>("ProgressFill").SetResourceReference(Shape.FillProperty, validated ? (hasUpstreamSha ? "Success" : "Accent") : "Accent");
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
            if (path == null) { SetStatus("请选择一个 .img 或 .img.gz 文件。", "Error"); return; }
            await PrepareAsync(path);
        }

        private void SetStatus(string message, string brushKey)
        {
            var status = Label("StatusText");
            status.Text = message;
            status.ToolTip = string.IsNullOrEmpty(message) ? null : message;
            status.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            var dot = Get<Ellipse>("StatusDot");
            dot.SetResourceReference(Shape.FillProperty, brushKey);
            dot.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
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
            SetStatus(path == null ? "正在从官方目录下载并校验镜像…" : "正在校验本地镜像…", "Muted");
            UpdateActions();
            try
            {
                readyImage = await files.PrepareAsync(Source, Device, Image, path,
                    new Progress<int>(value => { if (request == current) SetProgress(value, true); }), current.Token);
                SetProgress(100, true);
                if (!Image.HasTrustedPublisherDigest)
                    SetStatus("已就绪（未提供可信上游 SHA-256，仅能确认本地一致性），核对硬件后可决定是否写入。", "Accent");
                else
                    SetStatus("SHA-256 校验通过。核对硬件后即可制作启动介质。", "Success");
            }
            catch (OperationCanceledException)
            {
                SetStatus(current.IsCancellationRequested ? "已取消镜像准备。" : "下载超时，请重试。", "Muted");
                Show("PrepareProgressRow", false);
            }
            catch (Exception failure)
            {
                SetStatus(failure.Message, "Error");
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
                    SetStatus(failure.Message, "Error");
                }
            }
            finally
            {
                detectingMedia = false;
                UpdateActions();
            }
            if (readyImage != null && readyImage != imagePath) await RefreshMediaAsync();
        }

        private void SetMediaProgress(string message, string colorKey, int percentage, bool indeterminate)
        {
            Show("MediaProgressRow", true);
            var bar = Get<ProgressBar>("MediaProgress");
            bar.IsIndeterminate = indeterminate;
            bar.Value = percentage;
            bar.SetResourceReference(Control.ForegroundProperty, colorKey);
            Label("MediaStatus").Text = message;
            Label("MediaStatus").SetResourceReference(TextBlock.ForegroundProperty, colorKey);
            SetStatus(message, colorKey);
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
            SetStatus("写入完成，已通过读回校验。", "Success");
        }

        private void SetEjectStatus(string message, string colorKey)
        {
            Show("EjectStatus", true);
            Label("EjectStatus").Text = message;
            Label("EjectStatus").SetResourceReference(TextBlock.ForegroundProperty, colorKey);
            SetStatus(message, colorKey);
        }

        private async Task EjectCompletedAsync()
        {
            if (Busy || !writeComplete || completedDisk == null || ejected) return;
            var disk = completedDisk;
            ejecting = true;
            UpdateActions();
            SetEjectStatus("正在请求 Windows 安全弹出…", "Muted");
            try
            {
                await Task.Run(() => MediaEject.Eject(disk));
                ejected = true;
                SetEjectStatus("已安全弹出，可以拔出介质。", "Success");
            }
            catch (Exception failure) { SetEjectStatus(failure.Message, "Error"); }
            finally { ejecting = false; UpdateActions(); }
        }

        private async Task WriteAsync()
        {
            FirstBootSettings settings;
            string problem;
            var disk = media.SelectedItem as MediaDisk;
            if (!write.IsEnabled || Busy || disk == null || readyImage == null || Image == null ||
                !TryReadFirstBoot(out settings, out problem)) return;
            if (!Image.HasTrustedPublisherDigest)
            {
                var warn = MessageBox.Show(Window,
                    "该镜像缺少可信发布者 SHA-256 校验值（状态：" + Image.EffectiveVerificationLevel + "）。\n仅传输链路由 HTTPS 保护，本地读回校验只能证明写入前后一致，无法证明镜像确实来自可信发布者且未被替换。\n\n确定仍明确允许写入此未验证镜像吗？",
                    "未提供可信上游校验值", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (warn != MessageBoxResult.Yes) return;
            }
            writing = true;
            UpdateActions();
            bool rescan = false;
            try
            {
                SetMediaProgress("正在准备写入镜像…", "Accent", 0, true);
                StagedImage staged;
                request = new CancellationTokenSource();
                UpdateActions();
                try
                {
                    staged = settings == null ? await files.PrepareRawAsync(readyImage, Image.sha256, disk.Size, request.Token) :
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
                    SetMediaProgress("等待 Windows 管理员授权…", "Accent", 0, true);
                    await MediaWorker.StartAsync(staged.Path, staged.Digest, disk, new Progress<MediaReport>(status =>
                    {
                        if (status.Phase == "rescan") { rescan = true; return; }
                        if (status.Phase == "check") SetMediaProgress("正在核对目标介质和镜像…", "Accent", 0, true);
                        if (status.Phase == "write") SetMediaProgress("正在写入磁盘 " + disk.Number + "  ·  " + status.Percent + "%", "Accent", status.Percent, false);
                        if (status.Phase == "verify") SetMediaProgress("正在读回校验  ·  " + status.Percent + "%", "Accent", status.Percent, false);
                    }));
                }
                ShowWriteComplete(disk, settings);
                // The image changes the partition identity. Capture it again before offering eject.
                try { completedDisk = await Task.Run(() => MediaDisk.List().SingleOrDefault(disk.SameDevice)); }
                catch (Exception) { completedDisk = null; }
                if (completedDisk == null)
                    SetEjectStatus("无法重新识别该介质。可在 Windows 任务栏查看安全删除选项。", "Muted");
                else if (rescan)
                    SetEjectStatus("Windows 未能刷新盘符。可先安全弹出介质。", "Muted");
            }
            catch (OperationCanceledException) { SetMediaProgress("已取消准备镜像。", "Muted", 0, false); }
            catch (Win32Exception failure)
            {
                SetMediaProgress(failure.NativeErrorCode == 1223 ? "已取消管理员授权。重新勾选确认即可重试。" : failure.Message, "Error", 0, false);
            }
            catch (Exception failure) { SetMediaProgress(failure.Message, "Error", 0, false); }
            finally { confirmed.IsChecked = false; writing = false; UpdateActions(); }
        }

        private void OpenGuide()
        {
            if (Device == null) return;
            string url = Device.Guide(Boot, Source);
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                SetStatus("已拦截不安全的指南链接协议。", "Error");
                return;
            }
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Win32Exception failure) { SetStatus(failure.Message, "Error"); }
        }

        private Window Dialog(string title, double width)
        {
            var dialog = new Window { Title = title, Owner = Window, Width = width, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                FontFamily = Window.FontFamily, FontSize = Window.FontSize,
                Language = Window.Language, UseLayoutRounding = true, SnapsToDevicePixels = true };
            dialog.Resources.MergedDictionaries.Add(Window.Resources);
            dialog.SetResourceReference(Control.BackgroundProperty, "Panel");
            dialog.SetResourceReference(Control.ForegroundProperty, "Ink");
            TextOptions.SetTextFormattingMode(dialog, TextOptions.GetTextFormattingMode(Window));
            TextOptions.SetTextRenderingMode(dialog, TextOptions.GetTextRenderingMode(Window));
            TextOptions.SetTextHintingMode(dialog, TextOptions.GetTextHintingMode(Window));
            dialog.SourceInitialized += (sender, args) => { int darkFlag = IsDarkTheme(currentTheme) ? 1 : 0; DwmSetWindowAttribute(new WindowInteropHelper(dialog).Handle, 20, ref darkFlag, sizeof(int)); };
            return dialog;
        }

        private void ShowAbout()
        {
            var dialog = Dialog("关于路舟", 460);
            var content = new StackPanel { Margin = new Thickness(22) };
            var info = new TextBlock {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 15,
                LineHeight = 23,
                Text = "路舟（基于开源 v0.5.7 增强 · 复刻 v0.9.7 主题界面）\n内部版本 " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) +
                    "\n\nOpenWrt / iStoreOS / ImmortalWrt / FanchmWrt\n使用 Windows 原生接口写入启动镜像并校验。"
            };
            info.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            content.Children.Add(info);
            using (var reader = new StreamReader(OpenResource("UiFontLicense")))
            {
                var box = new TextBox {
                    Text = reader.ReadToEnd(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 200, FontSize = 13,
                    Padding = new Thickness(10, 8, 10, 8),
                    BorderThickness = new Thickness(1)
                };
                box.SetResourceReference(Control.BackgroundProperty, "Inset");
                box.SetResourceReference(Control.ForegroundProperty, "Ink");
                box.SetResourceReference(Control.BorderBrushProperty, "Stroke");
                var expander = new Expander {
                    Header = "字体许可", Margin = new Thickness(0, 14, 0, 0),
                    Content = box
                };
                expander.SetResourceReference(Control.ForegroundProperty, "Ink");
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
            catch (UnauthorizedAccessException) { }
            return "midnight";
        }

        private static bool IsDarkTheme(string id)
        {
            return id == "midnight" || id == "slate" || id == "aurora";
        }

        private void ApplyTheme(string id)
        {
            currentTheme = id;
            try { File.WriteAllText(ThemeConfigPath, id); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            bool dark = IsDarkTheme(id);
            string canvas, panel, inset, editorSurface, inkHex, mutedHex, stroke, controlStroke;
            string acc, accHover, accPress, onAcc, hover, hoverStroke, pressed, sel, selStroke, dis, readyBg, err, ok;

            if (id == "pine")
            {
                canvas = "#EDF4F0"; panel = "#FFFFFF"; inset = "#F2F7F4"; editorSurface = "#E9F0EC"; inkHex = "#142B22"; mutedHex = "#3E5A4E";
                stroke = "#CBE0D5"; controlStroke = "#739485"; acc = "#1B6B4D"; accHover = "#14523B"; accPress = "#0E3B2A";
                onAcc = "#FFFFFF"; hover = "#DCF0E7"; hoverStroke = "#4E9A7D"; pressed = "#C6E5D7"; sel = "#E6F5EE"; selStroke = "#5E9F86";
                dis = "#E7ECE9"; readyBg = "#E4F5EC"; err = "#9B3029"; ok = "#0B6E4F";
            }
            else if (id == "sand")
            {
                canvas = "#F5F0E8"; panel = "#FFFFFF"; inset = "#FAF6F0"; editorSurface = "#EFEAE2"; inkHex = "#2F2418"; mutedHex = "#63513E";
                stroke = "#E3D6C5"; controlStroke = "#9E8A74"; acc = "#9C5A21"; accHover = "#7F4717"; accPress = "#61350F";
                onAcc = "#FFFFFF"; hover = "#F3E4D2"; hoverStroke = "#C2834A"; pressed = "#E9D2B7"; sel = "#F8ECE0"; selStroke = "#BD8350";
                dis = "#ECE7E0"; readyBg = "#E8F4EB"; err = "#A22F26"; ok = "#1D6B4A";
            }
            else if (id == "slate")
            {
                canvas = "#111A1B"; panel = "#172325"; inset = "#1C2B2D"; editorSurface = "#283B3F"; inkHex = "#CBDAD7"; mutedHex = "#869E9A";
                stroke = "#283B3E"; controlStroke = "#47666B"; acc = "#76E3CA"; accHover = "#98ECD8"; accPress = "#55CFAF";
                onAcc = "#0C1A17"; hover = "#213639"; hoverStroke = "#4D8E84"; pressed = "#284448"; sel = "#1E3A38"; selStroke = "#54B5A0";
                dis = "#182426"; readyBg = "#17352D"; err = "#FF8B84"; ok = "#6CE5B6";
            }
            else if (id == "aurora")
            {
                canvas = "#13111E"; panel = "#1A1728"; inset = "#221E34"; editorSurface = "#312B4A"; inkHex = "#D2CBE3"; mutedHex = "#9289AE";
                stroke = "#322B4A"; controlStroke = "#5A4F7D"; acc = "#CFA8FF"; accHover = "#DFC4FF"; accPress = "#B684F5";
                onAcc = "#1A102B"; hover = "#2A2442"; hoverStroke = "#7D66B0"; pressed = "#352D54"; sel = "#2E254B"; selStroke = "#9A7CE0";
                dis = "#1D192B"; readyBg = "#1C3530"; err = "#FF8B9A"; ok = "#74E2B8";
            }
            else if (id == "midnight")
            {
                canvas = "#11161F"; panel = "#18202C"; inset = "#1E2836"; editorSurface = "#2B394D"; inkHex = "#C9D4E3"; mutedHex = "#8696AC";
                stroke = "#2A3648"; controlStroke = "#495B75"; acc = "#8AB4FF"; accHover = "#A8C7FF"; accPress = "#6C9DF5";
                onAcc = "#0E1726"; hover = "#243247"; hoverStroke = "#5576A8"; pressed = "#2C3E57"; sel = "#21324B"; selStroke = "#5C83BF";
                dis = "#1A222E"; readyBg = "#16332D"; err = "#FF8A80"; ok = "#6FE0B3";
            }
            else
            {
                canvas = "#ECF2F9"; panel = "#FFFFFF"; inset = "#F1F6FC"; editorSurface = "#EAEEF4"; inkHex = "#172A43"; mutedHex = "#354A64";
                stroke = "#CEDBEB"; controlStroke = "#7B8FAA"; acc = "#1451AC"; accHover = "#103D85"; accPress = "#092A62";
                onAcc = "#FFFFFF"; hover = "#D9E8FF"; hoverStroke = "#4F7BC6"; pressed = "#C7DBFC"; sel = "#EAF2FF"; selStroke = "#6487C0";
                dis = "#E8EDF4"; readyBg = "#E8F7F0"; err = "#9B3029"; ok = "#086757";
            }

            SetBrush("CanvasSurface", canvas); SetBrush("Panel", panel); SetBrush("Inset", inset); SetBrush("EditorSurface", editorSurface);
            SetBrush("Ink", inkHex); SetBrush("Muted", mutedHex); SetBrush("Stroke", stroke);
            SetBrush("ControlStroke", controlStroke); SetBrush("Accent", acc); SetBrush("AccentHover", accHover);
            SetBrush("AccentPressed", accPress); SetBrush("OnAccent", onAcc); SetBrush("Hover", hover);
            SetBrush("HoverStroke", hoverStroke); SetBrush("Pressed", pressed); SetBrush("Selected", sel);
            SetBrush("SelectedStroke", selStroke); SetBrush("DisabledSurface", dis); SetBrush("ReadySurface", readyBg);
            SetBrush("SshDeviceSelected", dark ? sel : hover);
            SetBrush("Error", err); SetBrush("Success", ok);
            var ws = new LinearGradientBrush(ColorFromHex(panel), ColorFromHex(canvas), new Point(0, 0), new Point(1, 1));
            ws.Freeze();
            Window.Resources["Workspace"] = ws;

            var handle = new WindowInteropHelper(Window).Handle;
            if (handle != IntPtr.Zero)
            {
                int darkFlag = dark ? 1 : 0;
                DwmSetWindowAttribute(handle, 20, ref darkFlag, sizeof(int));
                int cornerPref = 2; // DWMWCP_ROUND
                try { DwmSetWindowAttribute(handle, 33, ref cornerPref, sizeof(int)); } catch { }
            }
        }

        private void SetBrush(string key, string hex)
        {
            var b = new SolidColorBrush(ColorFromHex(hex));
            b.Freeze();
            Window.Resources[key] = b;
            if (Application.Current != null)
            {
                Application.Current.Resources[key] = b;
            }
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

        private bool IsPluginsMode
        {
            get
            {
                var tab = Window == null ? null : (RadioButton)Window.FindName("SshSubTabPlugins");
                return IsSshMode && tab != null && tab.IsChecked == true;
            }
        }

        private void SyncWorkspaceVisibility()
        {
            if (Window == null) return;
            bool ssh = IsSshMode;
            bool flash = !ssh;
            Show("StageBar", flash);
            Show("CatalogCard", flash);
            var catalogCol = Window.FindName("CatalogColumn") as ColumnDefinition;
            var catalogGap = Window.FindName("CatalogGapColumn") as ColumnDefinition;
            if (catalogCol != null)
            {
                double catalogWidth = Window.ActualWidth > 0 && Window.ActualWidth < 1040 ? 320 : 380;
                catalogCol.Width = flash ? new GridLength(catalogWidth) : new GridLength(0);
            }
            if (catalogGap != null) catalogGap.Width = flash ? new GridLength(18) : new GridLength(0);
            Show("SshPane", ssh);
            Show("Welcome", flash && Device == null);
            Show("SelectionPane", flash && Device != null);
            if (ssh)
            {
                SetStatus("", "Muted");
            }
            else if (!Busy)
            {
                SetStatus(Device == null ? "选择设备开始制作。" : Image == null ? "选择适用的启动镜像。" : "可以下载镜像，也可以校验本地文件。", "Muted");
            }
            wasFlashMode = flash;
            if (IsPluginsMode) SyncSshFieldsFromMain();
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
                try { SetSshTargetValues(expected, null, null, false); }
                finally { updating = prev; }
            }
        }

        private void WireSshFieldSync(string mainName, string pluginName, bool markHostEdited)
        {
            var mainBox = (TextBox)Window.FindName(mainName);
            var pluginBox = (TextBox)Window.FindName(pluginName);
            if (mainBox != null)
            {
                mainBox.TextChanged += (sender, args) =>
                {
                    if (!updating && markHostEdited) sshHostEdited = true;
                    if (syncingSshFields || pluginBox == null) return;
                    syncingSshFields = true;
                    try { if (pluginBox.Text != mainBox.Text) pluginBox.Text = mainBox.Text; }
                    finally { syncingSshFields = false; }
                };
            }
            if (pluginBox != null)
            {
                pluginBox.TextChanged += (sender, args) =>
                {
                    if (!updating && markHostEdited) sshHostEdited = true;
                    if (syncingSshFields || mainBox == null) return;
                    syncingSshFields = true;
                    try { if (mainBox.Text != pluginBox.Text) mainBox.Text = pluginBox.Text; }
                    finally { syncingSshFields = false; }
                };
            }
        }

        private void SyncSshFieldsFromMain()
        {
            var mainHost = (TextBox)Window.FindName("SshHost");
            var mainPort = (TextBox)Window.FindName("SshPort");
            var mainUser = (TextBox)Window.FindName("SshUser");
            SetSshTargetValues(
                mainHost != null ? mainHost.Text : null,
                mainPort != null ? mainPort.Text : null,
                mainUser != null ? mainUser.Text : null,
                false);
        }

        private void SetSshTargetValues(string host, string port, string user, bool markEdited)
        {
            syncingSshFields = true;
            try
            {
                if (host != null)
                {
                    var a = (TextBox)Window.FindName("SshHost");
                    var b = (TextBox)Window.FindName("PluginSshHost");
                    if (a != null && a.Text != host) a.Text = host;
                    if (b != null && b.Text != host) b.Text = host;
                    if (markEdited) sshHostEdited = true;
                }
                if (port != null)
                {
                    var a = (TextBox)Window.FindName("SshPort");
                    var b = (TextBox)Window.FindName("PluginSshPort");
                    if (a != null && a.Text != port) a.Text = port;
                    if (b != null && b.Text != port) b.Text = port;
                }
                if (user != null)
                {
                    var a = (TextBox)Window.FindName("SshUser");
                    var b = (TextBox)Window.FindName("PluginSshUser");
                    if (a != null && a.Text != user) a.Text = user;
                    if (b != null && b.Text != user) b.Text = user;
                }
            }
            finally { syncingSshFields = false; }
        }

        private void FillGatewayIntoSsh(string feedbackTarget)
        {
            string gw = NetworkGatewayHelper.GetPrimaryIpv4Gateway();
            if (string.IsNullOrEmpty(gw))
            {
                SetFeedback(feedbackTarget, "未检测到活动网卡的 IPv4 默认网关，请手动填写路由器 IP。", "Muted");
                return;
            }
            SetSshTargetValues(gw, null, null, true);
            SetFeedback(feedbackTarget, "[OK] 已填入当前活动网卡默认网关：" + gw, "Success");
        }

        private void WireTextHint(string boxName, string hintName)
        {
            var box = (TextBox)Window.FindName(boxName);
            var hint = (TextBlock)Window.FindName(hintName);
            if (box == null || hint == null) return;
            hint.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;
            box.TextChanged += (sender, args) =>
            {
                hint.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;
            };
        }

        private void WirePasswordHint(string boxName, string hintName)
        {
            var box = (PasswordBox)Window.FindName(boxName);
            var hint = (TextBlock)Window.FindName(hintName);
            if (box == null || hint == null) return;
            hint.Visibility = string.IsNullOrEmpty(box.Password) ? Visibility.Visible : Visibility.Collapsed;
            box.PasswordChanged += (sender, args) =>
            {
                hint.Visibility = string.IsNullOrEmpty(box.Password) ? Visibility.Visible : Visibility.Collapsed;
            };
        }

        private void WirePasswordReveal(string pwdName, string textName, string hintName, string toggleName)
        {
            var pwdBox = (PasswordBox)Window.FindName(pwdName);
            var textBox = (TextBox)Window.FindName(textName);
            var hint = (TextBlock)Window.FindName(hintName);
            var toggle = (Button)Window.FindName(toggleName);
            if (pwdBox == null || textBox == null || hint == null || toggle == null) return;
            bool showing = false;
            bool syncing = false;
            Action updateHint = delegate
            {
                string cur = showing ? textBox.Text : pwdBox.Password;
                hint.Visibility = string.IsNullOrEmpty(cur) ? Visibility.Visible : Visibility.Collapsed;
            };
            updateHint();
            pwdBox.PasswordChanged += (sender, args) =>
            {
                if (syncing) return;
                syncing = true;
                textBox.Text = pwdBox.Password;
                syncing = false;
                updateHint();
            };
            textBox.TextChanged += (sender, args) =>
            {
                if (syncing) return;
                syncing = true;
                pwdBox.Password = textBox.Text;
                syncing = false;
                updateHint();
            };
            toggle.Click += (sender, args) =>
            {
                showing = !showing;
                if (showing)
                {
                    syncing = true;
                    textBox.Text = pwdBox.Password;
                    syncing = false;
                    pwdBox.Visibility = Visibility.Collapsed;
                    textBox.Visibility = Visibility.Visible;
                    toggle.Content = "隐藏";
                    textBox.Focus();
                    textBox.CaretIndex = textBox.Text.Length;
                }
                else
                {
                    syncing = true;
                    pwdBox.Password = textBox.Text;
                    syncing = false;
                    textBox.Visibility = Visibility.Collapsed;
                    pwdBox.Visibility = Visibility.Visible;
                    toggle.Content = "显示";
                    pwdBox.Focus();
                }
                updateHint();
            };
        }

        private void EchoTerminalIfOpen(string targetLabel, string message, string brushKey)
        {
            var drawer = (Border)Window.FindName("TerminalDrawer");
            if (drawer == null || drawer.Visibility != Visibility.Visible) return;
            string display = string.IsNullOrEmpty(targetLabel) ? message : ("[" + targetLabel + "] " + message);
            Label("TerminalHintText").Text = display;
            Show("TerminalSendYesButton", false);
            Show("TerminalHintRow", true);
            bool hasRunning = terminalSession != null && terminalSession.IsRunning;
            if (!hasRunning)
            {
                AppendTerminalSystemLine(display, brushKey);
                if (brushKey == "Error")
                {
                    Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Error");
                }
            }
        }

        private async Task ProbeInlineSshAsync()
        {
            string host = Get<TextBox>("SshHost").Text.Trim();
            string portText = Get<TextBox>("SshPort").Text.Trim();
            int port;
            if (!IsSafeSshHost(host))
            {
                string msg = "主机格式无效：请填写有效的 IPv4 地址（如 192.168.1.1）、IPv6 或域名（如 router.lan）。";
                SetFeedback("PluginFeedback", msg, "Error");
                EchoTerminalIfOpen("已拦截 · " + (string.IsNullOrEmpty(host) ? "空地址" : host), msg, "Error");
                return;
            }
            if (!Int32.TryParse(portText, out port) || port < 1 || port > 65535)
            {
                string msg = "端口需在 1–65535 之间。";
                SetFeedback("PluginFeedback", msg, "Error");
                EchoTerminalIfOpen("已拦截 · 端口 " + portText, msg, "Error");
                return;
            }
            SetFeedback("PluginFeedback", "正在检测 " + host + ":" + port + " 连通性…", "Muted");
            bool ok = await CheckTcpReachableAsync(host, port);
            if (ok)
            {
                string msg = "[OK] " + host + ":" + port + " 端口可达，可以直接探测或安装插件。";
                SetFeedback("PluginFeedback", msg, "Success");
                EchoTerminalIfOpen("", msg, "Success");
            }
            else
            {
                string msg = "[不可达] 无法连接 " + host + ":" + port + "，可直接修改上方 SSH 地址或点击「网关」。";
                SetFeedback("PluginFeedback", msg, "Error");
                EchoTerminalIfOpen("", msg, "Error");
            }
        }

        private bool ShowSshUnreachableRetryDialog(string failedHost, int failedPort, string currentUser, string actionLabel)
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = "目标不可达 — 修改 SSH 地址",
                Width = 480,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20, 18, 20, 16),
                Margin = new Thickness(12)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "Error");

            var root = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = "无法连接 " + failedHost + ":" + failedPort,
                FontSize = 16.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            root.Children.Add(titleBlock);

            var desc = new TextBlock
            {
                Text = "请确认路由器地址、端口和用户名，修改后可直接重试「" + actionLabel + "」，不会丢失当前已选内容。",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Margin = new Thickness(0, 0, 0, 12)
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            root.Children.Add(desc);

            var form = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });

            var hostCol = new StackPanel();
            var hostLbl = new TextBlock { Text = "主机 IP / 域名", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            hostLbl.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var hostBox = new TextBox { Text = failedHost, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4), FontSize = 13 };
            hostBox.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            hostBox.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
            hostBox.SetResourceReference(TextBoxBase.SelectionBrushProperty, "HoverStroke");
            hostCol.Children.Add(hostLbl);
            hostCol.Children.Add(hostBox);
            Grid.SetColumn(hostCol, 0);
            form.Children.Add(hostCol);

            var portCol = new StackPanel();
            var portLbl = new TextBlock { Text = "端口", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            portLbl.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var portBox = new TextBox { Text = failedPort.ToString(), MinHeight = 32, Padding = new Thickness(8, 4, 8, 4), FontSize = 13 };
            portBox.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            portBox.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
            portBox.SetResourceReference(TextBoxBase.SelectionBrushProperty, "HoverStroke");
            portCol.Children.Add(portLbl);
            portCol.Children.Add(portBox);
            Grid.SetColumn(portCol, 2);
            form.Children.Add(portCol);

            var userCol = new StackPanel();
            var userLbl = new TextBlock { Text = "用户名", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            userLbl.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var userBox = new TextBox { Text = currentUser, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4), FontSize = 13 };
            userBox.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            userBox.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
            userBox.SetResourceReference(TextBoxBase.SelectionBrushProperty, "HoverStroke");
            userCol.Children.Add(userLbl);
            userCol.Children.Add(userBox);
            Grid.SetColumn(userCol, 4);
            form.Children.Add(userCol);

            root.Children.Add(form);

            var quickRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            var quickLbl = new TextBlock { Text = "快捷填入：", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) };
            quickLbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            quickRow.Children.Add(quickLbl);
            string[] presets = { "192.168.1.1", "192.168.100.1", "192.168.8.1" };
            for (int i = 0; i < presets.Length; i++)
            {
                string addr = presets[i];
                var chip = new Button { Content = addr, MinHeight = 26, Padding = new Thickness(8, 2, 8, 2), FontSize = 12, Margin = new Thickness(0, 0, 6, 4) };
                chip.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
                chip.Click += (s, a) => { hostBox.Text = addr; hostBox.Focus(); hostBox.SelectAll(); };
                quickRow.Children.Add(chip);
            }
            string detectedGw = NetworkGatewayHelper.GetPrimaryIpv4Gateway();
            if (!string.IsNullOrEmpty(detectedGw) && Array.IndexOf(presets, detectedGw) < 0)
            {
                var gwChip = new Button { Content = "当前网关 " + detectedGw, MinHeight = 26, Padding = new Thickness(8, 2, 8, 2), FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };
                gwChip.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
                gwChip.Click += (s, a) => { hostBox.Text = detectedGw; hostBox.Focus(); hostBox.SelectAll(); };
                quickRow.Children.Add(gwChip);
            }
            root.Children.Add(quickRow);

            var errText = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
            errText.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            root.Children.Add(errText);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "取消", MinWidth = 84, MinHeight = 34, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 10, 0) };
            cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
            var retryBtn = new Button { Content = "更新目标并重试", MinWidth = 124, MinHeight = 34, Padding = new Thickness(16, 4, 16, 4), IsDefault = true };
            retryBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            retryBtn.Click += (s, a) =>
            {
                string h = hostBox.Text.Trim();
                string u = userBox.Text.Trim();
                int p;
                if (!IsSafeSshHost(h))
                {
                    errText.Text = "主机格式无效：请填写有效的 IPv4 地址（如 192.168.1.1）、IPv6 或域名（如 router.lan）。";
                    errText.Visibility = Visibility.Visible;
                    return;
                }
                if (!IsSafeSshUser(u))
                {
                    errText.Text = "用户名格式无效：仅允许字母、数字、下划线、点或连字符。";
                    errText.Visibility = Visibility.Visible;
                    return;
                }
                if (!Int32.TryParse(portBox.Text.Trim(), out p) || p < 1 || p > 65535)
                {
                    errText.Text = "端口需在 1–65535 之间。";
                    errText.Visibility = Visibility.Visible;
                    return;
                }
                SetSshTargetValues(h, p.ToString(), u, true);
                dlg.DialogResult = true;
                dlg.Close();
            };
            btnRow.Children.Add(cancelBtn);
            btnRow.Children.Add(retryBtn);
            root.Children.Add(btnRow);

            card.Child = root;
            dlg.Content = card;
            dlg.Loaded += (s, a) => { hostBox.Focus(); hostBox.SelectAll(); };
            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };
            return dlg.ShowDialog() == true;
        }

        private void InitTerminalDrawer()
        {
            var toggleBtn = (Button)Window.FindName("TerminalToggleButton");
            if (toggleBtn != null) toggleBtn.Click += (s, a) => ToggleTerminalDrawer();

            var copyBtn = (Button)Window.FindName("TerminalCopyLogButton");
            if (copyBtn != null) copyBtn.Click += (s, a) =>
            {
                var doc = (FlowDocument)Window.FindName("TerminalDocument");
                if (doc == null) return;
                var range = new TextRange(doc.ContentStart, doc.ContentEnd);
                string txt = range.Text;
                if (!string.IsNullOrEmpty(txt)) Clipboard.SetText(txt);
            };

            var clearBtn = (Button)Window.FindName("TerminalClearLogButton");
            if (clearBtn != null) clearBtn.Click += (s, a) => ClearTerminalOutput();

            var expandBtn = (Button)Window.FindName("TerminalExpandButton");
            if (expandBtn != null) expandBtn.Click += (s, a) =>
            {
                terminalExpanded = !terminalExpanded;
                var drawer = (Border)Window.FindName("TerminalDrawer");
                if (drawer != null) drawer.Height = terminalExpanded ? 410 : 260;
                expandBtn.Content = terminalExpanded ? "还原" : "加高";
            };

            var stopBtn = (Button)Window.FindName("TerminalStopButton");
            if (stopBtn != null) stopBtn.Click += (s, a) => StopTerminalSession(false);

            var closeBtn = (Button)Window.FindName("TerminalCloseButton");
            if (closeBtn != null) closeBtn.Click += (s, a) =>
            {
                terminalOpenBeforeFlash = false;
                Show("TerminalDrawer", false);
            };

            var sendYesBtn = (Button)Window.FindName("TerminalSendYesButton");
            if (sendYesBtn != null) sendYesBtn.Click += (s, a) =>
            {
                if (terminalSession != null && terminalSession.IsRunning)
                {
                    terminalSession.WriteText("yes\r");
                    Show("TerminalHintRow", false);
                    Show("TerminalSendYesButton", false);
                    FocusTerminalInput();
                }
            };

            var maskBtn = (Button)Window.FindName("TerminalMaskToggleButton");
            if (maskBtn != null) maskBtn.Click += (s, a) => SetTerminalPasswordMode(!terminalPasswordMode, true, true);

            var ctrlCBtn = (Button)Window.FindName("TerminalCtrlCButton");
            if (ctrlCBtn != null) ctrlCBtn.Click += (s, a) =>
            {
                if (terminalSession != null && terminalSession.IsRunning)
                    terminalSession.WriteText("\x03");
                FocusTerminalInput();
            };

            var enterBtn = (Button)Window.FindName("TerminalEnterButton");
            if (enterBtn != null) enterBtn.Click += (s, a) =>
            {
                if (terminalSession != null && terminalSession.IsRunning)
                    terminalSession.WriteText("\r");
                FocusTerminalInput();
            };

            var sendBtn = (Button)Window.FindName("TerminalSendButton");
            if (sendBtn != null) sendBtn.Click += (s, a) => SendTerminalInput();

            var termOut = Window.FindName("TerminalOutput") as RichTextBox;
            if (termOut != null) termOut.ContextMenu = BuildThemedTextContextMenu();

            var inputBox = (TextBox)Window.FindName("TerminalInputBox");
            var clearInputBtn = Window.FindName("TerminalClearInputButton") as Button;
            if (clearInputBtn != null && inputBox != null)
            {
                clearInputBtn.Click += (s, a) =>
                {
                    inputBox.Text = "";
                    inputBox.Focus();
                };
            }
            if (inputBox != null)
            {
                inputBox.ContextMenu = BuildThemedTextContextMenu();
                inputBox.TextChanged += (s, a) => UpdateTerminalInputHints();
                inputBox.PreviewKeyDown += (s, a) =>
                {
                    if (a.Key == Key.Enter)
                    {
                        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                        {
                            int caret = inputBox.CaretIndex;
                            string text = inputBox.Text ?? "";
                            string nl = Environment.NewLine;
                            inputBox.Text = text.Insert(caret, nl);
                            inputBox.CaretIndex = caret + nl.Length;
                            a.Handled = true;
                        }
                        else
                        {
                            SendTerminalInput();
                            a.Handled = true;
                        }
                    }
                    else if (a.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && string.IsNullOrEmpty(inputBox.SelectedText))
                    {
                        if (terminalSession != null && terminalSession.IsRunning) terminalSession.WriteText("\x03");
                        a.Handled = true;
                    }
                };
            }

            var pwdBox = (PasswordBox)Window.FindName("TerminalPasswordBox");
            if (pwdBox != null)
            {
                pwdBox.PasswordChanged += (s, a) => UpdateTerminalInputHints();
                pwdBox.PreviewKeyDown += (s, a) =>
                {
                    if (a.Key == Key.Enter) { SendTerminalInput(); a.Handled = true; }
                };
            }

            var pwdPlainBox = (TextBox)Window.FindName("TerminalPasswordPlainBox");
            if (pwdPlainBox != null)
            {
                pwdPlainBox.ContextMenu = BuildThemedTextContextMenu();
                pwdPlainBox.TextChanged += (s, a) => UpdateTerminalInputHints();
                pwdPlainBox.PreviewKeyDown += (s, a) =>
                {
                    if (a.Key == Key.Enter) { SendTerminalInput(); a.Handled = true; }
                    else if (a.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && string.IsNullOrEmpty(pwdPlainBox.SelectedText))
                    {
                        if (terminalSession != null && terminalSession.IsRunning) terminalSession.WriteText("\x03");
                        a.Handled = true;
                    }
                };
            }

            var quickBtn = (Button)Window.FindName("TerminalQuickCmdButton");
            var quickPopup = (Popup)Window.FindName("TerminalQuickCmdPopup");
            if (quickBtn != null && quickPopup != null)
            {
                quickBtn.Click += (s, a) =>
                {
                    RebuildTerminalQuickCmdMenu();
                    quickPopup.IsOpen = !quickPopup.IsOpen;
                };
            }
            UpdateTerminalInputHints();
        }

        private void ToggleTerminalDrawer()
        {
            var drawer = (Border)Window.FindName("TerminalDrawer");
            if (drawer == null) return;
            bool show = drawer.Visibility != Visibility.Visible;
            drawer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            terminalOpenBeforeFlash = show;
            if (show) FocusTerminalInput();
        }

        private void OpenTerminalDrawer()
        {
            var sshTab = Window.FindName("SshModeTab") as RadioButton;
            if (sshTab != null && sshTab.IsChecked != true) sshTab.IsChecked = true;
            var cfgTab = Window.FindName("SshSubTabConfig") as RadioButton;
            if (cfgTab != null && cfgTab.IsChecked != true) cfgTab.IsChecked = true;
            var noDev = Window.FindName("SshNoDeviceState") as UIElement;
            var activePanel = Window.FindName("SshActiveDevicePanel") as UIElement;
            if (noDev != null) noDev.Visibility = Visibility.Collapsed;
            if (activePanel != null) activePanel.Visibility = Visibility.Visible;
            Show("TerminalDrawer", true);
        }

        private void AttachThemedContextMenuByNames(params string[] names)
        {
            if (names == null) return;
            for (int i = 0; i < names.Length; i++)
            {
                var fe = Window.FindName(names[i]) as FrameworkElement;
                if (fe != null) fe.ContextMenu = BuildThemedTextContextMenu();
            }
        }

        private ContextMenu BuildThemedTextContextMenu()
        {
            var menu = new ContextMenu();
            if (Window.Resources.Contains(typeof(ContextMenu)))
                menu.Style = Window.Resources[typeof(ContextMenu)] as Style;
            var itemStyle = Window.Resources.Contains(typeof(MenuItem)) ? Window.Resources[typeof(MenuItem)] as Style : null;
            var sepStyle = Window.Resources.Contains(MenuItem.SeparatorStyleKey) ? Window.Resources[MenuItem.SeparatorStyleKey] as Style : null;

            var cut = new MenuItem { Header = "剪切", Command = ApplicationCommands.Cut };
            var copy = new MenuItem { Header = "复制", Command = ApplicationCommands.Copy };
            var paste = new MenuItem { Header = "粘贴", Command = ApplicationCommands.Paste };
            var selectAll = new MenuItem { Header = "全选", Command = ApplicationCommands.SelectAll };
            if (itemStyle != null)
            {
                cut.Style = itemStyle;
                copy.Style = itemStyle;
                paste.Style = itemStyle;
                selectAll.Style = itemStyle;
            }
            var sep = new Separator();
            if (sepStyle != null) sep.Style = sepStyle;

            paste.Click += (s, a) =>
            {
                var pb = menu.PlacementTarget as PasswordBox;
                if (pb != null) { pb.Paste(); a.Handled = true; }
            };
            selectAll.Click += (s, a) =>
            {
                var pb = menu.PlacementTarget as PasswordBox;
                if (pb != null) { pb.SelectAll(); a.Handled = true; }
            };

            menu.Items.Add(cut);
            menu.Items.Add(copy);
            menu.Items.Add(paste);
            menu.Items.Add(sep);
            menu.Items.Add(selectAll);
            menu.Opened += (s, a) =>
            {
                var pb = menu.PlacementTarget as PasswordBox;
                if (pb != null)
                {
                    cut.Visibility = Visibility.Collapsed;
                    copy.Visibility = Visibility.Collapsed;
                    paste.Visibility = Visibility.Visible;
                    selectAll.Visibility = Visibility.Visible;
                    paste.Command = null;
                    selectAll.Command = null;
                    return;
                }
                paste.Command = ApplicationCommands.Paste;
                selectAll.Command = ApplicationCommands.SelectAll;
                var target = menu.PlacementTarget as System.Windows.Controls.Primitives.TextBoxBase;
                bool readOnly = (target != null && target.IsReadOnly);
                copy.Visibility = Visibility.Visible;
                cut.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
                paste.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
            };
            return menu;
        }

        private void FocusTerminalInput()
        {
            if (terminalPasswordPromptActive)
            {
                if (terminalPasswordMode)
                {
                    var p = (PasswordBox)Window.FindName("TerminalPasswordBox");
                    if (p != null) p.Focus();
                }
                else
                {
                    var pp = (TextBox)Window.FindName("TerminalPasswordPlainBox");
                    if (pp != null) pp.Focus();
                }
            }
            else
            {
                var t = (TextBox)Window.FindName("TerminalInputBox");
                if (t != null) t.Focus();
            }
        }

        private void UpdateTerminalInputHints()
        {
            var hint = (TextBlock)Window.FindName("TerminalInputHint");
            if (hint == null) return;
            var inputBox = (TextBox)Window.FindName("TerminalInputBox");
            var pwdBox = (PasswordBox)Window.FindName("TerminalPasswordBox");
            var pwdPlainBox = (TextBox)Window.FindName("TerminalPasswordPlainBox");
            bool isEmpty;
            if (terminalPasswordPromptActive)
            {
                isEmpty = terminalPasswordMode
                    ? (pwdBox == null || string.IsNullOrEmpty(pwdBox.Password))
                    : (pwdPlainBox == null || string.IsNullOrEmpty(pwdPlainBox.Text));
                hint.Text = "请输入 SSH 密码，按回车发送（不落盘）";
            }
            else
            {
                isEmpty = inputBox == null || string.IsNullOrEmpty(inputBox.Text);
                hint.Text = "输入命令或回答，按回车发送（如 yes）";
            }
            hint.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            var clearBtn = Window.FindName("TerminalClearInputButton") as Button;
            if (clearBtn != null)
            {
                clearBtn.IsEnabled = (!terminalPasswordPromptActive && !isEmpty);
            }
        }

        private void SetTerminalPasswordMode(bool masked, bool focus, bool preserveText)
        {
            var pwdBox = (PasswordBox)Window.FindName("TerminalPasswordBox");
            var pwdPlainBox = (TextBox)Window.FindName("TerminalPasswordPlainBox");
            if (preserveText && terminalPasswordPromptActive)
            {
                if (masked != terminalPasswordMode && pwdBox != null && pwdPlainBox != null)
                {
                    if (masked) { pwdBox.Password = pwdPlainBox.Text; pwdPlainBox.Clear(); }
                    else { pwdPlainBox.Text = pwdBox.Password; pwdPlainBox.CaretIndex = pwdPlainBox.Text.Length; pwdBox.Clear(); }
                }
                terminalPasswordMode = masked;
            }
            else
            {
                terminalPasswordPromptActive = masked;
                terminalPasswordMode = masked;
                if (!masked)
                {
                    if (pwdBox != null) pwdBox.Clear();
                    if (pwdPlainBox != null) pwdPlainBox.Clear();
                }
            }
            Show("TerminalInputBox", !terminalPasswordPromptActive);
            Show("TerminalPasswordBox", terminalPasswordPromptActive && terminalPasswordMode);
            Show("TerminalPasswordPlainBox", terminalPasswordPromptActive && !terminalPasswordMode);
            var maskBtn = (Button)Window.FindName("TerminalMaskToggleButton");
            if (maskBtn != null)
            {
                maskBtn.Visibility = terminalPasswordPromptActive ? Visibility.Visible : Visibility.Collapsed;
                maskBtn.Content = terminalPasswordMode ? "显示" : "隐藏";
                maskBtn.ToolTip = terminalPasswordMode ? "显示当前输入的明文" : "隐藏输入内容（切换为密码掩码）";
            }
            UpdateTerminalInputHints();
            if (focus) FocusTerminalInput();
        }

        private void SendTerminalInput()
        {
            if (terminalSession == null || !terminalSession.IsRunning)
            {
                Label("TerminalHintText").Text = "当前没有运行中的 SSH 会话，请先在上方点击连接、探测或安装。";
                Show("TerminalSendYesButton", false);
                Show("TerminalHintRow", true);
                return;
            }
            SetFeedback("SshFeedback", "", "Muted");
            if (terminalPasswordPromptActive)
            {
                var pwdBox = (PasswordBox)Window.FindName("TerminalPasswordBox");
                var pwdPlainBox = (TextBox)Window.FindName("TerminalPasswordPlainBox");
                string pwd = terminalPasswordMode
                    ? (pwdBox == null ? "" : pwdBox.Password)
                    : (pwdPlainBox == null ? "" : pwdPlainBox.Text);
                if (string.IsNullOrEmpty(pwd))
                {
                    Label("TerminalHintText").Text = "密码为空，请先输入 SSH 密码后再发送；若路由器确实无密码，请直接点击「回车」。";
                    Show("TerminalSendYesButton", false);
                    Show("TerminalHintRow", true);
                    FocusTerminalInput();
                    return;
                }
                if (pwdBox != null) pwdBox.Clear();
                if (pwdPlainBox != null) pwdPlainBox.Clear();
                terminalSession.WriteText(pwd + "\r");
                AppendTerminalSystemLine("[已发送密码，正在等待路由器验证…]", "Muted");
                SetTerminalPasswordMode(false, true, false);
                Show("TerminalHintRow", false);
            }
            else
            {
                var inputBox = (TextBox)Window.FindName("TerminalInputBox");
                if (inputBox == null) return;
                string text = inputBox.Text;
                inputBox.Clear();
                terminalSession.WriteText(text + "\r");
                inputBox.Focus();
            }
        }

        private void ClearTerminalOutput()
        {
            var doc = (FlowDocument)Window.FindName("TerminalDocument");
            if (doc != null) doc.Blocks.Clear();
            terminalCurrentParagraph = null;
            terminalLineCount = 0;
            terminalLineProbe.Length = 0;
            terminalHostKeyPromptShown = false;
            terminalHostChangedShown = false;
            Show("TerminalHintRow", false);
            Show("TerminalSendYesButton", false);
        }

        private void AppendTerminalSystemLine(string text, string colorKey)
        {
            var doc = (FlowDocument)Window.FindName("TerminalDocument");
            if (doc == null) return;
            var p = new Paragraph { Margin = new Thickness(0, 2, 0, 2) };
            bool isStopAlert = !string.IsNullOrEmpty(text) && (text.Contains("已手动停止") || text.Contains("会话已断开") || text.Contains("会话已正常结束") || text.Contains("会话已结束") || text.Contains("连接失败") || text.Contains("已退出（退出码"));
            string resolvedColorKey = isStopAlert ? "Error" : colorKey;
            var run = new Run(text);
            run.SetResourceReference(TextElement.ForegroundProperty, resolvedColorKey);
            if (isStopAlert || resolvedColorKey == "Error")
            {
                run.FontSize = 14.5;
                run.FontWeight = FontWeights.SemiBold;
            }
            p.Inlines.Add(run);
            doc.Blocks.Add(p);
            terminalCurrentParagraph = null;
            terminalLineCount++;
            TrimTerminalLines();
            var rtb = (RichTextBox)Window.FindName("TerminalOutput");
            if (rtb != null) rtb.ScrollToEnd();
        }

        private void SetTerminalConnState(string text, string brushKey)
        {
            var lbl = Window.FindName("TerminalConnStateText") as TextBlock;
            if (lbl != null)
            {
                lbl.Text = text ?? "";
                lbl.SetResourceReference(TextBlock.ForegroundProperty, string.IsNullOrEmpty(brushKey) ? "Muted" : brushKey);
            }
        }

        private void TrimTerminalLines()
        {
            var doc = (FlowDocument)Window.FindName("TerminalDocument");
            if (doc == null) return;
            while (terminalLineCount > TerminalMaxLines && doc.Blocks.FirstBlock != null)
            {
                doc.Blocks.Remove(doc.Blocks.FirstBlock);
                terminalLineCount--;
            }
        }

        private static string MakeSshSessionKey(string user, string host, int port)
        {
            return ((user ?? "").Trim().ToLowerInvariant()) + "@" + ((host ?? "").Trim().ToLowerInvariant()) + ":" + port;
        }

        private void SetSshDeviceConnectedState(SshDeviceItem connectedDevice)
        {
            if (sshDeviceStore == null || sshDeviceStore.Devices == null) return;
            string connectedId = connectedDevice == null ? null : connectedDevice.Id;
            bool matchBySessionKey = connectedDevice != null && !string.IsNullOrEmpty(activeSshSessionKey);
            for (int i = 0; i < sshDeviceStore.Devices.Count; i++)
            {
                var d = sshDeviceStore.Devices[i];
                if (d == null) continue;
                if (matchBySessionKey)
                {
                    string devKey = MakeSshSessionKey(
                        string.IsNullOrEmpty(d.User) ? "root" : d.User.Trim(),
                        (d.Host ?? "").Trim(),
                        d.Port);
                    d.IsConnected = string.Equals(devKey, activeSshSessionKey, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    d.IsConnected = (connectedId != null && d.Id == connectedId);
                }
            }
            var list = Window.FindName("SshDeviceList") as ListBox;
            if (list != null) list.Items.Refresh();
        }

        private void StopTerminalSession(bool silent)
        {
            var session = terminalSession;
            terminalSession = null;
            string prevTaskTarget = activeTerminalFeedbackTarget;
            string prevTaskKind = activeTerminalTaskKind;
            activeTerminalTaskKind = null;
            activeTerminalFeedbackTarget = null;
            pendingTerminalAutoScript = null;
            pluginProbeCaptureActive = false;
            pluginProbeCaptureTarget = null;
            pluginProbeNeedsSysInfoAfter = false;
            pluginProbeCaptureBuffer.Length = 0;
            activeSshSessionKey = null;
            terminalAutoPasswordSent = false;
            terminalAwaitingInitialAuth = false;
            terminalSessionEncryptedPassword = null;
            sshSysInfoAutoCapturedForSession = false;
            sshSysInfoCaptureActive = false;
            sshSysInfoCaptureBuffer.Length = 0;
            rfiNeedRebootPromptShown = false;
            lock (terminalQueueLock) { terminalPendingChunks.Clear(); }
            terminalLineProbe.Length = 0;
            if (session != null)
            {
                try { session.Dispose(); } catch (Exception) { }
            }
            SetSshDeviceConnectedState(null);
            ResetSshSysInfoPanel("未连接", "会话已断开；重新连接后自动刷新。");
            SetTerminalConnState("未连接", "Muted");
            var sshFbStop = Label("SshFeedback");
            if (sshFbStop != null && !string.IsNullOrEmpty(sshFbStop.Text) && sshFbStop.Text.StartsWith("正在连接", StringComparison.Ordinal))
                SetFeedback("SshFeedback", "已断开", "Muted");
            SetTerminalPasswordMode(false, false, false);
            var stopBtn = (Button)Window.FindName("TerminalStopButton");
            if (stopBtn != null) stopBtn.Visibility = Visibility.Collapsed;
            if (!silent)
            {
                Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Error");
                AppendTerminalSystemLine("[已手动停止当前终端会话]", "Error");
                SetTerminalPasswordMode(false, false, false);
                Show("TerminalHintRow", false);
                Show("TerminalSendYesButton", false);
                if (!string.IsNullOrEmpty(prevTaskTarget))
                {
                    string stoppedLabel = prevTaskKind == "probe" ? "环境探测" : (prevTaskKind == "install" ? "在线插件安装" : "终端会话");
                    SetFeedback(prevTaskTarget, stoppedLabel + "已手动停止。", "Muted");
                }
            }
        }

        private void EnqueueTerminalOutput(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            lock (terminalQueueLock)
            {
                terminalPendingChunks.Enqueue(chunk);
            }
            if (Interlocked.CompareExchange(ref terminalFlushScheduled, 1, 0) == 0)
            {
                Window.Dispatcher.BeginInvoke(new Action(FlushTerminalOutput), System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void FlushTerminalOutput()
        {
            try
            {
                var doc = (FlowDocument)Window.FindName("TerminalDocument");
                var rtb = (RichTextBox)Window.FindName("TerminalOutput");
                if (doc == null || rtb == null || terminalParser == null) return;

                bool stickToBottom = (rtb.VerticalOffset + rtb.ViewportHeight) >= (rtb.ExtentHeight - 28);
                var batch = new System.Text.StringBuilder();
                lock (terminalQueueLock)
                {
                    while (terminalPendingChunks.Count > 0) batch.Append(terminalPendingChunks.Dequeue());
                }
                if (batch.Length == 0) return;

                var tokens = terminalParser.Feed(batch.ToString());
                for (int i = 0; i < tokens.Count; i++)
                {
                    var tk = tokens[i];
                    if (tk.Kind == AnsiTokenKind.NewLine)
                    {
                        EnsureTerminalParagraph(doc);
                        terminalCurrentParagraph = null;
                        terminalLineCount++;
                        terminalLineProbe.Length = 0;
                    }
                    else if (tk.Kind == AnsiTokenKind.CarriageReturn)
                    {
                        if (terminalCurrentParagraph != null) terminalCurrentParagraph.Inlines.Clear();
                        terminalLineProbe.Length = 0;
                    }
                    else if (tk.Kind == AnsiTokenKind.Backspace)
                    {
                        if (terminalLineProbe.Length > 0) terminalLineProbe.Length--;
                        if (terminalCurrentParagraph != null && terminalCurrentParagraph.Inlines.LastInline is Run)
                        {
                            var lastRun = (Run)terminalCurrentParagraph.Inlines.LastInline;
                            if (lastRun.Text.Length > 1) lastRun.Text = lastRun.Text.Substring(0, lastRun.Text.Length - 1);
                            else terminalCurrentParagraph.Inlines.Remove(lastRun);
                        }
                    }
                    else if (tk.Kind == AnsiTokenKind.Text && !string.IsNullOrEmpty(tk.Text))
                    {
                        EnsureTerminalParagraph(doc);
                        if (tk.ColorKey == "Ink" && !tk.Bold)
                        {
                            AppendSemanticColoredText(terminalCurrentParagraph, tk.Text);
                        }
                        else
                        {
                            var run = new Run(tk.Text);
                            run.SetResourceReference(TextElement.ForegroundProperty, tk.ColorKey);
                            if (tk.Bold) run.FontWeight = FontWeights.SemiBold;
                            terminalCurrentParagraph.Inlines.Add(run);
                        }
                        terminalLineProbe.Append(tk.Text);
                    }
                }
                TrimTerminalLines();
                UpdateTerminalSmartHints(terminalLineProbe.ToString(), batch.ToString());
                if (stickToBottom) rtb.ScrollToEnd();
            }
            finally
            {
                Interlocked.Exchange(ref terminalFlushScheduled, 0);
                bool hasMore;
                lock (terminalQueueLock) { hasMore = terminalPendingChunks.Count > 0; }
                if (hasMore && Interlocked.CompareExchange(ref terminalFlushScheduled, 1, 0) == 0)
                {
                    Window.Dispatcher.BeginInvoke(new Action(FlushTerminalOutput), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }

        private static void AppendSemanticColoredText(Paragraph para, string text)
        {
            if (para == null || string.IsNullOrEmpty(text)) return;
            string trimmed = text.Trim();
            if (trimmed.StartsWith("=== ", StringComparison.Ordinal) && trimmed.EndsWith(" ===", StringComparison.Ordinal))
            {
                var h = new Run(text) { FontWeight = FontWeights.SemiBold };
                h.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                para.Inlines.Add(h);
                return;
            }
            string[] tags = new[] {
                "[OK]", "[正常]", "[已安装]", "[空闲]", "[无需扩容]", "[充足]",
                "[ERROR]", "[WARN]", "[冲突]", "[失败]", "[不可达]",
                "[CHECK]", "[TIP]", "[提示]", "[阶段一]", "[阶段二]",
                "[SKIP]", "[未监听]", "[未安装]", "[INFO]"
            };
            string[] colors = new[] {
                "Success", "Success", "Success", "Success", "Success", "Success",
                "Error", "Error", "Error", "Error", "Error",
                "Accent", "Accent", "Accent", "Accent", "Accent",
                "Muted", "Muted", "Muted", "Muted"
            };
            int pos = 0;
            while (pos < text.Length)
            {
                int bestIdx = -1;
                int bestTag = -1;
                for (int t = 0; t < tags.Length; t++)
                {
                    int idx = text.IndexOf(tags[t], pos, StringComparison.Ordinal);
                    if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
                    {
                        bestIdx = idx;
                        bestTag = t;
                    }
                }
                if (bestIdx < 0)
                {
                    var tail = new Run(text.Substring(pos));
                    tail.SetResourceReference(TextElement.ForegroundProperty, "Ink");
                    para.Inlines.Add(tail);
                    break;
                }
                if (bestIdx > pos)
                {
                    var before = new Run(text.Substring(pos, bestIdx - pos));
                    before.SetResourceReference(TextElement.ForegroundProperty, "Ink");
                    para.Inlines.Add(before);
                }
                string tag = tags[bestTag];
                var colored = new Run(tag);
                colored.SetResourceReference(TextElement.ForegroundProperty, colors[bestTag]);
                if (colors[bestTag] == "Error" || colors[bestTag] == "Success") colored.FontWeight = FontWeights.SemiBold;
                para.Inlines.Add(colored);
                pos = bestIdx + tag.Length;
            }
        }

        private void EnsureTerminalParagraph(FlowDocument doc)
        {
            if (terminalCurrentParagraph == null)
            {
                terminalCurrentParagraph = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };
                doc.Blocks.Add(terminalCurrentParagraph);
            }
        }

        private void UpdateTerminalSmartHints(string currentLine, string rawBatch)
        {
            if (terminalSession == null || !terminalSession.IsRunning) return;
            string combined = ((rawBatch ?? "") + "\n" + (currentLine ?? "")).ToLowerInvariant();
            if (string.IsNullOrEmpty(combined)) return;
            if (terminalAutoPasswordSent)
            {
                if (combined.Contains("permission denied") || combined.Contains("authentication failed") || combined.Contains("access denied"))
                {
                    terminalAutoPasswordSent = false;
                    terminalAwaitingInitialAuth = false;
                    terminalSessionEncryptedPassword = null;
                    OpenTerminalDrawer();
                    Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Error");
                    SetTerminalConnState("验证失败", "Error");
                    Label("TerminalHintText").Text = "已保存的加密密码验证失败，请检查密码或手动输入。";
                    Show("TerminalSendYesButton", false);
                    Show("TerminalHintRow", true);
                    UpdateActiveTaskFeedback("已保存的加密密码验证失败，请在「终端」页签检查或手动输入密码。", "Error");
                    return;
                }
                bool hasPwdPrompt = combined.Contains("password:") || combined.Contains("password：") || combined.Contains("passphrase") || combined.Contains("continue connecting");
                bool looksLoggedIn = combined.Contains("~#") || combined.Contains(":/#") || combined.Contains("# ") || combined.Contains("$ ") || combined.Contains("openwrt") || combined.Contains("busybox") || combined.Contains("immortalwrt") || combined.Contains("istoreos");
                if (!hasPwdPrompt && looksLoggedIn)
                {
                    terminalAutoPasswordSent = false;
                    terminalAwaitingInitialAuth = false;
                    terminalSessionEncryptedPassword = null;
                    Show("TerminalHintRow", false);
                    Show("TerminalSendYesButton", false);
                    Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Success");
                    SetTerminalConnState("已连接", "Success");
                    SetSshDeviceConnectedState(activeSshDevice);
                    var sshFbOk = Label("SshFeedback");
                    if (sshFbOk != null && !string.IsNullOrEmpty(sshFbOk.Text) && sshFbOk.Text.StartsWith("正在连接", StringComparison.Ordinal))
                        SetFeedback("SshFeedback", "已连接 " + (string.IsNullOrEmpty(activeSshSessionKey) ? "" : activeSshSessionKey), "Success");
                    UpdateActiveTaskFeedback(activeTerminalTaskKind == "probe" ? "已连接路由器，正在执行环境探测…" : "已连接路由器，正在执行安装任务…", "Success");
                    bool hasRealPrompt = combined.Contains("~#") || combined.Contains(":/#") || combined.Contains("# ") || combined.Contains("$ ");
                    bool sentAutoScript = false;
                    if (hasRealPrompt && !string.IsNullOrEmpty(pendingTerminalAutoScript) && terminalSession != null && terminalSession.IsRunning)
                    {
                        string autoScript = pendingTerminalAutoScript;
                        pendingTerminalAutoScript = null;
                        try { terminalSession.WriteText(autoScript); sentAutoScript = true; } catch (Exception) { }
                    }
                    if (!sshSysInfoAutoCapturedForSession && string.IsNullOrEmpty(pendingTerminalAutoScript) && !pluginProbeCaptureActive)
                    {
                        sshSysInfoAutoCapturedForSession = true;
                        if (!sentAutoScript)
                        {
                            var ignoredTask = RefreshSshSysInfoAsync(true);
                        }
                    }
                    return;
                }
            }
            if (sshSysInfoCaptureActive)
            {
                TryConsumeSysInfoCaptureChunk(rawBatch);
            }
            if (pluginProbeCaptureActive)
            {
                TryConsumePluginProbeCaptureChunk(rawBatch);
            }
            if (!rfiNeedRebootPromptShown && System.Text.RegularExpressions.Regex.IsMatch(rawBatch ?? "", @"(?m)^[ \t]*RFI_NEED_REBOOT=1[ \t]*\r?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                rfiNeedRebootPromptShown = true;
                PromptExpandRebootAndWait();
            }
            bool hasAnyAuthPrompt = combined.Contains("password:") || combined.Contains("password：") || combined.Contains("passphrase") || combined.Contains("permission denied") || combined.Contains("authentication failed") || combined.Contains("access denied") || combined.Contains("continue connecting");
            if (!sshSysInfoAutoCapturedForSession && !terminalPasswordMode && !hasAnyAuthPrompt && (combined.Contains("~#") || combined.Contains(":/#") || combined.Contains("busybox") || combined.Contains("openwrt") || combined.Contains("immortalwrt") || combined.Contains("istoreos")))
            {
                terminalAwaitingInitialAuth = false;
                terminalSessionEncryptedPassword = null;
                Show("TerminalHintRow", false);
                Show("TerminalSendYesButton", false);
                Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Success");
                SetTerminalConnState("已连接", "Success");
                SetSshDeviceConnectedState(activeSshDevice);
                var sshFbOk = Label("SshFeedback");
                if (sshFbOk != null && !string.IsNullOrEmpty(sshFbOk.Text) && sshFbOk.Text.StartsWith("正在连接", StringComparison.Ordinal))
                    SetFeedback("SshFeedback", "已连接 " + (string.IsNullOrEmpty(activeSshSessionKey) ? "" : activeSshSessionKey), "Success");
                if (!string.IsNullOrEmpty(activeTerminalTaskKind))
                    UpdateActiveTaskFeedback(activeTerminalTaskKind == "probe" ? "已连接路由器，正在执行环境探测…" : "已连接路由器，正在执行安装任务…", "Success");
                bool hasRealPrompt = combined.Contains("~#") || combined.Contains(":/#") || combined.Contains("# ") || combined.Contains("$ ");
                bool sentAutoScript = false;
                if (hasRealPrompt && !string.IsNullOrEmpty(pendingTerminalAutoScript) && terminalSession != null && terminalSession.IsRunning)
                {
                    string autoScript = pendingTerminalAutoScript;
                    pendingTerminalAutoScript = null;
                    try { terminalSession.WriteText(autoScript); sentAutoScript = true; } catch (Exception) { }
                }
                if (string.IsNullOrEmpty(pendingTerminalAutoScript) && !pluginProbeCaptureActive)
                {
                    sshSysInfoAutoCapturedForSession = true;
                    if (!sentAutoScript)
                    {
                        var ignoredTask = RefreshSshSysInfoAsync(true);
                    }
                }
            }
            if (!terminalHostChangedShown && combined.Contains("remote host identification has changed"))
            {
                terminalHostChangedShown = true;
                OpenTerminalDrawer();
                Label("TerminalHintText").Text = "检测到主机指纹变更（路由器重刷固件后常见）。确认是本人设备后，可清理旧指纹再连接。";
                Show("TerminalSendYesButton", false);
                Show("TerminalHintRow", true);
                UpdateActiveTaskFeedback("检测到主机指纹变更，请在「终端」页签确认处理。", "Error");
            }
            else if (!terminalHostKeyPromptShown && combined.Contains("are you sure you want to continue connecting"))
            {
                terminalHostKeyPromptShown = true;
                OpenTerminalDrawer();
                Label("TerminalHintText").Text = "首次连接此主机，需确认信任其 SSH 指纹：";
                Show("TerminalSendYesButton", true);
                Show("TerminalHintRow", true);
                UpdateActiveTaskFeedback("首次连接此主机，请在「终端」页签确认信任 SSH 指纹。", "Accent");
            }
            else if (!terminalPasswordMode && (combined.Contains("password:") || combined.Contains("password：") || combined.Contains("passphrase for key") || combined.Contains("enter passphrase")))
            {
                if (terminalAwaitingInitialAuth && !terminalAutoPasswordSent && !combined.Contains("passphrase") && !string.IsNullOrEmpty(terminalSessionEncryptedPassword) && terminalSession != null && terminalSession.IsRunning)
                {
                    string savedPwd = SshDeviceService.UnprotectPassword(terminalSessionEncryptedPassword);
                    if (!string.IsNullOrEmpty(savedPwd))
                    {
                        terminalAutoPasswordSent = true;
                        terminalSession.WriteText(savedPwd + "\r");
                        AppendTerminalSystemLine("[已使用 Windows DPAPI 加密保存的密码自动应答]", "Muted");
                        Label("TerminalHintText").Text = "已自动填入已保存的加密密码，正在等待验证…";
                        Show("TerminalSendYesButton", false);
                        Show("TerminalHintRow", true);
                        UpdateActiveTaskFeedback("已使用加密保存的密码自动应答，正在等待路由器响应…", "Accent");
                        return;
                    }
                }
                OpenTerminalDrawer();
                SetTerminalPasswordMode(true, true, false);
                Label("TerminalHintText").Text = "检测到密码提示，已自动切换为隐藏输入（按回车发送，不落盘）。";
                Show("TerminalSendYesButton", false);
                Show("TerminalHintRow", true);
                UpdateActiveTaskFeedback("需要手动输入 SSH 密码，请在「终端」页签输入后按回车。", "Accent");
            }
        }

        private static string FormatSshExitMessage(int code)
        {
            if (code == 0) return "[会话已正常结束]";
            if (code == 1) return "[会话已结束：远端命令执行失败或主动中断（退出码 1）]";
            if (code == 2) return "[会话已结束：命令参数或脚本语法错误（退出码 2）]";
            if (code == 126) return "[会话已结束：远端命令无执行权限（退出码 126）]";
            if (code == 127) return "[会话已结束：远端缺少所需命令（退出码 127）]";
            if (code == 130) return "[会话已结束：已收到 Ctrl+C 中断（退出码 130）]";
            if (code == 255) return "[SSH 连接已断开：可能是密码错误、连接超时、拒绝连接或主机指纹不匹配（退出码 255）]";
            if (code == -1) return "[会话已结束：无法获取退出状态（退出码 -1）]";
            return "[会话已结束（退出码 " + code + "）]";
        }

        private void UpdateActiveTaskFeedback(string message, string brushKey)
        {
            if (string.IsNullOrEmpty(activeTerminalFeedbackTarget)) return;
            SetFeedback(activeTerminalFeedbackTarget, message, brushKey);
        }

        private static string FormatPluginTaskExitFeedback(string kind, int code, out string brushKey)
        {
            string taskLabel = kind == "probe" ? "环境探测" : (kind == "install" ? "在线插件安装" : "终端任务");
            if (code == 0)
            {
                brushKey = "Success";
                return kind == "probe"
                    ? "环境探测完成，可在「终端」页签查看架构、包管理器与剩余空间。"
                    : (kind == "install" ? "在线插件安装已完成，可在「终端」页签查看详细输出。" : taskLabel + "已正常结束。");
            }
            brushKey = "Error";
            if (code == 130) return taskLabel + "已中断（退出码 130，可在「终端」页签查看详情）。";
            if (code == 255) return taskLabel + "失败：SSH 连接断开（可能是密码错误、连接超时或主机指纹不匹配，退出码 255，可在「终端」页签查看详情）。";
            if (code == -1) return taskLabel + "已结束：远端提前断开连接或无法获取退出状态（退出码 -1，可在「终端」页签查看详情）。";
            return taskLabel + "已结束，但返回异常退出码 " + code + "（可在「终端」页签查看详情）。";
        }

        private bool LaunchSshCommandUnified(string title, string sshArgs, string fallbackCmdArgs, string feedbackTarget, string successMsg)
        {
            return LaunchSshCommandUnified(title, sshArgs, fallbackCmdArgs, feedbackTarget, successMsg, true);
        }

        private bool LaunchSshCommandUnified(string title, string sshArgs, string fallbackCmdArgs, string feedbackTarget, string successMsg, bool switchToTerminal)
        {
            string sshExe = ConPtySession.FindSshExecutable();
            if (ConPtySession.IsSupported && !string.IsNullOrEmpty(sshExe))
            {
                return LaunchCustomExecutableInTerminal(title, sshExe, sshArgs, fallbackCmdArgs, feedbackTarget, successMsg, switchToTerminal);
            }
            if (fallbackCmdArgs.Length > 7900)
            {
                SetFeedback(feedbackTarget, "当前环境不支持内置终端且命令行过长（" + fallbackCmdArgs.Length + " 字符），请使用「复制脚本」手动执行。", "Error");
                return false;
            }
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", fallbackCmdArgs) { UseShellExecute = true });
                SetFeedback(feedbackTarget, successMsg, "Success");
                return true;
            }
            catch (Exception failure)
            {
                SetFeedback(feedbackTarget, "无法启动终端：" + failure.Message, "Error");
                return false;
            }
        }

        private bool LaunchCustomExecutableInTerminal(string title, string exePath, string exeArgs, string fallbackCmdArgs, string feedbackTarget, string successMsg, bool switchToTerminal)
        {
            return LaunchCustomExecutableInTerminal(title, exePath, exeArgs, fallbackCmdArgs, feedbackTarget, successMsg, switchToTerminal, null);
        }

        private bool LaunchCustomExecutableInTerminal(string title, string exePath, string exeArgs, string fallbackCmdArgs, string feedbackTarget, string successMsg, bool switchToTerminal, string expectedTargetKey)
        {
            string tempFileToClean = pendingTempCmdFile;
            pendingTempCmdFile = null;
            if (ConPtySession.IsSupported && !string.IsNullOrEmpty(exePath))
            {
                if (terminalSession != null && terminalSession.IsRunning)
                {
                    if (!ShowThemedDialog("内置终端正在运行", "当前已有 SSH 会话正在运行。是否终止它并启动「" + title + "」？", "终止并启动", "取消", false))
                    {
                        if (!string.IsNullOrEmpty(tempFileToClean))
                        {
                            try { if (System.IO.File.Exists(tempFileToClean)) System.IO.File.Delete(tempFileToClean); } catch { }
                        }
                        return false;
                    }
                    string savedAutoScript = pendingTerminalAutoScript;
                    bool savedProbeCapture = pluginProbeCaptureActive;
                    string savedProbeTarget = pluginProbeCaptureTarget;
                    bool savedProbeNeedsSysInfo = pluginProbeNeedsSysInfoAfter;
                    StopTerminalSession(true);
                    pendingTerminalAutoScript = savedAutoScript;
                    pluginProbeCaptureActive = savedProbeCapture;
                    pluginProbeCaptureTarget = savedProbeTarget;
                    pluginProbeNeedsSysInfoAfter = savedProbeNeedsSysInfo;
                }

                string commandLine = "\"" + exePath + "\" " + exeArgs;
                if (commandLine.Length > 28000)
                {
                    if (!string.IsNullOrEmpty(tempFileToClean))
                    {
                        try { if (System.IO.File.Exists(tempFileToClean)) System.IO.File.Delete(tempFileToClean); } catch { }
                    }
                    SetFeedback(feedbackTarget, "生成的命令行过长（" + commandLine.Length + " 字符），请使用「复制脚本」手动执行。", "Error");
                    return false;
                }

                string launchKey = expectedTargetKey;
                if (string.IsNullOrEmpty(launchKey))
                {
                    try
                    {
                        string lh = Get<TextBox>("SshHost").Text.Trim();
                        string lu = Get<TextBox>("SshUser").Text.Trim();
                        int lp = 22;
                        Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out lp);
                        launchKey = MakeSshSessionKey(lu, lh, lp);
                    }
                    catch { }
                }
                bool matchesActiveDevice = false;
                if (activeSshDevice != null && activeSshDevice.HasSavedPassword && !string.IsNullOrEmpty(launchKey))
                {
                    string devKey = MakeSshSessionKey(
                        string.IsNullOrEmpty(activeSshDevice.User) ? "root" : activeSshDevice.User.Trim(),
                        (activeSshDevice.Host ?? "").Trim(),
                        activeSshDevice.Port);
                    matchesActiveDevice = string.Equals(devKey, launchKey, StringComparison.OrdinalIgnoreCase);
                }

                if (switchToTerminal) OpenTerminalDrawer();
                ClearTerminalOutput();
                terminalAutoPasswordSent = false;
                terminalAwaitingInitialAuth = matchesActiveDevice;
                terminalSessionEncryptedPassword = matchesActiveDevice
                    ? activeSshDevice.EncryptedPassword
                    : null;
                terminalParser = new AnsiStreamParser();
                Label("TerminalTitle").Text = title;
                Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Accent");
                SetTerminalConnState("连接中…", "Accent");
                Show("TerminalStopButton", true);
                SetTerminalPasswordMode(false, true, false);
                AppendTerminalSystemLine("[内置终端已启动] " + title, "Muted");

                var session = new ConPtySession();
                terminalSession = session;
                string launchedTaskKind = string.Equals(feedbackTarget, "PluginFeedback", StringComparison.Ordinal)
                    ? ((title != null && title.StartsWith("环境探测", StringComparison.Ordinal)) ? "probe" : "install")
                    : null;
                string launchedFeedbackTarget = launchedTaskKind != null ? feedbackTarget : null;
                activeTerminalTaskKind = launchedTaskKind;
                activeTerminalFeedbackTarget = launchedFeedbackTarget;
                session.OutputReceived += EnqueueTerminalOutput;
                session.Exited += code =>
                {
                    if (!string.IsNullOrEmpty(tempFileToClean))
                    {
                        try { if (System.IO.File.Exists(tempFileToClean)) System.IO.File.Delete(tempFileToClean); } catch { }
                    }
                    Window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (terminalSession != session) return;
                        FlushTerminalOutput();
                        string exitedKind = activeTerminalTaskKind;
                        string exitedTarget = activeTerminalFeedbackTarget;
                        bool closedAfterAutoPwd = terminalAutoPasswordSent;
                        activeTerminalTaskKind = null;
                        activeTerminalFeedbackTarget = null;
                        pendingTerminalAutoScript = null;
                        pluginProbeCaptureActive = false;
                        pluginProbeCaptureTarget = null;
                        pluginProbeNeedsSysInfoAfter = false;
                        pluginProbeCaptureBuffer.Length = 0;
                        terminalSession = null;
                        activeSshSessionKey = null;
                        terminalAutoPasswordSent = false;
                        terminalAwaitingInitialAuth = false;
                        terminalSessionEncryptedPassword = null;
                        sshSysInfoAutoCapturedForSession = false;
                        sshSysInfoCaptureActive = false;
                        sshSysInfoCaptureBuffer.Length = 0;
                        rfiNeedRebootPromptShown = false;
                        lock (terminalQueueLock) { terminalPendingChunks.Clear(); }
                        terminalLineProbe.Length = 0;
                        SetSshDeviceConnectedState(null);
                        ResetSshSysInfoPanel("未连接", "会话已断开；重新连接后自动刷新。");
                        try { session.Dispose(); } catch (Exception) { }
                        Show("TerminalStopButton", false);
                        Show("TerminalHintRow", false);
                        Show("TerminalSendYesButton", false);
                        SetTerminalPasswordMode(false, false, false);
                        bool ok = code == 0;
                        Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, ok ? "Success" : "Error");
                        SetTerminalConnState(ok ? "已断开" : "连接断开", ok ? "Muted" : "Error");
                        AppendTerminalSystemLine(FormatSshExitMessage(code), ok ? "Success" : "Error");
                        if (closedAfterAutoPwd && !ok)
                        {
                            AppendTerminalSystemLine("[提示] 自动应答已保存密码后远端立即断开连接，请确认密码是否正确，或检查路由器 SSH 配置（如密码认证/命令长度）。", "Error");
                        }
                        if (!string.IsNullOrEmpty(exitedTarget))
                        {
                            string exitBrush = "Error";
                            string exitMsg;
                            if (closedAfterAutoPwd && !ok)
                                exitMsg = "自动应答已保存密码后远端立即断开连接，请确认密码是否正确或在「终端」页签查看详情。";
                            else
                                exitMsg = FormatPluginTaskExitFeedback(exitedKind, code, out exitBrush);
                            SetFeedback(exitedTarget, exitMsg, exitBrush);
                        }
                    }));
                };

                try
                {
                    session.Start(commandLine, 100, 28);
                    try
                    {
                        string h = Get<TextBox>("SshHost").Text.Trim();
                        string u = Get<TextBox>("SshUser").Text.Trim();
                        int p = 22;
                        Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out p);
                        activeSshSessionKey = MakeSshSessionKey(u, h, p);
                    }
                    catch { }
                    sshSysInfoAutoCapturedForSession = false;
                    rfiNeedRebootPromptShown = false;
                    SetSshDeviceConnectedState(activeSshDevice);
                    string liveStartMsg = successMsg;
                    if (launchedTaskKind == "probe" && matchesActiveDevice)
                        liveStartMsg = "正在后台探测环境（已保存加密密码，将自动验证）…";
                    SetFeedback(feedbackTarget, liveStartMsg, launchedTaskKind == "probe" ? "Accent" : "Success");
                    return true;
                }
                catch (Exception failure)
                {
                    if (!string.IsNullOrEmpty(tempFileToClean))
                    {
                        try { if (System.IO.File.Exists(tempFileToClean)) System.IO.File.Delete(tempFileToClean); } catch { }
                    }
                    StopTerminalSession(true);
                    AppendTerminalSystemLine("[内置终端启动失败，尝试外部终端回退] " + failure.Message, "Error");
                }
            }

            if (!string.IsNullOrEmpty(tempFileToClean))
            {
                try { if (System.IO.File.Exists(tempFileToClean)) System.IO.File.Delete(tempFileToClean); } catch { }
            }
            if (fallbackCmdArgs.Length > 7900)
            {
                SetFeedback(feedbackTarget, "当前环境不支持内置终端且命令行过长（" + fallbackCmdArgs.Length + " 字符），请使用「复制脚本」手动执行。", "Error");
                return false;
            }
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", fallbackCmdArgs) { UseShellExecute = true });
                SetFeedback(feedbackTarget, successMsg + "（已回退外部终端）", "Success");
                return true;
            }
            catch (Exception failure)
            {
                SetFeedback(feedbackTarget, "启动系统终端失败：" + failure.Message, "Error");
                return false;
            }
        }

        private void SwitchAppMode(bool ssh)
        {
            if (Window == null) return;
            SyncSshHostDefault();
            SyncWorkspaceVisibility();
        }

        private static bool IsSafeSshHost(string host)
        {
            if (String.IsNullOrEmpty(host) || host.Length > 253 ||
                host.StartsWith("-", StringComparison.Ordinal) ||
                host.StartsWith(".", StringComparison.Ordinal) ||
                host.EndsWith(".", StringComparison.Ordinal)) return false;

            if (String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

            if (host.IndexOf(':') >= 0)
            {
                System.Net.IPAddress ip6;
                return System.Net.IPAddress.TryParse(host, out ip6) &&
                       ip6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            }

            if (System.Text.RegularExpressions.Regex.IsMatch(host, @"\A\d{1,3}(?:\.\d{1,3}){3}\z"))
            {
                string[] octets = host.Split('.');
                for (int i = 0; i < 4; i++)
                {
                    int val;
                    if (!Int32.TryParse(octets[i], out val) || val < 0 || val > 255) return false;
                }
                return true;
            }

            if (host.IndexOf('.') < 0) return false;
            if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\z"))
                return false;

            string[] labels = host.Split('.');
            // Reject malformed IP-like strings (e.g. 192.168.100.16578578hkjlk)
            string last = labels[labels.Length - 1];
            return System.Text.RegularExpressions.Regex.IsMatch(last, @"\A(?:[A-Za-z]{2,63}|xn--[A-Za-z0-9-]{2,59})\z");
        }

        private static bool IsSafeSshUser(string user)
        {
            if (String.IsNullOrEmpty(user) || user.Length > 64 || user.StartsWith("-", StringComparison.Ordinal)) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(user, @"\A[A-Za-z0-9._-]+\z");
        }

        private bool TryBuildSshCommand(out string command, out string args, out string feedback)
        {
            command = null;
            args = null;
            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            string portText = Get<TextBox>("SshPort").Text.Trim();
            int port;
            if (!IsSafeSshHost(host))
            {
                feedback = "主机格式无效：请填写有效的 IPv4 地址（如 192.168.1.1）、IPv6 或域名（如 router.lan）。";
                return false;
            }
            if (!IsSafeSshUser(user))
            {
                feedback = "SSH 用户名格式无效：仅允许字母、数字、下划线、点或连字符（且不能以连字符开头）。";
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

        private void SetFeedback(string name, string message, string brushKey)
        {
            var label = Label(name);
            if (label == null) return;
            label.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            label.Text = message;
            if (name == "SshFeedback")
            {
                if (sshFeedbackClearTimer != null)
                {
                    sshFeedbackClearTimer.Stop();
                }
                label.ToolTip = string.IsNullOrEmpty(message) ? null : message;
                label.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
                if (!string.IsNullOrEmpty(message) && brushKey == "Success")
                {
                    if (sshFeedbackClearTimer == null)
                    {
                        sshFeedbackClearTimer = new System.Windows.Threading.DispatcherTimer();
                        sshFeedbackClearTimer.Interval = TimeSpan.FromSeconds(6);
                        sshFeedbackClearTimer.Tick += (s, a) =>
                        {
                            sshFeedbackClearTimer.Stop();
                            var fb = Label("SshFeedback");
                            if (fb != null)
                            {
                                fb.Text = "";
                                fb.ToolTip = null;
                                fb.Visibility = Visibility.Collapsed;
                            }
                        };
                    }
                    sshFeedbackClearTimer.Start();
                }
            }
        }

        private void LaunchSsh()
        {
            string command, args, feedback;
            if (!TryBuildSshCommand(out command, out args, out feedback))
            {
                SetFeedback("SshFeedback", feedback, "Error");
                return;
            }
            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            string port = Get<TextBox>("SshPort").Text.Trim();
            bool hasKey = activeSshDevice != null && !string.IsNullOrEmpty(activeSshDevice.PrivateKeyPath) && File.Exists(activeSshDevice.PrivateKeyPath);
            if (hasKey)
            {
                if (activeSshDevice.PrivateKeyPath.IndexOfAny(new char[] { '"', '\r', '\n' }) >= 0)
                {
                    SetFeedback("SshFeedback", "私钥文件路径包含非法字符（引号或换行），已拦截连接。", "Error");
                    return;
                }
                args = "-i \"" + activeSshDevice.PrivateKeyPath + "\" " + args;
            }
            var pluginsTab = Window.FindName("SshSubTabPlugins") as RadioButton;
            var snippetsTab = Window.FindName("SshSubTabSnippets") as RadioButton;
            bool onOtherTab = (pluginsTab != null && pluginsTab.IsChecked == true) || (snippetsTab != null && snippetsTab.IsChecked == true);
            bool canAutoAuth = activeSshDevice != null && (activeSshDevice.HasSavedPassword || hasKey);
            bool switchToTerminal = !(onOtherTab && canAutoAuth);
            string successNote = switchToTerminal ? "" : ("正在连接 " + user + "@" + host + ":" + port + "…");
            LaunchSshCommandUnified("会话输出 · " + user + "@" + host + ":" + port, args, "/k " + command, "SshFeedback", successNote, switchToTerminal);
        }

        private void CopySshCommand()
        {
            string command, args, feedback;
            if (!TryBuildSshCommand(out command, out args, out feedback))
            {
                SetFeedback("SshFeedback", feedback, "Error");
                return;
            }
            Clipboard.SetText(command);
            SetFeedback("SshFeedback", "已复制命令：" + command, "Success");
        }

        private async Task ExportImageAsync()
        {
            FirstBootSettings settings;
            string problem = null;
            if (Busy || readyImage == null || Image == null || !TryReadFirstBoot(out settings, out problem))
            {
                if (!String.IsNullOrEmpty(problem)) SetStatus(problem, "Error");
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
            SetStatus("正在导出可刷写映像文件…", "Accent");
            try
            {
                StagedImage staged;
                try
                {
                    staged = settings == null
                        ? await files.PrepareRawAsync(readyImage, Image.sha256, RawMedia.MaxSize, request.Token)
                        : await files.PrepareFirstBootAsync(readyImage, Image, settings, request.Token);
                }
                finally { request.Dispose(); request = null; UpdateActions(); }
                using (staged)
                {
                    string target = picker.FileName;
                    string digest = staged.Digest;
                    string tmpTarget = target + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                    try
                    {
                        await Task.Run(() =>
                        {
                            File.Copy(staged.Path, tmpTarget, true);
                            string copiedDigest = FirmwareFiles.HashFile(tmpTarget);
                            if (!String.IsNullOrEmpty(digest) && !String.Equals(copiedDigest, digest, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("导出文件 SHA-256 复核失败。");
                            if (File.Exists(target)) File.Replace(tmpTarget, target, null);
                            else File.Move(tmpTarget, target);
                        });
                    }
                    finally
                    {
                        if (File.Exists(tmpTarget)) { try { File.Delete(tmpTarget); } catch (IOException) { } }
                    }
                    string shaHeader = !Image.HasTrustedPublisherDigest ? "# 未提供可信发布者上游 SHA-256，以下为本地计算值\n" : "";
                    bool shaSaved = false;
                    try { File.WriteAllText(target + ".sha256", shaHeader + digest + "  " + System.IO.Path.GetFileName(target) + "\n"); shaSaved = true; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    SetStatus(shaSaved
                        ? "已导出映像文件（含 SHA-256 校验文件）：" + System.IO.Path.GetFileName(target)
                        : "已导出映像文件，但 .sha256 校验文件写入失败：" + System.IO.Path.GetFileName(target), shaSaved ? "Success" : "Muted");
                    MessageBox.Show(Window,
                        "已成功导出可直接刷写的映像文件：\n" + target + "\n\nSHA-256: " + digest +
                        (shaSaved ? "" : "\n\n[提示] .sha256 校验文件未能写入（请检查目录权限）。") +
                        "\n\n可用于写入内置 SSD/eMMC、dd、Etcher 或导入 PVE/ESXi 虚拟机。",
                        "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (OperationCanceledException) { SetStatus("已取消导出映像。", "Muted"); }
            catch (Exception failure) { SetStatus("导出失败：" + failure.Message, "Error"); }
            finally { writing = false; UpdateActions(); }
        }

        private async Task<bool> CheckTcpReachableAsync(string host, int port)
        {
            var delayCts = new CancellationTokenSource();
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var connect = client.ConnectAsync(host, port);
                    var ignoredConnect = connect.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    var delay = Task.Delay(3000, delayCts.Token);
                    var done = await Task.WhenAny(connect, delay);
                    delayCts.Cancel();
                    return done == connect && client.Connected;
                }
            }
            catch (Exception) { return false; }
            finally { delayCts.Dispose(); }
        }

        private async Task ProbeSshAsync()
        {
            string host = Get<TextBox>("SshHost").Text.Trim();
            string portText = Get<TextBox>("SshPort").Text.Trim();
            int port;
            if (!IsSafeSshHost(host) || !Int32.TryParse(portText, out port) || port < 1 || port > 65535)
            {
                SetFeedback("SshFeedback", "请填写有效的主机 IP/域名和端口（1–65535）。", "Error");
                return;
            }
            SetFeedback("SshFeedback", "正在检测 " + host + ":" + port + " 连通性…", "Muted");
            bool ok = await CheckTcpReachableAsync(host, port);
            if (ok)
            {
                SetFeedback("SshFeedback", "[OK] " + host + ":" + port + " 端口可达，可以直接连接或一键执行初始化。", "Success");
            }
            else
            {
                SetFeedback("SshFeedback", "[不可达] 无法连接 " + host + ":" + port + "。请检查：1) 网线是否插在 LAN 口；2) 电脑是否拿到同网段 IP（如 iStoreOS 为 192.168.100.x）；3) 路由器是否已完成启动且开启了 Dropbear SSH。", "Error");
            }
        }

        private static bool IsStrictUnicastIpv4(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Split('.');
            if (parts.Length != 4) return false;
            byte[] octets = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                int val;
                if (parts[i].Length == 0 || !Int32.TryParse(parts[i], out val) || val < 0 || val > 255)
                    return false;
                if (parts[i].Length > 1 && parts[i][0] == '0') return false;
                octets[i] = (byte)val;
            }
            if (octets[0] == 0 || octets[0] == 127 || octets[0] >= 224) return false;
            if (octets[0] == 169 && octets[1] == 254) return false;
            if (octets[3] == 0 || octets[3] == 255) return false;
            return true;
        }

        private string RunSshInitWithOptions(string lanIp, bool eth0Wan, bool https, bool zhCn, bool temp, bool expand, bool openBox, string openBoxPortText, bool openClash, bool dryRun, bool copyOnly)
        {
            if (lanIp.Length > 0)
            {
                if (!IsStrictUnicastIpv4(lanIp))
                    return "LAN IP 格式无效，请填写如 192.168.8.1 的标准 IPv4 地址（或留空，不能为 0.x/127.x/组播/网段/广播地址）。";
            }
            if (openBox && openClash)
                return "Open-Box 与 OpenClash 存在透明代理/端口冲突，请只勾选其中一项。";
            int openBoxPort = 3036;
            if (openBox)
            {
                int[] reserved = { 22, 80, 443, 9095, 7853, 7854, 7891 };
                if (!Int32.TryParse(openBoxPortText, out openBoxPort) || openBoxPort < 1 || openBoxPort > 65535)
                    return "Open-Box 面板端口需为 1–65535 之间的整数。";
                if (Array.IndexOf(reserved, openBoxPort) >= 0)
                    return "Open-Box 面板端口不能使用保留/冲突端口（22/80/443/9095/7853/7854/7891）。";
            }

            if (!dryRun && lanIp.Length == 0 && !eth0Wan && !https && !zhCn && !temp && !expand && !openBox && !openClash)
                return "请先勾选至少一项操作（或填写新 LAN IP）。";

            string script = BuildSshInitScript(lanIp, eth0Wan, https, zhCn, temp, expand, openBox, openBoxPort, openClash, dryRun);
            if (copyOnly)
            {
                string normalized = script.EndsWith("\n") ? script : script + "\n";
                int lineCount = normalized.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                string wrapped = "sh -s <<'RFI_INIT_EOF'\n" + normalized + "RFI_INIT_EOF\n";
                Clipboard.SetText(wrapped);
                SetFeedback("SshFeedback", "已复制初始化脚本（" + lineCount + " 行），请粘贴到终端执行", "Success");
                return null;
            }

            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            int port;
            if (!IsSafeSshHost(host) || !IsSafeSshUser(user) || !Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out port) || port < 1 || port > 65535)
                return "请先在左侧选择或添加一台有效的 SSH 设备。";

            string actionName = dryRun ? "预检" : "执行";
            if (terminalSession == null || !terminalSession.IsRunning)
            {
                string msg = "请先连接 SSH 设备后再" + actionName;
                SetFeedback("SshFeedback", msg, "Error");
                return msg;
            }
            if (terminalPasswordMode)
            {
                string msg = "请先完成 SSH 登录后再" + actionName;
                SetFeedback("SshFeedback", msg, "Error");
                return msg;
            }
            string selectedKey = MakeSshSessionKey(user, host, port);
            bool matchesRunning = !string.IsNullOrEmpty(activeSshSessionKey) && string.Equals(activeSshSessionKey, selectedKey, StringComparison.OrdinalIgnoreCase);
            if (activeSshDevice != null && !activeSshDevice.IsConnected && !matchesRunning)
            {
                string curDesc = string.IsNullOrEmpty(activeSshSessionKey) ? "其他设备" : activeSshSessionKey;
                string msg = "当前会话：" + curDesc + "，请先连接 " + selectedKey;
                SetFeedback("SshFeedback", msg, "Error");
                return msg;
            }
            if (!matchesRunning)
            {
                string curDesc = string.IsNullOrEmpty(activeSshSessionKey) ? "其他设备" : activeSshSessionKey;
                string msg = "当前会话：" + curDesc + "，请切换到 " + selectedKey;
                SetFeedback("SshFeedback", msg, "Error");
                return msg;
            }

            string gzB64;
            using (var ms = new MemoryStream())
            {
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Compress, true))
                {
                    byte[] raw = System.Text.Encoding.UTF8.GetBytes(script);
                    gz.Write(raw, 0, raw.Length);
                }
                gzB64 = Convert.ToBase64String(ms.ToArray());
            }
            if (!dryRun)
            {
                var summary = new List<string>();
                if (lanIp.Length > 0) summary.Add("修改 LAN IP 为 " + lanIp);
                if (eth0Wan) summary.Add("将 eth0 设为 WAN 口（修改 /etc/config/network）");
                if (https) summary.Add("开启 HTTPS 后台跳转");
                if (zhCn) summary.Add("安装/切换中文语言包");
                if (temp) summary.Add("安装并启用温度监控");
                if (expand) summary.Add("执行两阶段磁盘扩容");
                if (openBox) summary.Add("安装 Open-Box（端口 " + openBoxPort + "）");
                if (openClash) summary.Add("安装 OpenClash（含 dnsmasq-full 替换）");
                string body = "即将向当前已连接的路由器（" + selectedKey + "）写入并执行以下操作：\n\n• " + string.Join("\n• ", summary.ToArray()) + "\n\n确定继续吗？";
                if (!ShowThemedDialog("确认执行初始化操作", body, "确认执行", "取消", false))
                    return null;
            }
            OpenTerminalDrawer();
            AppendTerminalSystemLine(dryRun ? "[初始化预检] 正在分段向当前会话发送只读预检脚本…" : "[初始化执行] 正在分段向当前会话发送初始化脚本…", "Muted");
            SendBase64ScriptToRunningSession(terminalSession, gzB64, null);
            SetFeedback(
                "SshFeedback",
                dryRun
                    ? "已在当前 SSH 会话（" + selectedKey + "）中发起只读预检，不会改动配置。"
                    : "已在当前 SSH 会话（" + selectedKey + "）中发起自动初始化执行。",
                "Success");
            return null;
        }

        private void SendBase64ScriptToRunningSession(ConPtySession session, string gzB64, string shArgs)
        {
            if (session == null || !session.IsRunning || string.IsNullOrEmpty(gzB64)) return;
            var lines = new List<string>();
            lines.Add("cat > /tmp/.rfi-run.b64 <<'RFI_B64_EOF'");
            for (int i = 0; i < gzB64.Length; i += 72)
            {
                int len = Math.Min(72, gzB64.Length - i);
                lines.Add(gzB64.Substring(i, len));
            }
            lines.Add("RFI_B64_EOF");
            string tail = string.IsNullOrEmpty(shArgs) ? "sh" : ("sh -s " + shArgs);
            lines.Add("tr -d '\\r\\n' < /tmp/.rfi-run.b64 | (base64 -d 2>/dev/null || openssl base64 -d -A) | (gzip -dc 2>/dev/null || zcat) | " + tail + "; rm -f /tmp/.rfi-run.b64");

            Task.Run(delegate
            {
                var batch = new System.Text.StringBuilder();
                for (int i = 0; i < lines.Count; i++)
                {
                    if (!session.IsRunning) return;
                    batch.Append(lines[i]).Append('\r');
                    if ((i + 1) % 6 == 0 || i == lines.Count - 1)
                    {
                        try { session.WriteText(batch.ToString()); } catch { return; }
                        batch.Length = 0;
                        if (i < lines.Count - 1) System.Threading.Thread.Sleep(30);
                    }
                }
            });
        }


        private void InitPluginsPane()
        {
            try
            {
                pluginCatalog = PluginCatalog.Load();
            }
            catch (Exception failure)
            {
                var fb = Label("PluginFeedback");
                if (fb != null) fb.Text = "插件目录加载失败：" + failure.Message;
                pluginCatalog = new PluginCatalogRoot { categories = new List<PluginCategory>(), plugins = new List<PluginEntry>() };
            }

            var catBar = (WrapPanel)Window.FindName("PluginCategoryBar");
            if (catBar != null)
            {
                catBar.Children.Clear();
                AddPluginCategoryButton(catBar, "all", "全部");
                for (int i = 0; i < pluginCatalog.categories.Count; i++)
                {
                    var cat = pluginCatalog.categories[i];
                    AddPluginCategoryButton(catBar, cat.id, cat.name);
                }
                AddPluginCategoryButton(catBar, "__selected__", "已勾选");
            }

            var searchBox = (TextBox)Window.FindName("PluginSearchBox");
            var clearSearchBtn = (Button)Window.FindName("PluginClearSearch");
            if (searchBox != null)
            {
                searchBox.TextChanged += (sender, args) =>
                {
                    if (clearSearchBtn != null)
                        clearSearchBtn.Visibility = searchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    RefreshPluginList();
                };
                if (clearSearchBtn != null)
                {
                    clearSearchBtn.Click += (sender, args) =>
                    {
                        searchBox.Clear();
                        searchBox.Focus();
                    };
                }
            }

            var customBox = (TextBox)Window.FindName("PluginCustomBox");
            if (customBox != null) customBox.TextChanged += (sender, args) => UpdatePluginActionState();

            var list = (ListBox)Window.FindName("PluginList");
            if (list != null)
            {
                list.ItemsSource = pluginCurrentRows;
                list.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler(OnPluginCheckBoxClick));
            }

            var probeBtn = (Button)Window.FindName("PluginProbeButton");
            if (probeBtn != null) probeBtn.Click += async (sender, args) => await RunPluginSshAsync("probe", false);

            var preflightBtn = (Button)Window.FindName("PluginPreflightButton");
            if (preflightBtn != null) preflightBtn.Click += (sender, args) => RunPluginPreflight();

            var installBtn = (Button)Window.FindName("PluginInstallButton");
            if (installBtn != null) installBtn.Click += async (sender, args) => await RunPluginSshAsync("install", false);

            var copyBtn = (Button)Window.FindName("PluginCopyButton");
            if (copyBtn != null) copyBtn.Click += async (sender, args) => await RunPluginSshAsync("install", true);

            var clearBtn = (Button)Window.FindName("PluginClearButton");
            if (clearBtn != null) clearBtn.Click += (sender, args) =>
            {
                pluginSelectedIds.Clear();
                var cb = (TextBox)Window.FindName("PluginCustomBox");
                if (cb != null) cb.Text = "";
                RefreshPluginList();
            };

            var sourceFilterBtn = Window.FindName("PluginSourceFilterButton") as Button;
            if (sourceFilterBtn != null)
            {
                sourceFilterBtn.Click += (sender, args) =>
                {
                    var menu = new ContextMenu { PlacementTarget = sourceFilterBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                    menu.Resources = Window.Resources;
                    AddPluginSourceFilterMenuItem(menu, sourceFilterBtn, "all", "全部来源");
                    AddPluginSourceFilterMenuItem(menu, sourceFilterBtn, "official", "仅官方源");
                    AddPluginSourceFilterMenuItem(menu, sourceFilterBtn, "third_party", "仅第三方源");
                    AddPluginSourceFilterMenuItem(menu, sourceFilterBtn, "builtin_only", "仅内置/慎装");
                    menu.IsOpen = true;
                };
            }

            RefreshPluginList();
            SyncSshFieldsFromMain();
        }

        private void AddPluginSourceFilterMenuItem(ContextMenu menu, Button anchorBtn, string filterKey, string label)
        {
            var mi = new MenuItem
            {
                Header = (string.Equals(pluginSourceFilter, filterKey, StringComparison.OrdinalIgnoreCase) ? "✓ " : "    ") + label
            };
            mi.Click += (sender, args) =>
            {
                pluginSourceFilter = filterKey;
                string btnText = "来源：全部 ▾";
                if (filterKey == "official") btnText = "来源：官方 ▾";
                else if (filterKey == "third_party") btnText = "来源：第三方 ▾";
                else if (filterKey == "builtin_only") btnText = "来源：内置 ▾";
                anchorBtn.Content = btnText;
                anchorBtn.SetResourceReference(Control.ForegroundProperty, filterKey == "all" ? "Ink" : "Accent");
                anchorBtn.FontWeight = filterKey == "all" ? FontWeights.Normal : FontWeights.SemiBold;
                RefreshPluginList();
            };
            menu.Items.Add(mi);
        }

        private void AddPluginCategoryButton(WrapPanel bar, string catId, string title)
        {
            var btn = new RadioButton
            {
                Content = title,
                Tag = catId,
                GroupName = "PluginCategory",
                IsChecked = (catId == "all"),
                Margin = new Thickness(0, 1, 2, 1),
                Padding = new Thickness(11, 6, 11, 6),
                FontSize = 12.5
            };
            if (catId == "__selected__")
            {
                pluginSelectedTabButton = btn;
            }
            btn.Checked += (sender, args) =>
            {
                var rb = sender as RadioButton;
                if (rb != null && rb.Tag != null)
                {
                    pluginCategory = rb.Tag.ToString();
                    RefreshPluginList();
                }
            };
            bar.Children.Add(btn);
        }

        private bool ShowThemedDialog(string title, string message, string okText, string cancelText, bool isDanger)
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = title,
                Width = 480,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20, 18, 20, 16),
                Margin = new Thickness(12)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, isDanger ? "Error" : "Stroke");

            var root = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = title,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 10)
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "Error" : "Ink");
            root.Children.Add(titleBlock);

            var scroll = new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, 0, 16)
            };
            var msgBlock = new TextBlock
            {
                Text = message,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20
            };
            msgBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            scroll.Content = msgBlock;
            root.Children.Add(scroll);

            var btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            if (!string.IsNullOrEmpty(cancelText))
            {
                var cancelBtn = new Button
                {
                    Content = cancelText,
                    MinWidth = 88,
                    MinHeight = 34,
                    Margin = new Thickness(0, 0, 10, 0),
                    Padding = new Thickness(14, 4, 14, 4)
                };
                cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
                btnRow.Children.Add(cancelBtn);
            }

            var okBtn = new Button
            {
                Content = string.IsNullOrEmpty(okText) ? "确定" : okText,
                MinWidth = 96,
                MinHeight = 34,
                Padding = new Thickness(16, 4, 16, 4)
            };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            okBtn.Click += (s, a) => { dlg.DialogResult = true; dlg.Close(); };
            btnRow.Children.Add(okBtn);

            root.Children.Add(btnRow);
            card.Child = root;
            dlg.Content = card;

            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };

            return dlg.ShowDialog() == true;
        }

        private void ShowProbeResultDialog(string deviceTarget, string reportText)
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = "环境探测结果",
                Width = 600,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 620,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(22, 18, 22, 18),
                Margin = new Thickness(12)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "Stroke");

            var root = new StackPanel();

            var headerRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = "路由器环境探测结果",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            titleStack.Children.Add(titleBlock);

            var subBlock = new TextBlock
            {
                Text = string.IsNullOrEmpty(deviceTarget)
                    ? "仅查看，未改动任何配置"
                    : deviceTarget + " · 仅查看，未改动任何配置",
                FontSize = 12,
                Margin = new Thickness(0, 3, 0, 0)
            };
            subBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            titleStack.Children.Add(subBlock);
            Grid.SetColumn(titleStack, 0);
            headerRow.Children.Add(titleStack);

            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1)
            };
            badge.SetResourceReference(Border.BackgroundProperty, "Inset");
            badge.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            var badgeText = new TextBlock
            {
                Text = "只读",
                FontSize = 11
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Success");
            badge.Child = badgeText;
            Grid.SetColumn(badge, 1);
            headerRow.Children.Add(badge);
            root.Children.Add(headerRow);

            var contentBox = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 16)
            };
            contentBox.SetResourceReference(Border.BackgroundProperty, "Inset");
            contentBox.SetResourceReference(Border.BorderBrushProperty, "Stroke");

            var scroll = new ScrollViewer
            {
                MaxHeight = 380,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 92 });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            string[] lines = (reportText ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int rowIdx = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string rawLine = lines[i];
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                int colonIdx = rawLine.IndexOf(':');
                int cnColonIdx = rawLine.IndexOf('：');
                int sepIdx = colonIdx;
                if (sepIdx < 0 || (cnColonIdx >= 0 && cnColonIdx < sepIdx)) sepIdx = cnColonIdx;

                if (sepIdx > 0 && sepIdx < 32)
                {
                    string keyText = rawLine.Substring(0, sepIdx).Trim();
                    string valText = rawLine.Substring(sepIdx + 1).Trim();

                    var keyBlock = new TextBlock
                    {
                        Text = keyText,
                        FontSize = 12.5,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 4, 0, 4),
                        LineHeight = 19
                    };
                    keyBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    Grid.SetRow(keyBlock, rowIdx);
                    Grid.SetColumn(keyBlock, 0);
                    table.Children.Add(keyBlock);

                    var sepBlock = new TextBlock
                    {
                        Text = "：",
                        FontSize = 12.5,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(6, 4, 8, 4),
                        LineHeight = 19
                    };
                    sepBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    Grid.SetRow(sepBlock, rowIdx);
                    Grid.SetColumn(sepBlock, 1);
                    table.Children.Add(sepBlock);

                    var valBlock = BuildProbeValueTextBlock(valText);
                    valBlock.Margin = new Thickness(0, 4, 0, 4);
                    Grid.SetRow(valBlock, rowIdx);
                    Grid.SetColumn(valBlock, 2);
                    table.Children.Add(valBlock);
                }
                else
                {
                    var fullBlock = BuildProbeValueTextBlock(rawLine.Trim());
                    fullBlock.Margin = new Thickness(0, 4, 0, 4);
                    Grid.SetRow(fullBlock, rowIdx);
                    Grid.SetColumn(fullBlock, 0);
                    Grid.SetColumnSpan(fullBlock, 3);
                    table.Children.Add(fullBlock);
                }
                rowIdx++;
            }

            scroll.Content = table;
            contentBox.Child = scroll;
            root.Children.Add(contentBox);

            var btnRow = new Grid();
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var copyBtn = new Button
            {
                Content = "复制结果",
                MinWidth = 88,
                MinHeight = 34,
                Padding = new Thickness(14, 4, 14, 4)
            };
            copyBtn.Click += (s, a) =>
            {
                try
                {
                    string copyPayload = string.IsNullOrEmpty(deviceTarget)
                        ? (reportText ?? "")
                        : ("[" + deviceTarget + "]\r\n" + (reportText ?? ""));
                    Clipboard.SetText(copyPayload);
                    copyBtn.Content = "已复制";
                }
                catch { }
            };
            Grid.SetColumn(copyBtn, 0);
            btnRow.Children.Add(copyBtn);

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
            var openTermBtn = new Button
            {
                Content = "查看终端",
                MinWidth = 88,
                MinHeight = 34,
                Margin = new Thickness(0, 0, 10, 0),
                Padding = new Thickness(14, 4, 14, 4)
            };
            openTermBtn.Click += (s, a) =>
            {
                dlg.Close();
                OpenTerminalDrawer();
            };
            rightBtns.Children.Add(openTermBtn);

            var closeBtn = new Button
            {
                Content = "关闭",
                MinWidth = 88,
                MinHeight = 34,
                Padding = new Thickness(16, 4, 16, 4),
                IsDefault = true,
                IsCancel = true
            };
            closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            closeBtn.Click += (s, a) => { dlg.Close(); };
            rightBtns.Children.Add(closeBtn);
            Grid.SetColumn(rightBtns, 2);
            btnRow.Children.Add(rightBtns);

            root.Children.Add(btnRow);
            card.Child = root;
            dlg.Content = card;

            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };

            dlg.ShowDialog();
        }

        private static TextBlock BuildProbeValueTextBlock(string text)
        {
            var tb = new TextBlock
            {
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                VerticalAlignment = VerticalAlignment.Top
            };
            if (string.IsNullOrEmpty(text))
            {
                return tb;
            }

            string[] tags = new[] {
                "[OK]", "[正常]", "[已安装]", "[空闲]", "[无需扩容]", "[充足]",
                "[ERROR]", "[WARN]", "[冲突]", "[失败]", "[不可达]", "[偏小]", "[不足]", "[异常]", "[过旧]",
                "[CHECK]", "[TIP]", "[提示]", "[阶段一]", "[阶段二]",
                "[SKIP]", "[未监听]", "[未安装]", "[INFO]"
            };
            string[] colors = new[] {
                "Success", "Success", "Success", "Success", "Success", "Success",
                "Error", "Error", "Error", "Error", "Error", "Error", "Error", "Error", "Error",
                "Accent", "Accent", "Accent", "Accent", "Accent",
                "Muted", "Muted", "Muted", "Muted"
            };

            string rest = text;
            string leadBrush = null;
            string[] leadWords = new[] { "已安装", "已开启", "已关闭", "未安装" };
            string[] leadBrushes = new[] { "Success", "Accent", "Muted", "Muted" };
            for (int i = 0; i < leadWords.Length; i++)
            {
                string w = leadWords[i];
                if (rest.StartsWith(w, StringComparison.Ordinal))
                {
                    var leadRun = new System.Windows.Documents.Run(w) { FontWeight = FontWeights.SemiBold };
                    leadRun.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, leadBrushes[i]);
                    tb.Inlines.Add(leadRun);
                    rest = rest.Substring(w.Length);
                    leadBrush = leadBrushes[i];
                    break;
                }
            }
            if (leadBrush == null && rest.StartsWith("apk", StringComparison.OrdinalIgnoreCase))
            {
                var apkRun = new System.Windows.Documents.Run(rest.Substring(0, 3)) { FontWeight = FontWeights.SemiBold };
                apkRun.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
                tb.Inlines.Add(apkRun);
                rest = rest.Substring(3);
            }
            else if (leadBrush == null && rest.StartsWith("opkg", StringComparison.OrdinalIgnoreCase))
            {
                var opkgRun = new System.Windows.Documents.Run(rest.Substring(0, 4)) { FontWeight = FontWeights.SemiBold };
                opkgRun.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
                tb.Inlines.Add(opkgRun);
                rest = rest.Substring(4);
            }

            int pos = 0;
            while (pos < rest.Length)
            {
                int bestIdx = -1;
                int bestTag = -1;
                for (int t = 0; t < tags.Length; t++)
                {
                    int idx = rest.IndexOf(tags[t], pos, StringComparison.Ordinal);
                    if (idx >= 0 && (bestIdx < 0 || idx < bestIdx))
                    {
                        bestIdx = idx;
                        bestTag = t;
                    }
                }
                int noteIdx = rest.IndexOf('（', pos);
                if (bestIdx >= 0 && (noteIdx < 0 || bestIdx < noteIdx))
                {
                    if (bestIdx > pos)
                    {
                        var before = new System.Windows.Documents.Run(rest.Substring(pos, bestIdx - pos));
                        before.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink");
                        tb.Inlines.Add(before);
                    }
                    string tag = tags[bestTag];
                    var colored = new System.Windows.Documents.Run(tag);
                    colored.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, colors[bestTag]);
                    if (colors[bestTag] == "Error" || colors[bestTag] == "Success")
                        colored.FontWeight = FontWeights.SemiBold;
                    tb.Inlines.Add(colored);
                    pos = bestIdx + tag.Length;
                }
                else if (noteIdx >= 0)
                {
                    if (noteIdx > pos)
                    {
                        var before = new System.Windows.Documents.Run(rest.Substring(pos, noteIdx - pos));
                        before.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink");
                        tb.Inlines.Add(before);
                    }
                    int noteEnd = rest.IndexOf('）', noteIdx);
                    if (noteEnd >= 0)
                    {
                        var note = new System.Windows.Documents.Run(rest.Substring(noteIdx, noteEnd - noteIdx + 1));
                        note.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
                        tb.Inlines.Add(note);
                        pos = noteEnd + 1;
                    }
                    else
                    {
                        var note = new System.Windows.Documents.Run(rest.Substring(noteIdx));
                        note.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
                        tb.Inlines.Add(note);
                        break;
                    }
                }
                else
                {
                    var tail = new System.Windows.Documents.Run(rest.Substring(pos));
                    tail.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink");
                    tb.Inlines.Add(tail);
                    break;
                }
            }
            return tb;
        }

        private void UpdatePluginRowStatesInPlace()
        {
            for (int i = 0; i < pluginCurrentRows.Count; i++)
            {
                var row = pluginCurrentRows[i];
                bool selected = pluginSelectedIds.Contains(row.Entry.id);
                row.IsSelected = selected;
                string conflictBadge = "";
                if (!selected)
                {
                    var conflicts = PluginCatalog.GetSymmetricConflicts(pluginCatalog, row.Entry.id);
                    for (int c = 0; c < conflicts.Count; c++)
                    {
                        if (pluginSelectedIds.Contains(conflicts[c]))
                        {
                            conflictBadge = "与 " + PluginCatalog.FormatShortName(pluginCatalog, conflicts[c]) + " 互斥";
                            break;
                        }
                    }
                }
                row.ConflictBadgeText = conflictBadge;
            }
        }

        private static void SyncCheckBoxBinding(CheckBox cb)
        {
            var binding = cb.GetBindingExpression(ToggleButton.IsCheckedProperty);
            if (binding != null) binding.UpdateTarget();
        }

        private void OnPluginCheckBoxClick(object sender, RoutedEventArgs e)
        {
            var cb = e.OriginalSource as CheckBox;
            if (cb == null || cb.Tag == null) return;
            e.Handled = true;
            string id = cb.Tag.ToString();

            if (pluginSelectedIds.Contains(id))
            {
                pluginSelectedIds.Remove(id);
                if (pluginCategory == "__selected__")
                {
                    for (int i = pluginCurrentRows.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(pluginCurrentRows[i].Entry.id, id, StringComparison.OrdinalIgnoreCase))
                        {
                            pluginCurrentRows.RemoveAt(i);
                            break;
                        }
                    }
                }
                UpdatePluginRowStatesInPlace();
                UpdatePluginActionState();
                SyncCheckBoxBinding(cb);
                return;
            }

            var entry = PluginCatalog.FindById(pluginCatalog, id);
            if (entry != null)
            {
                bool isHigh = string.Equals(entry.riskLevel, "high", StringComparison.OrdinalIgnoreCase);
                bool isBuiltin = string.Equals(entry.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase);
                if (isHigh || isBuiltin)
                {
                    string warnTitle = isHigh ? "高危插件确认" : "内置/慎装插件确认";
                    string warnMsg = "你正在勾选「" + PluginCatalog.FormatDisplay(pluginCatalog, id) + "」。\n\n"
                        + (isHigh ? "风险等级：高危\n" : "来源类型：内置/慎装\n")
                        + (string.IsNullOrEmpty(entry.notes) ? "请确认当前固件环境兼容后再安装。" : "说明：" + entry.notes)
                        + "\n\n是否仍然勾选？";
                    if (!ShowThemedDialog(warnTitle, warnMsg, "仍然勾选", "取消", isHigh))
                    {
                        SyncCheckBoxBinding(cb);
                        return;
                    }
                }
            }

            var allConflicts = PluginCatalog.GetSymmetricConflicts(pluginCatalog, id);
            var activeConflicts = new List<string>();
            for (int i = 0; i < allConflicts.Count; i++)
            {
                if (pluginSelectedIds.Contains(allConflicts[i]))
                    activeConflicts.Add(allConflicts[i]);
            }

            if (activeConflicts.Count > 0)
            {
                var names = new List<string>();
                for (int i = 0; i < activeConflicts.Count; i++)
                    names.Add("「" + PluginCatalog.FormatDisplay(pluginCatalog, activeConflicts[i]) + "」");
                string targetLabel = "「" + PluginCatalog.FormatDisplay(pluginCatalog, id) + "」";
                string msg = targetLabel + " 与已勾选的 " + string.Join("、", names.ToArray())
                    + " 互斥（不能同时安装）。\n\n是否取消原勾选并改选 " + targetLabel + "？";
                if (!ShowThemedDialog("互斥插件切换确认", msg, "切换选择", "保留原选", false))
                {
                    SyncCheckBoxBinding(cb);
                    return;
                }
                for (int i = 0; i < activeConflicts.Count; i++)
                    pluginSelectedIds.Remove(activeConflicts[i]);
            }

            pluginSelectedIds.Add(id);
            UpdatePluginRowStatesInPlace();
            UpdatePluginActionState();
            SyncCheckBoxBinding(cb);
        }

        private bool MatchesPluginSourceFilter(PluginEntry item)
        {
            if (item == null || string.IsNullOrEmpty(pluginSourceFilter) || pluginSourceFilter == "all")
                return true;
            if (pluginSourceFilter == "third_party")
                return string.Equals(item.sourceType, "third_party", StringComparison.OrdinalIgnoreCase);
            if (pluginSourceFilter == "builtin_only")
                return string.Equals(item.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase);
            if (pluginSourceFilter == "official")
                return !string.Equals(item.sourceType, "third_party", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(item.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        private void RefreshPluginList()
        {
            if (pluginCatalog == null) return;
            var searchBox = (TextBox)Window.FindName("PluginSearchBox");
            string q = searchBox != null ? searchBox.Text : "";
            Show("PluginSearchHint", string.IsNullOrEmpty(q));

            pluginCurrentRows.Clear();
            for (int i = 0; i < pluginCatalog.plugins.Count; i++)
            {
                var item = pluginCatalog.plugins[i];
                if (pluginCategory == "__selected__")
                {
                    if (!pluginSelectedIds.Contains(item.id)) continue;
                }
                else if (pluginCategory != "all" && !string.Equals(item.category, pluginCategory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!MatchesPluginSourceFilter(item)) continue;
                if (!item.MatchesQuery(q)) continue;
                pluginCurrentRows.Add(new PluginRow { Entry = item, IsSelected = pluginSelectedIds.Contains(item.id) });
            }

            var emptyText = Window.FindName("PluginEmptyText") as TextBlock;
            if (emptyText != null)
            {
                if (pluginCurrentRows.Count == 0)
                {
                    string filterNote = pluginSourceFilter == "official" ? "「仅官方源」"
                        : (pluginSourceFilter == "third_party" ? "「仅第三方源」"
                        : (pluginSourceFilter == "builtin_only" ? "「仅内置/慎装」" : ""));
                    if (pluginCategory == "__selected__" && pluginSelectedIds.Count == 0)
                        emptyText.Text = "当前还没有勾选任何插件。";
                    else if (pluginCategory == "__selected__" && pluginSelectedIds.Count > 0)
                        emptyText.Text = "已勾选 " + pluginSelectedIds.Count + " 个插件，但当前筛选条件" + filterNote + "下没有匹配项。\n安装按钮仍会包含全部已勾选插件。";
                    else if (filterNote.Length > 0 || !string.IsNullOrEmpty(q))
                        emptyText.Text = "当前分类与筛选条件" + filterNote + "下没有匹配的插件。\n请切换来源筛选或清空搜索关键词。";
                    else
                        emptyText.Text = "当前分类下暂无插件。";
                    emptyText.Visibility = Visibility.Visible;
                }
                else
                {
                    emptyText.Visibility = Visibility.Collapsed;
                }
            }

            UpdatePluginRowStatesInPlace();
            UpdatePluginActionState();
        }

        private void CollectPluginSelection(out List<PluginEntry> entries, out List<string> customPkgs)
        {
            entries = new List<PluginEntry>();
            customPkgs = new List<string>();
            if (pluginCatalog != null)
            {
                for (int i = 0; i < pluginCatalog.plugins.Count; i++)
                {
                    var item = pluginCatalog.plugins[i];
                    if (pluginSelectedIds.Contains(item.id)) entries.Add(item);
                }
            }
            var customBox = (TextBox)Window.FindName("PluginCustomBox");
            if (customBox != null && !string.IsNullOrEmpty(customBox.Text))
            {
                string[] tokens = customBox.Text.Split(new char[] { ' ', '\t', '\r', '\n', ',', ';', '　', '，', '；' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < tokens.Length; i++) customPkgs.Add(tokens[i].Trim());
            }
        }

        private void UpdatePluginActionState()
        {
            List<PluginEntry> entries;
            List<string> customPkgs;
            CollectPluginSelection(out entries, out customPkgs);
            int total = entries.Count + customPkgs.Count;
            var btn = (Button)Window.FindName("PluginInstallButton");
            if (btn != null) btn.Content = "终端一键安装 (" + total + ")";

            var clearBtn = Window.FindName("PluginClearButton") as Button;
            if (clearBtn != null) clearBtn.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (pluginSelectedTabButton != null)
            {
                int checkedCount = pluginSelectedIds.Count;
                pluginSelectedTabButton.Content = checkedCount > 0 ? ("已勾选 (" + checkedCount + ")") : "已勾选";
                pluginSelectedTabButton.FontWeight = checkedCount > 0 ? FontWeights.SemiBold : FontWeights.Normal;
                if (checkedCount > 0)
                    pluginSelectedTabButton.SetResourceReference(Control.ForegroundProperty, "Accent");
                else
                    pluginSelectedTabButton.SetResourceReference(Control.ForegroundProperty, "Ink");
            }

            if (Label("PluginFeedback") == null) return;
            if (total == 0)
            {
                SetFeedback("PluginFeedback", "勾选上方插件或输入自定义包名后，点击「终端一键安装」。", "Muted");
                return;
            }
            var check = GetOrRunPluginPreflight(entries, customPkgs);
            string summary = check.BuildCompactSummary();
            if (pluginSourceFilter != "all" && pluginSelectedIds.Count > 0)
            {
                int hiddenCount = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    if (!MatchesPluginSourceFilter(entries[i])) hiddenCount++;
                }
                if (hiddenCount > 0)
                    summary += "（其中 " + hiddenCount + " 个被当前来源筛选隐藏，安装时仍会包含）";
            }
            SetFeedback("PluginFeedback", summary,
                check.Errors.Count > 0 ? "Error" : (check.WarningCount > 0 ? "Accent" : "Success"));
        }

        private string BuildPluginSelectionKey(IList<PluginEntry> entries, IList<string> customPkgs)
        {
            var keys = new List<string>();
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                    if (entries[i] != null) keys.Add("E:" + entries[i].id);
            }
            if (customPkgs != null)
            {
                for (int i = 0; i < customPkgs.Count; i++)
                    keys.Add("C:" + (customPkgs[i] ?? "").Trim());
            }
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", keys.ToArray());
        }

        private PluginBatchCheckResult GetOrRunPluginPreflight(IList<PluginEntry> entries, IList<string> customPkgs)
        {
            string key = BuildPluginSelectionKey(entries, customPkgs);
            if (pluginLastPreflightResult != null && string.Equals(pluginLastPreflightKey, key, StringComparison.Ordinal))
            {
                return pluginLastPreflightResult;
            }
            pluginLastPreflightKey = key;
            pluginLastPreflightResult = PluginCatalog.CheckSelection(pluginCatalog, entries, customPkgs);
            return pluginLastPreflightResult;
        }

        private Border CreateStatCard(string label, string value, string valueBrushKey)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 8, 0)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Inset");
            card.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            var sp = new StackPanel();
            var val = new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeights.SemiBold };
            val.SetResourceReference(TextBlock.ForegroundProperty, valueBrushKey);
            var lbl = new TextBlock { Text = label, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(val);
            sp.Children.Add(lbl);
            card.Child = sp;
            return card;
        }

        private Border CreateNoticeSection(string header, string accentBrushKey, string bgBrushKey, IList<PluginNoticeItem> items, bool prominent)
        {
            var box = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 10),
                Margin = new Thickness(0, 12, 0, 0)
            };
            box.SetResourceReference(Border.BackgroundProperty, bgBrushKey);
            box.SetResourceReference(Border.BorderBrushProperty, accentBrushKey);

            var sp = new StackPanel();
            var hdr = new TextBlock
            {
                Text = header,
                FontSize = prominent ? 15 : 13.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            hdr.SetResourceReference(TextBlock.ForegroundProperty, accentBrushKey);
            sp.Children.Add(hdr);

            for (int i = 0; i < items.Count; i++)
            {
                var row = new StackPanel { Margin = new Thickness(0, 0, 0, i == items.Count - 1 ? 0 : 8) };
                var title = new TextBlock
                {
                    Text = items[i].Title,
                    FontSize = prominent ? 14 : 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                title.SetResourceReference(TextBlock.ForegroundProperty, prominent ? accentBrushKey : "Ink");
                row.Children.Add(title);

                if (!string.IsNullOrEmpty(items[i].Detail))
                {
                    var detail = new TextBlock
                    {
                        Text = items[i].Detail,
                        FontSize = prominent ? 13 : 12.2,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = prominent ? 20 : 18,
                        Margin = new Thickness(0, 2, 0, 0)
                    };
                    detail.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                    row.Children.Add(detail);
                }
                sp.Children.Add(row);
            }
            box.Child = sp;
            return box;
        }

        private StackPanel CreatePillSection(string header, IList<string> names)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            var hdr = new TextBlock
            {
                Text = header,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            hdr.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(hdr);

            var wrap = new WrapPanel();
            for (int i = 0; i < names.Count; i++)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 6)
                };
                pill.SetResourceReference(Border.BackgroundProperty, "Inset");
                pill.SetResourceReference(Border.BorderBrushProperty, "Stroke");
                var t = new TextBlock { Text = names[i], FontSize = 12 };
                t.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                pill.Child = t;
                wrap.Children.Add(pill);
            }
            sp.Children.Add(wrap);
            return sp;
        }

        private void ShowPreflightReportDialog(string dialogTitle, PluginBatchCheckResult check, int totalCount)
        {
            bool hasDanger = check.Errors.Count > 0 || check.HighRiskItems.Count > 0;
            var dlg = new Window
            {
                Owner = Window,
                Title = dialogTitle,
                Width = 560,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 620,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(22, 18, 22, 16),
                Margin = new Thickness(12)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, hasDanger ? "Error" : "Stroke");

            var root = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = dialogTitle,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12)
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, check.Errors.Count > 0 ? "Error" : "Ink");
            root.Children.Add(titleBlock);

            int uniqueTotal = check.TotalUniqueCount;
            var stats = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, -8, 2) };
            stats.Children.Add(CreateStatCard(check.DuplicateCustomCount > 0 ? "去重总数" : "已选总数", uniqueTotal.ToString(), "Ink"));
            stats.Children.Add(CreateStatCard("官方源", check.OfficialCount.ToString(), "Success"));
            stats.Children.Add(CreateStatCard(check.HighRiskCount > 0 ? "第三方源（含高危 " + check.HighRiskCount + "）" : "第三方源", check.ThirdPartyCount.ToString(), check.HighRiskCount > 0 ? "Error" : "Accent"));
            stats.Children.Add(CreateStatCard("预计空间", check.EstimatedMinOverlayMb + " MB", check.HighRiskCount > 0 ? "Error" : "Ink"));
            root.Children.Add(stats);

            var scroll = new ScrollViewer
            {
                MaxHeight = 380,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 4, 0, 16)
            };
            var body = new StackPanel();

            if (check.Errors.Count > 0)
            {
                var errItems = new List<PluginNoticeItem>();
                for (int i = 0; i < check.Errors.Count; i++)
                    errItems.Add(new PluginNoticeItem { Title = check.Errors[i], Detail = "" });
                body.Children.Add(CreateNoticeSection("阻断错误（必须处理后才能安装）", "Error", "Pressed", errItems, true));
            }

            if (check.HighRiskItems.Count > 0)
                body.Children.Add(CreateNoticeSection("高危操作警告（请务必提前备份）", "Error", "Pressed", check.HighRiskItems, true));

            if (check.BuiltinItems.Count > 0)
                body.Children.Add(CreateNoticeSection("内置/慎装提示", "Accent", "Selected", check.BuiltinItems, false));

            if (check.OfficialNames.Count > 0)
                body.Children.Add(CreatePillSection("官方源插件（共 " + check.OfficialNames.Count + " 个，可直接在线安装）", check.OfficialNames));

            if (check.ThirdPartyNames.Count > 0)
                body.Children.Add(CreatePillSection("第三方源插件（共 " + check.ThirdPartyNames.Count + " 个，官方原版源可能缺失）", check.ThirdPartyNames));

            if (check.DuplicateCustomCount > 0)
            {
                var dupNote = new TextBlock
                {
                    Text = "已自动忽略 " + check.DuplicateCustomCount + " 个与勾选项重复的自定义包名。",
                    FontSize = 12,
                    Margin = new Thickness(0, 10, 0, 0)
                };
                dupNote.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                body.Children.Add(dupNote);
            }

            if (check.CustomNames.Count > 0)
                body.Children.Add(CreatePillSection("自定义包名（未做目录元数据校验，共 " + check.CustomNames.Count + " 个）", check.CustomNames));

            if (check.Errors.Count == 0 && check.HighRiskItems.Count == 0 && check.BuiltinItems.Count == 0 && check.ThirdPartyNames.Count == 0 && check.CustomNames.Count == 0)
            {
                var ok = new TextBlock
                {
                    Text = "未发现互斥冲突、高危操作或第三方源提示，可直接执行安装。",
                    FontSize = 13.5,
                    Margin = new Thickness(0, 12, 0, 4)
                };
                ok.SetResourceReference(TextBlock.ForegroundProperty, "Success");
                body.Children.Add(ok);
            }

            scroll.Content = body;
            root.Children.Add(scroll);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var okBtn = new Button { Content = "知道了", MinWidth = 96, MinHeight = 34, Padding = new Thickness(16, 4, 16, 4) };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            okBtn.Click += (s, a) => { dlg.DialogResult = true; dlg.Close(); };
            btnRow.Children.Add(okBtn);
            root.Children.Add(btnRow);

            card.Child = root;
            dlg.Content = card;
            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };
            dlg.ShowDialog();
        }

        private void RunPluginPreflight()
        {
            List<PluginEntry> entries;
            List<string> customPkgs;
            CollectPluginSelection(out entries, out customPkgs);
            int total = entries.Count + customPkgs.Count;
            if (total == 0)
            {
                ShowThemedDialog("预检提示", "请先勾选至少一个插件或在下方填写自定义包名。", "知道了", null, false);
                return;
            }
            var check = GetOrRunPluginPreflight(entries, customPkgs);
            string title = check.Errors.Count > 0 ? "预检未通过 — 存在阻断冲突" : "预检报告（" + check.TotalUniqueCount + " 个包）";
            ShowPreflightReportDialog(title, check, total);
        }

        private OpenAppFilterLocalPlan ShowOafOfflineDialog(out bool cancelled)
        {
            cancelled = true;
            var dlg = new Window
            {
                Title = "OpenAppFilter 官方离线包匹配与校验",
                Width = 520,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                FontFamily = Window.FontFamily
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(22, 18, 22, 18)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "Stroke");

            var root = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = "OpenAppFilter（OAF）安装方式选择",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            root.Children.Add(titleBlock);

            var descBlock = new TextBlock
            {
                Text = "OpenWrt 官方版须严格匹配架构与内核版本（请先执行「终端探测环境」读取目标架构与 uname -r）。若为 ImmortalWrt（luci-app-appfilter）或已内置 FanchmWrt，请点「跳过离线包直接执行」。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            descBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            root.Children.Add(descBlock);

            var folderBox = new TextBox { Height = 30, Margin = new Thickness(0, 2, 0, 8), Padding = new Thickness(6, 4, 6, 4) };
            var targetBox = new TextBox { Height = 30, Text = "x86/64", Margin = new Thickness(0, 2, 0, 8), Padding = new Thickness(6, 4, 6, 4) };
            var kernelBox = new TextBox { Height = 30, Margin = new Thickness(0, 2, 0, 8), Padding = new Thickness(6, 4, 6, 4) };
            var pkgCombo = new ComboBox { Height = 30, Margin = new Thickness(0, 2, 0, 12) };
            pkgCombo.Items.Add("apk");
            pkgCombo.Items.Add("opkg");
            pkgCombo.SelectedIndex = 0;

            Action<string, FrameworkElement> addRow = delegate(string labelText, FrameworkElement ctrl)
            {
                var lbl = new TextBlock { Text = labelText, FontSize = 12, Margin = new Thickness(0, 0, 0, 2) };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                root.Children.Add(lbl);
                root.Children.Add(ctrl);
            };
            addRow("本地离线包目录（含架构 .tar.gz 及 luci-app-oaf / 中文包）：", folderBox);
            addRow("路由器目标架构（DISTRIB_TARGET，如 x86/64、mediatek/filogic）：", targetBox);
            addRow("路由器内核版本（uname -r，如 6.12.112）：", kernelBox);
            addRow("路由器包管理器（OpenWrt 25.12+ 选 apk，24.10 选 opkg）：", pkgCombo);

            var errBlock = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
            errBlock.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            root.Children.Add(errBlock);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "取消", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            var onlineBtn = new Button { Content = "跳过离线包直接执行", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
            var okBtn = new Button { Content = "校验并推送安装", Padding = new Thickness(14, 6, 14, 6) };
            cancelBtn.SetResourceReference(Button.BackgroundProperty, "Inset");
            cancelBtn.SetResourceReference(Button.ForegroundProperty, "Muted");
            cancelBtn.SetResourceReference(Button.BorderBrushProperty, "Stroke");
            onlineBtn.SetResourceReference(Button.BackgroundProperty, "Inset");
            onlineBtn.SetResourceReference(Button.ForegroundProperty, "Ink");
            onlineBtn.SetResourceReference(Button.BorderBrushProperty, "Stroke");
            okBtn.SetResourceReference(Button.BackgroundProperty, "Accent");
            okBtn.SetResourceReference(Button.ForegroundProperty, "OnAccent");

            OpenAppFilterLocalPlan resultPlan = null;
            cancelBtn.Click += (s, a) => { resultPlan = null; dlg.DialogResult = false; dlg.Close(); };
            onlineBtn.Click += (s, a) => { resultPlan = null; dlg.DialogResult = true; dlg.Close(); };
            okBtn.Click += (s, a) =>
            {
                string mgr = pkgCombo.SelectedItem != null ? pkgCombo.SelectedItem.ToString() : "apk";
                var plan = OpenAppFilterHelper.BuildLocalPlan(folderBox.Text.Trim(), targetBox.Text.Trim(), kernelBox.Text.Trim(), mgr);
                if (!plan.IsValid)
                {
                    errBlock.Text = plan.ErrorMessage;
                    errBlock.Visibility = Visibility.Visible;
                    return;
                }
                resultPlan = plan;
                dlg.DialogResult = true;
                dlg.Close();
            };

            btnRow.Children.Add(cancelBtn);
            btnRow.Children.Add(onlineBtn);
            btnRow.Children.Add(okBtn);
            root.Children.Add(btnRow);

            card.Child = root;
            dlg.Content = card;
            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };
            bool? closed = dlg.ShowDialog();
            if (closed != true)
            {
                cancelled = true;
                return null;
            }
            cancelled = false;
            return resultPlan;
        }

        private bool ShowPluginInstallConfirmDialog(string deviceTitle, string connStatus, string connStatusBrushKey, List<string> displayLabels, List<string> summaryLines, bool isDanger, string confirmButtonText)
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = "确认执行在线插件安装",
                Width = 560,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 600,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(2),
                Padding = new Thickness(22, 18, 22, 18),
                Margin = new Thickness(12)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, isDanger ? "Error" : "Accent");

            var root = new StackPanel();
            var titleBlock = new TextBlock
            {
                Text = "确认执行在线插件安装",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, isDanger ? "Error" : "Ink");
            root.Children.Add(titleBlock);

            var targetBlock = new TextBlock
            {
                Text = "目标设备：" + deviceTitle,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 3)
            };
            targetBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            root.Children.Add(targetBlock);

            var statusBlock = new TextBlock
            {
                Text = "连接状态：" + connStatus,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            statusBlock.SetResourceReference(TextBlock.ForegroundProperty, string.IsNullOrEmpty(connStatusBrushKey) ? "Muted" : connStatusBrushKey);
            root.Children.Add(statusBlock);

            var listTitle = new TextBlock
            {
                Text = "待安装插件（共 " + displayLabels.Count + " 个）：",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            listTitle.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            root.Children.Add(listTitle);

            var listBox = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 14)
            };
            listBox.SetResourceReference(Border.BackgroundProperty, "Inset");

            var scroll = new ScrollViewer
            {
                MaxHeight = 290,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var listPanel = new StackPanel();
            for (int i = 0; i < displayLabels.Count; i++)
            {
                var itemText = new TextBlock
                {
                    Text = "• " + displayLabels[i],
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 6, 2)
                };
                itemText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                listPanel.Children.Add(itemText);
            }
            scroll.Content = listPanel;
            listBox.Child = scroll;
            root.Children.Add(listBox);

            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var summaryPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            for (int i = 0; i < summaryLines.Count; i++)
            {
                string line = summaryLines[i];
                var sText = new TextBlock
                {
                    Text = line,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18,
                    Margin = new Thickness(0, 1, 0, 1)
                };
                if (line.StartsWith("高危警告", StringComparison.Ordinal))
                    sText.SetResourceReference(TextBlock.ForegroundProperty, "Error");
                else
                    sText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                summaryPanel.Children.Add(sText);
            }
            Grid.SetColumn(summaryPanel, 0);
            footer.Children.Add(summaryPanel);

            var btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            var cancelBtn = new Button
            {
                Content = "取消",
                MinWidth = 84,
                MinHeight = 34,
                Padding = new Thickness(14, 4, 14, 4),
                Margin = new Thickness(0, 0, 10, 0),
                IsCancel = true
            };
            cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
            btnRow.Children.Add(cancelBtn);

            var okBtn = new Button
            {
                Content = string.IsNullOrEmpty(confirmButtonText) ? "确认安装" : confirmButtonText,
                MinWidth = 104,
                MinHeight = 34,
                Padding = new Thickness(18, 4, 18, 4),
                IsDefault = true
            };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            if (isDanger)
                okBtn.SetResourceReference(Control.BackgroundProperty, "Error");
            okBtn.Click += (s, a) => { dlg.DialogResult = true; dlg.Close(); };
            btnRow.Children.Add(okBtn);
            Grid.SetColumn(btnRow, 1);
            footer.Children.Add(btnRow);

            root.Children.Add(footer);
            card.Child = root;
            dlg.Content = card;
            dlg.MouseLeftButtonDown += (s, a) =>
            {
                if (a.ButtonState == MouseButtonState.Pressed)
                {
                    try { dlg.DragMove(); } catch { }
                }
            };
            bool? res = dlg.ShowDialog();
            return res == true;
        }

        private async Task RunPluginSshAsync(string mode, bool copyOnly)
        {
            var pkgArgs = new List<string>();
            var displayLabels = new List<string>();
            int officialCount = 0;
            int highRiskCount = 0;
            int thirdPartyCount = 0;
            int builtinCount = 0;
            int customCount = 0;
            int duplicateCustomCount = 0;
            long estimatedMinOverlayMb = 0;
            if (mode == "install")
            {
                List<PluginEntry> entries;
                List<string> customPkgs;
                CollectPluginSelection(out entries, out customPkgs);
                if (entries.Count == 0 && customPkgs.Count == 0)
                {
                    SetFeedback("PluginFeedback", "请先勾选至少一个插件或在上方填写自定义包名。", "Muted");
                    return;
                }
                var check = GetOrRunPluginPreflight(entries, customPkgs);
                if (!check.CanProceed)
                {
                    SetFeedback("PluginFeedback", check.BuildCompactSummary(), "Error");
                    ShowPreflightReportDialog("无法安装 — 请先处理阻断问题", check, entries.Count + customPkgs.Count);
                    return;
                }
                officialCount = check.OfficialCount;
                highRiskCount = check.HighRiskCount;
                thirdPartyCount = check.ThirdPartyCount;
                builtinCount = check.BuiltinItems.Count;
                customCount = check.CustomNames.Count;
                duplicateCustomCount = check.DuplicateCustomCount;
                estimatedMinOverlayMb = check.EstimatedMinOverlayMb;
                var seenPkg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < entries.Count; i++)
                {
                    if (seenPkg.Add(entries[i].id))
                    {
                        pkgArgs.Add(entries[i].id);
                        string eName = (entries[i].name ?? "").Trim();
                        string eDesc = (entries[i].desc ?? "").Trim();
                        string label;
                        if (string.IsNullOrEmpty(eName))
                        {
                            label = string.IsNullOrEmpty(eDesc)
                                ? entries[i].id
                                : (eDesc + " (" + entries[i].id + ")");
                        }
                        else
                        {
                            bool hasCjk = System.Text.RegularExpressions.Regex.IsMatch(eName, @"[\u4e00-\u9fff]");
                            if (!hasCjk && !string.IsNullOrEmpty(eDesc))
                            {
                                string shortDesc = eDesc;
                                if (shortDesc.StartsWith(eName + " ", StringComparison.OrdinalIgnoreCase))
                                    shortDesc = shortDesc.Substring(eName.Length + 1).Trim();
                                label = eName + " — " + shortDesc + " (" + entries[i].id + ")";
                            }
                            else
                            {
                                label = eName + " (" + entries[i].id + ")";
                            }
                        }
                        displayLabels.Add(label);
                    }
                }
                for (int i = 0; i < customPkgs.Count; i++)
                {
                    if (seenPkg.Add(customPkgs[i]))
                    {
                        pkgArgs.Add(customPkgs[i]);
                        displayLabels.Add(customPkgs[i] + " (自定义)");
                    }
                }
            }

            string runner = PluginCatalog.LoadRunnerScript();
            string invokeArgs = mode == "probe" ? "probe" : ("install " + string.Join(" ", pkgArgs.ToArray()));
            string plainScript = runner + "\n";

            if (copyOnly)
            {
                string copyText = "cat <<'RFI_EOF' | sh -s " + invokeArgs + "\n" + plainScript + "RFI_EOF\n";
                Clipboard.SetText(copyText);
                SetFeedback("PluginFeedback", "已复制在线插件执行脚本（" + pkgArgs.Count + " 个包），可在任意 SSH 终端粘贴执行。", "Success");
                return;
            }

            string host, user;
            int port;
            bool userOverrodeTarget = false;
            while (true)
            {
                if (activeSshDevice == null)
                {
                    string msg = "请先在左侧 SSH 设备列表选择或添加一台设备。";
                    SetFeedback("PluginFeedback", msg, "Error");
                    EchoTerminalIfOpen("已拦截 · 未选设备", msg, "Error");
                    return;
                }
                if (!userOverrodeTarget)
                {
                    host = (activeSshDevice.Host ?? "").Trim();
                    user = string.IsNullOrEmpty(activeSshDevice.User) ? "root" : activeSshDevice.User.Trim();
                    port = activeSshDevice.Port;
                    SetSshTargetValues(host, port.ToString(), user, false);
                }
                else
                {
                    host = Get<TextBox>("SshHost").Text.Trim();
                    user = Get<TextBox>("SshUser").Text.Trim();
                    if (!Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out port)) port = 0;
                }
                if (!IsSafeSshHost(host) || !IsSafeSshUser(user) || port < 1 || port > 65535)
                {
                    string msg = "当前选中设备的 SSH 地址或端口无效，请先编辑设备或选择其他设备。";
                    SetFeedback("PluginFeedback", msg, "Error");
                    EchoTerminalIfOpen("已拦截 · " + (string.IsNullOrEmpty(host) ? "空地址" : host), msg, "Error");
                    return;
                }

                string probeKey = MakeSshSessionKey(user, host, port);
                bool alreadyConnectedHere = terminalSession != null && terminalSession.IsRunning
                    && !terminalPasswordMode
                    && !string.IsNullOrEmpty(activeSshSessionKey)
                    && string.Equals(activeSshSessionKey, probeKey, StringComparison.OrdinalIgnoreCase);
                if (alreadyConnectedHere) break;

                SetFeedback("PluginFeedback", "正在检测 SSH 连通性 (" + host + ":" + port + ")…", "Muted");
                bool reachable = await CheckTcpReachableAsync(host, port);
                if (reachable) break;
                SetFeedback("PluginFeedback", "[无法执行] 无法连接 " + host + ":" + port + "。", "Error");
                if (!ShowSshUnreachableRetryDialog(host, port, user, mode == "probe" ? "终端探测环境" : "终端一键安装 (" + pkgArgs.Count + ")"))
                    return;
                userOverrodeTarget = true;
            }

            if (mode == "install")
            {
                string selectedKey = MakeSshSessionKey(user, host, port);
                string connStatus;
                string connStatusBrushKey;
                if (terminalSession != null && terminalSession.IsRunning)
                {
                    bool matchesRunning = !string.IsNullOrEmpty(activeSshSessionKey) && string.Equals(activeSshSessionKey, selectedKey, StringComparison.OrdinalIgnoreCase);
                    if (matchesRunning)
                    {
                        if (terminalPasswordMode)
                        {
                            connStatus = "当前正在等待登录验证，确认后将重开安装会话";
                            connStatusBrushKey = "Accent";
                        }
                        else
                        {
                            connStatus = "当前已连接此设备，确认后将重开安装会话";
                            connStatusBrushKey = "Success";
                        }
                    }
                    else
                    {
                        connStatus = "当前已连接其他设备（" + (string.IsNullOrEmpty(activeSshSessionKey) ? "未知会话" : activeSshSessionKey) + "），确认后将终止原会话并切换";
                        connStatusBrushKey = "Error";
                    }
                }
                else
                {
                    connStatus = "未连接（端口可达，确认后将在内置终端连接并安装）";
                    connStatusBrushKey = "Error";
                }

                var summaryLines = new List<string>();
                if (estimatedMinOverlayMb > 0)
                    summaryLines.Add("预计可用空间需求：≥ " + estimatedMinOverlayMb + " MB");
                if (officialCount > 0)
                    summaryLines.Add("官方源：" + officialCount + " 个（可直接在线安装）");
                if (thirdPartyCount > 0)
                    summaryLines.Add("第三方源：" + thirdPartyCount + " 个（官方原版源可能缺失）");
                if (highRiskCount > 0)
                    summaryLines.Add("高危警告：含 " + highRiskCount + " 个高危插件，建议先备份配置");
                if (builtinCount > 0)
                    summaryLines.Add("内置/慎装提示：" + builtinCount + " 个");
                if (customCount > 0)
                    summaryLines.Add("自定义包名：" + customCount + " 个（未做目录元数据校验）");
                if (duplicateCustomCount > 0)
                    summaryLines.Add("已自动去重忽略 " + duplicateCustomCount + " 个重复自定义包名");

                string deviceTitle = string.IsNullOrEmpty(activeSshDevice.Name) || userOverrodeTarget
                    ? (user + "@" + host + ":" + port)
                    : (activeSshDevice.Name + "（" + user + "@" + host + ":" + port + "）");
                string confirmBtnLabel = connStatus.StartsWith("未连接", StringComparison.Ordinal) ? "连接并安装" : "确认安装";
                if (!ShowPluginInstallConfirmDialog(deviceTitle, connStatus, connStatusBrushKey, displayLabels, summaryLines, highRiskCount > 0, confirmBtnLabel))
                {
                    SetFeedback("PluginFeedback", "", "Muted");
                    return;
                }
            }

            OpenAppFilterLocalPlan oafPlan = null;
            if (mode == "install")
            {
                for (int i = 0; i < pkgArgs.Count; i++)
                {
                    if (string.Equals(pkgArgs[i], "luci-app-oaf", StringComparison.OrdinalIgnoreCase))
                    {
                        bool cancelled;
                        oafPlan = ShowOafOfflineDialog(out cancelled);
                        if (cancelled)
                        {
                            SetFeedback("PluginFeedback", "已取消 OAF 安装。", "Muted");
                            return;
                        }
                        break;
                    }
                }
            }

            string gzB64;
            using (var ms = new MemoryStream())
            {
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Compress, true))
                {
                    byte[] raw = System.Text.Encoding.UTF8.GetBytes(plainScript);
                    gz.Write(raw, 0, raw.Length);
                }
                gzB64 = Convert.ToBase64String(ms.ToArray());
            }

            string remoteCmd = "sh -c 'echo " + gzB64 + " | (base64 -d 2>/dev/null || openssl base64 -d -A) | (gzip -dc 2>/dev/null || zcat) | sh -s " + invokeArgs + "'";
            string sshArgs = "-t -p " + port + " -- " + user + "@" + host + " \"" + remoteCmd + "\"";
            string cmdArgs = "/k ssh " + sshArgs;
            bool launched;
            string taskTitle = (mode == "probe" ? "环境探测 · " : "在线插件安装 (" + pkgArgs.Count + ") · ") + user + "@" + host + ":" + port;
            if (oafPlan != null && oafPlan.IsValid)
            {
                string sshExe = ConPtySession.FindSshExecutable();
                string scpExe = string.IsNullOrEmpty(sshExe) ? null : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(sshExe), "scp.exe");
                if (string.IsNullOrEmpty(scpExe) || !System.IO.File.Exists(scpExe)) scpExe = "scp.exe";
                string fullLocalCmd = OpenAppFilterHelper.BuildScpAndInstallCommand(oafPlan, host, port, user, remoteCmd);
                cmdArgs = "/k " + fullLocalCmd;
                SetFeedback("PluginFeedback", "OAF 离线包 SHA-256 已计算：" + oafPlan.TargetArchiveSha256.Substring(0, 12) + "… 即将通过 SCP 推送并安装。", "Success");

                string tempCmdPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rfi-oaf-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".cmd");
                try
                {
                    string tempCmdContent = OpenAppFilterHelper.BuildOafTempCmdScript(oafPlan, sshExe ?? "ssh.exe", scpExe, host, port, user, remoteCmd);
                    System.IO.File.WriteAllText(tempCmdPath, tempCmdContent, new System.Text.UTF8Encoding(false));
                    pendingTempCmdFile = tempCmdPath;
                    string cmdExePath = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    launched = LaunchCustomExecutableInTerminal(
                        taskTitle,
                        cmdExePath,
                        "/d /c \"" + tempCmdPath + "\"",
                        cmdArgs,
                        "PluginFeedback",
                        "已启动 OAF 离线包校验推送安装（共 " + oafPlan.AllFiles().Count + " 个文件）。",
                        true,
                        MakeSshSessionKey(user, host, port));
                }
                catch (Exception ex)
                {
                    try { if (System.IO.File.Exists(tempCmdPath)) System.IO.File.Delete(tempCmdPath); } catch { }
                    pendingTempCmdFile = null;
                    SetFeedback("PluginFeedback", "生成 OAF 离线推送脚本失败：" + ex.Message, "Error");
                    return;
                }
            }
            else
            {
                string targetKey = MakeSshSessionKey(user, host, port);
                bool sameRunningSession = mode == "probe"
                    && terminalSession != null && terminalSession.IsRunning
                    && !string.IsNullOrEmpty(activeSshSessionKey)
                    && string.Equals(activeSshSessionKey, targetKey, StringComparison.OrdinalIgnoreCase);
                if (sameRunningSession && pluginProbeCaptureActive)
                {
                    SetFeedback("PluginFeedback", "正在探测当前设备环境，完成后将自动弹出结果…", "Accent");
                    launched = true;
                }
                else if (sameRunningSession && terminalPasswordMode)
                {
                    OpenTerminalDrawer();
                    FocusTerminalInput();
                    activeTerminalTaskKind = "probe";
                    activeTerminalFeedbackTarget = "PluginFeedback";
                    pendingTerminalAutoScript = BuildChunkedRemoteScript(gzB64, invokeArgs);
                    pluginProbeCaptureActive = true;
                    pluginProbeCaptureTarget = targetKey;
                    pluginProbeNeedsSysInfoAfter = !sshSysInfoAutoCapturedForSession;
                    pluginProbeCaptureBuffer.Length = 0;
                    SetFeedback("PluginFeedback", "当前设备正在等待手动输入 SSH 密码，已为您切至「终端」页签；登录后将自动探测并弹出结果。", "Accent");
                    launched = true;
                }
                else if (sameRunningSession && (terminalAutoPasswordSent || terminalAwaitingInitialAuth))
                {
                    activeTerminalTaskKind = "probe";
                    activeTerminalFeedbackTarget = "PluginFeedback";
                    pendingTerminalAutoScript = BuildChunkedRemoteScript(gzB64, invokeArgs);
                    pluginProbeCaptureActive = true;
                    pluginProbeCaptureTarget = targetKey;
                    pluginProbeNeedsSysInfoAfter = !sshSysInfoAutoCapturedForSession;
                    pluginProbeCaptureBuffer.Length = 0;
                    SetFeedback("PluginFeedback", "当前设备正在验证 SSH 登录，登录后将自动探测并弹出结果…", "Accent");
                    launched = true;
                }
                else if (sameRunningSession)
                {
                    try
                    {
                        pluginProbeCaptureActive = true;
                        pluginProbeCaptureTarget = targetKey;
                        pluginProbeNeedsSysInfoAfter = !sshSysInfoAutoCapturedForSession;
                        pluginProbeCaptureBuffer.Length = 0;
                        AppendTerminalSystemLine("[复用当前连接执行环境探测] " + user + "@" + host + ":" + port, "Muted");
                        terminalSession.WriteText(BuildChunkedRemoteScript(gzB64, invokeArgs));
                        activeTerminalTaskKind = "probe";
                        activeTerminalFeedbackTarget = "PluginFeedback";
                        SetFeedback("PluginFeedback", "正在探测当前设备环境，完成后将自动弹出结果…", "Accent");
                        launched = true;
                    }
                    catch (Exception ex)
                    {
                        pluginProbeCaptureActive = false;
                        pluginProbeCaptureTarget = null;
                        pluginProbeNeedsSysInfoAfter = false;
                        pluginProbeCaptureBuffer.Length = 0;
                        SetFeedback("PluginFeedback", "复用当前连接执行探测失败：" + ex.Message, "Error");
                        launched = false;
                    }
                }
                else
                {
                    string launchArgs = sshArgs;
                    if (mode == "probe")
                    {
                        pendingTerminalAutoScript = BuildChunkedRemoteScript(gzB64, invokeArgs);
                        pluginProbeCaptureActive = true;
                        pluginProbeCaptureTarget = targetKey;
                        pluginProbeNeedsSysInfoAfter = true;
                        pluginProbeCaptureBuffer.Length = 0;
                        launchArgs = "-t -p " + port + " -- " + user + "@" + host;
                    }
                    else
                    {
                        pendingTerminalAutoScript = null;
                        pluginProbeCaptureActive = false;
                        pluginProbeCaptureTarget = null;
                        pluginProbeNeedsSysInfoAfter = false;
                        pluginProbeCaptureBuffer.Length = 0;
                    }
                    launched = LaunchSshCommandUnified(
                        taskTitle,
                        launchArgs,
                        cmdArgs,
                        "PluginFeedback",
                        mode == "probe"
                            ? "正在后台连接并探测环境，完成后将直接弹出结果（如需手动输入密码或确认指纹将自动切至「终端」）…"
                            : "正在内置终端启动在线插件安装（" + pkgArgs.Count + " 个包）…",
                        mode != "probe");
                    if (!launched)
                    {
                        pendingTerminalAutoScript = null;
                        pluginProbeCaptureActive = false;
                        pluginProbeCaptureTarget = null;
                        pluginProbeNeedsSysInfoAfter = false;
                        pluginProbeCaptureBuffer.Length = 0;
                    }
                }
            }
            if (!launched)
            {
                var fb = Label("PluginFeedback");
                if (fb != null && !string.IsNullOrEmpty(fb.Text) && fb.Text.StartsWith("正在检测 SSH 连通性", StringComparison.Ordinal))
                    SetFeedback("PluginFeedback", "", "Muted");
            }
        }

        private static string BuildChunkedRemoteScript(string gzB64, string invokeArgs)
        {
            string tmpPath = "/tmp/.rfi_p_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".b64";
            var sb = new System.Text.StringBuilder();
            sb.Append("cat <<'RFI_B64' > ").Append(tmpPath).Append('\r');
            const int chunkLen = 180;
            for (int offset = 0; offset < gzB64.Length; offset += chunkLen)
            {
                int len = Math.Min(chunkLen, gzB64.Length - offset);
                sb.Append(gzB64.Substring(offset, len)).Append('\r');
            }
            sb.Append("RFI_B64\r");
            sb.Append("(base64 -d ").Append(tmpPath).Append(" 2>/dev/null || openssl base64 -d -A -in ").Append(tmpPath).Append(") | (gzip -dc 2>/dev/null || zcat) | sh -s ").Append(invokeArgs).Append("; rm -f ").Append(tmpPath).Append('\r');
            return sb.ToString();
        }

        private static string BuildSshInitScript(string lanIp, bool eth0Wan, bool https, bool zhCn, bool temp, bool expand, bool openBox, int openBoxPort, bool openClash, bool dryRun)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("set -u\n");
            sb.Append("[ \"$(id -u)\" = 0 ] || { echo '[ERROR] 请使用 root 账号执行'; exit 1; }\n");
            sb.Append("command -v uci >/dev/null 2>&1 || { echo '[ERROR] 未检测到 OpenWrt/uci 环境'; exit 1; }\n");
            sb.Append("fmt_kb() { awk -v k=\"${1:-0}\" 'BEGIN{ if (k >= 1048576) printf \"%.1f GB\", k/1048576; else if (k >= 1024) printf \"%.0f MB\", k/1024; else printf \"%d KB\", k }'; }\n");
            sb.Append("echo '=== 系统信息 ==='\n");
            sb.Append("if [ -r /etc/openwrt_release ]; then\n");
            sb.Append("  SYS_ID=$(sed -n \"s/^DISTRIB_ID='\\?\\([^']*\\)'\\?$/\\1/p\" /etc/openwrt_release | head -n1)\n");
            sb.Append("  SYS_REL=$(sed -n \"s/^DISTRIB_RELEASE='\\?\\([^']*\\)'\\?$/\\1/p\" /etc/openwrt_release | head -n1)\n");
            sb.Append("  SYS_TGT=$(sed -n \"s/^DISTRIB_TARGET='\\?\\([^']*\\)'\\?$/\\1/p\" /etc/openwrt_release | head -n1)\n");
            sb.Append("  SYS_ARCH=$(sed -n \"s/^DISTRIB_ARCH='\\?\\([^']*\\)'\\?$/\\1/p\" /etc/openwrt_release | head -n1)\n");
            sb.Append("  echo \"系统: ${SYS_ID:-OpenWrt} ${SYS_REL:-未知}  平台: ${SYS_TGT:-未知}  架构: ${SYS_ARCH:-未知}\"\n");
            sb.Append("else\n");
            sb.Append("  echo \"内核: $(uname -a)\"\n");
            sb.Append("fi\n");
            sb.Append("PKG=''; command -v apk >/dev/null 2>&1 && PKG=apk || { command -v opkg >/dev/null 2>&1 && PKG=opkg; }\n");
            sb.Append("ONLINE=0; (ping -c1 -W2 223.5.5.5 >/dev/null 2>&1 || ping -c1 -W2 119.29.29.29 >/dev/null 2>&1) && ONLINE=1\n");
            sb.Append("FREE_KB=$(df -k /overlay 2>/dev/null | awk 'NR==2{print $4}'); [ -n \"${FREE_KB:-}\" ] || FREE_KB=$(df -k / | awk 'NR==2{print $4}')\n");
            sb.Append("wc=0; for l in /sys/class/net/*; do [ -d \"$l/device\" ] && [ \"$(cat \"$l/type\" 2>/dev/null)\" = 1 ] && [ ! -e \"$l/phy80211\" ] && [ ! -e \"$l/wireless\" ] && wc=$((wc+1)); done\n");
            sb.Append("echo \"包管理器: ${PKG:-未找到}  外网: $([ \"$ONLINE\" = 1 ] && echo '正常' || echo '离线')  可用空间: $(fmt_kb \"${FREE_KB:-0}\")  有线网口: ${wc} 个\"\n");
            sb.Append("echo ''\n");
            sb.Append("echo '=== 检查项目 ==='\n");
            sb.Append("DRY=").Append(dryRun ? "1" : "0").Append("; NET_CHG=0; HTTP_CHG=0; STAT_CHG=0; PKG_UPDATED=0; FEED_BACKED_UP=0\n");
            sb.Append("FEED_BAK_DIR=\"/tmp/rfi_feeds_bak_$$\"\n");
            sb.Append("run_to() { _t=\"$1\"; shift; if command -v timeout >/dev/null 2>&1; then timeout \"$_t\" \"$@\"; else \"$@\"; fi; }\n");
            sb.Append("has_local_cache() {\n");
            sb.Append("  if [ \"$PKG\" = apk ]; then for _c in /var/cache/apk/*.apk /etc/apk/cache/*.apk; do [ -e \"$_c\" ] && return 0; done;\n");
            sb.Append("  elif [ \"$PKG\" = opkg ]; then for _c in /tmp/opkg-lists/* /var/opkg-lists/*; do [ -s \"$_c\" ] && return 0; done; fi\n");
            sb.Append("  return 1\n");
            sb.Append("}\n");
            sb.Append("feed_files() {\n");
            sb.Append("  for _f in /etc/opkg/distfeeds.conf /etc/opkg/customfeeds.conf /etc/apk/repositories.d/*.list /etc/apk/repositories; do\n");
            sb.Append("    [ -f \"$_f\" ] && echo \"$_f\"\n");
            sb.Append("  done\n");
            sb.Append("}\n");
            sb.Append("backup_feeds() {\n");
            sb.Append("  [ \"$FEED_BACKED_UP\" = 1 ] && return 0\n");
            sb.Append("  rm -rf \"$FEED_BAK_DIR\" && mkdir -p \"$FEED_BAK_DIR\" || return 1\n");
            sb.Append("  : > \"${FEED_BAK_DIR}/manifest\" || return 1\n");
            sb.Append("  _bi=0\n");
            sb.Append("  for _f in $(feed_files); do\n");
            sb.Append("    _bi=$((_bi + 1))\n");
            sb.Append("    cp -p \"$_f\" \"${FEED_BAK_DIR}/${_bi}.bak\" 2>/dev/null || { rm -rf \"$FEED_BAK_DIR\"; return 1; }\n");
            sb.Append("    printf '%s|%s\\n' \"$_bi\" \"$_f\" >> \"${FEED_BAK_DIR}/manifest\" || { rm -rf \"$FEED_BAK_DIR\"; return 1; }\n");
            sb.Append("  done\n");
            sb.Append("  FEED_BACKED_UP=1; return 0\n");
            sb.Append("}\n");
            sb.Append("restore_feeds() {\n");
            sb.Append("  [ \"$FEED_BACKED_UP\" = 0 ] && return 0\n");
            sb.Append("  if [ -f \"${FEED_BAK_DIR}/manifest\" ]; then\n");
            sb.Append("    while IFS='|' read -r _bi _f; do\n");
            sb.Append("      [ -n \"$_bi\" ] && [ -n \"$_f\" ] && [ -f \"${FEED_BAK_DIR}/${_bi}.bak\" ] && cp -p \"${FEED_BAK_DIR}/${_bi}.bak\" \"$_f\" 2>/dev/null || true\n");
            sb.Append("    done < \"${FEED_BAK_DIR}/manifest\"\n");
            sb.Append("  fi\n");
            sb.Append("  rm -rf \"$FEED_BAK_DIR\" 2>/dev/null || true\n");
            sb.Append("  FEED_BACKED_UP=0\n");
            sb.Append("}\n");
            sb.Append("trap 'restore_feeds' EXIT INT TERM\n");
            sb.Append("switch_cn_mirror() {\n");
            sb.Append("  _m=\"$1\"; _chg=0\n");
            sb.Append("  backup_feeds || { echo '[WARN] 软件源备份失败，已跳过镜像切换'; return 1; }\n");
            sb.Append("  for _f in $(feed_files); do\n");
            sb.Append("    grep -qE 'downloads\\.(openwrt|immortalwrt)\\.org' \"$_f\" 2>/dev/null || continue\n");
            sb.Append("    _tf=\"${_f}.rfi_tmp_$$\"\n");
            sb.Append("    if sed -e \"s|https://downloads\\.openwrt\\.org|https://${_m}/openwrt|g\" -e \"s|http://downloads\\.openwrt\\.org|https://${_m}/openwrt|g\" -e \"s|https://downloads\\.immortalwrt\\.org|https://${_m}/immortalwrt|g\" -e \"s|http://downloads\\.immortalwrt\\.org|https://${_m}/immortalwrt|g\" \"$_f\" > \"$_tf\" 2>/dev/null && mv -f \"$_tf\" \"$_f\" 2>/dev/null; then\n");
            sb.Append("      _chg=1\n");
            sb.Append("    else rm -f \"$_tf\"; restore_feeds; return 1; fi\n");
            sb.Append("  done\n");
            sb.Append("  [ \"$_chg\" = 1 ]\n");
            sb.Append("}\n");
            sb.Append("pkg_update_once() {\n");
            sb.Append("  [ \"$PKG_UPDATED\" = 1 ] && return 0\n");
            sb.Append("  [ \"$PKG_UPDATED\" = 2 ] && { echo '[SKIP] 本次索引更新已失败，跳过冗余更新'; return 1; }\n");
            sb.Append("  if [ \"$PKG\" = apk ]; then\n");
            sb.Append("    run_to 25 apk update && { PKG_UPDATED=1; return 0; }\n");
            sb.Append("  elif [ \"$PKG\" = opkg ]; then\n");
            sb.Append("    run_to 25 opkg update && { PKG_UPDATED=1; return 0; }\n");
            sb.Append("  else PKG_UPDATED=2; return 1; fi\n");
            sb.Append("  if [ \"$ONLINE\" = 1 ]; then\n");
            sb.Append("    for _m in mirrors.tuna.tsinghua.edu.cn mirrors.ustc.edu.cn mirrors.aliyun.com; do\n");
            sb.Append("      restore_feeds\n");
            sb.Append("      switch_cn_mirror \"$_m\" || continue\n");
            sb.Append("      echo \"[INFO] 默认源超时/失败，尝试切换国内源: $_m\"\n");
            sb.Append("      if [ \"$PKG\" = apk ]; then run_to 25 apk update && { PKG_UPDATED=1; return 0; }\n");
            sb.Append("      else run_to 25 opkg update && { PKG_UPDATED=1; return 0; }; fi\n");
            sb.Append("    done\n");
            sb.Append("    restore_feeds\n");
            sb.Append("  fi\n");
            sb.Append("  PKG_UPDATED=2; echo '[WARN] 软件源更新失败或超时，已恢复原配置并跳过后续冗余更新'; return 1\n");
            sb.Append("}\n");
            sb.Append("pkg_installed() {\n");
            sb.Append("  _p=\"$1\"\n");
            sb.Append("  if [ \"$PKG\" = apk ]; then\n");
            sb.Append("    apk info -e \"$_p\" >/dev/null 2>&1 && return 0\n");
            sb.Append("  elif [ \"$PKG\" = opkg ]; then\n");
            sb.Append("    opkg list-installed \"$_p\" 2>/dev/null | grep -q \"^${_p} \" && return 0\n");
            sb.Append("    opkg status \"$_p\" 2>/dev/null | grep -q '^Status:.*installed' && return 0\n");
            sb.Append("  fi\n");
            sb.Append("  [ -f \"/usr/lib/opkg/info/${_p}.control\" ] && return 0\n");
            sb.Append("  case \"$_p\" in\n");
            sb.Append("    luci-i18n-base-zh-cn) [ -f /usr/lib/lua/luci/i18n/base.zh-cn.lmo ] && return 0 ;;\n");
            sb.Append("    luci-i18n-statistics-zh-cn) [ -f /usr/lib/lua/luci/i18n/statistics.zh-cn.lmo ] && return 0 ;;\n");
            sb.Append("    luci-app-statistics) { [ -f /etc/init.d/luci_statistics ] || [ -f /etc/config/luci_statistics ]; } && return 0 ;;\n");
            sb.Append("    collectd-mod-thermal) [ -f /usr/lib/collectd/thermal.so ] && return 0 ;;\n");
            sb.Append("  esac\n");
            sb.Append("  return 1\n");
            sb.Append("}\n");
            sb.Append("pkg_install() {\n");
            sb.Append("  [ -z \"$PKG\" ] && return 1\n");
            sb.Append("  if has_local_cache; then\n");
            sb.Append("    echo '[INFO] 优先尝试本地缓存/现有索引安装...'\n");
            sb.Append("    if [ \"$PKG\" = apk ]; then run_to 30 apk add --no-network \"$@\" >/dev/null 2>&1 && return 0;\n");
            sb.Append("    elif [ \"$PKG\" = opkg ]; then run_to 30 opkg install \"$@\" >/dev/null 2>&1 && return 0; fi\n");
            sb.Append("  fi\n");
            sb.Append("  [ \"$ONLINE\" = 1 ] || return 1\n");
            sb.Append("  pkg_update_once || return 1\n");
            sb.Append("  if [ \"$PKG\" = apk ]; then run_to 60 apk add \"$@\"\n");
            sb.Append("  else run_to 60 opkg install \"$@\"; fi\n");
            sb.Append("}\n");

            if (lanIp.Length > 0)
            {
                sb.Append("CUR_IP=$(uci -q get network.lan.ipaddr || echo '未设置')\n");
                sb.Append("CUR_IP_FIRST=\"${CUR_IP%% *}\"\n");
                sb.Append("CUR_IP_BARE=\"${CUR_IP_FIRST%%/*}\"\n");
                sb.Append("if [ \"$CUR_IP_BARE\" = '").Append(lanIp).Append("' ]; then\n");
                sb.Append("  echo \"[SKIP] LAN IP 已是 $CUR_IP，无需重复修改\"\n");
                sb.Append("else\n");
                sb.Append("  echo \"[CHECK] 当前 LAN IP: $CUR_IP  计划修改为: ").Append(lanIp).Append("\"\n");
                sb.Append("  if [ \"$DRY\" = 0 ]; then\n");
                sb.Append("    [ -f /etc/config/network.rfi.bak ] || cp -f /etc/config/network /etc/config/network.rfi.bak 2>/dev/null || true\n");
                sb.Append("    NEW_UCI_IP='").Append(lanIp).Append("'\n");
                sb.Append("    case \"$CUR_IP_FIRST\" in */*) [ -z \"$(uci -q get network.lan.netmask || echo '')\" ] && NEW_UCI_IP='").Append(lanIp).Append("/'\"${CUR_IP_FIRST#*/}\" ;; esac\n");
                sb.Append("    uci set network.lan.ipaddr=\"$NEW_UCI_IP\" && uci commit network && NET_CHG=1 && echo \"[OK] 已保存新 LAN IP: $NEW_UCI_IP（重启网络后生效；撤销: cp -f /etc/config/network.rfi.bak /etc/config/network）\"\n");
                sb.Append("  fi\n");
                sb.Append("fi\n");
            }
            if (eth0Wan)
            {
                sb.Append("if [ ! -d /sys/class/net/eth0/device ] || [ -e /sys/class/net/eth0/phy80211 ] || [ -e /sys/class/net/eth0/wireless ]; then echo '[SKIP] 未找到有线 eth0 接口';\n");
                sb.Append("elif [ \"$wc\" -lt 2 ]; then echo '[SKIP] 单网口设备，已禁止 eth0->WAN 以防失联';\n");
                sb.Append("else\n");
                sb.Append("  CUR_WAN=$(uci -q get network.wan.device || uci -q get network.wan.ifname || echo '未配置')\n");
                sb.Append("  _ld=$(uci -q get network.lan.device || echo '')\n");
                sb.Append("  _ds=''; _cp=''\n");
                sb.Append("  if [ -n \"$_ld\" ]; then _ds=$(uci show network 2>/dev/null | awk -F= -v n=\"$_ld\" '{v=$2; gsub(/^\\047|\\047$/,\"\",v); if ($1 ~ /^network\\.@device\\[[0-9]+\\]\\.name$/ && v==n) {sub(/\\.name$/,\"\",$1); print $1; exit}}'); [ -n \"$_ds\" ] && _cp=$(uci -q get \"${_ds}.ports\" || echo ''); fi\n");
                sb.Append("  echo \"[CHECK] 当前 WAN 口: ${CUR_WAN:-未配置}  当前 LAN 桥(${_ld:-无}): ${_cp:-无}  有线网口: ${wc} 个\"\n");
                sb.Append("  if [ \"$CUR_WAN\" = 'eth0' ]; then\n");
                sb.Append("    echo '[SKIP] eth0 已是当前 WAN 口，无需重复修改'\n");
                sb.Append("  else\n");
                sb.Append("    if [ \"$CUR_WAN\" != '未配置' ] && [ -n \"$CUR_WAN\" ]; then echo \"[WARN] 当前 WAN 口已设为 ${CUR_WAN}，继续执行将改为 eth0（改前已备份 /etc/config/network.rfi.bak）\"; fi\n");
                sb.Append("    case \" $_cp \" in *' eth0 '*) echo \"[WARN] eth0 当前属于 LAN 桥(${_ld})，设为 WAN 后将移出 LAN，请确认管理网线未插在 eth0 上\" ;; esac\n");
                sb.Append("    if [ \"$DRY\" = 0 ]; then\n");
                sb.Append("      [ -f /etc/config/network.rfi.bak ] || cp -f /etc/config/network /etc/config/network.rfi.bak 2>/dev/null || true\n");
                sb.Append("      _eok=1\n");
                sb.Append("      if [ -n \"$_ds\" ]; then\n");
                sb.Append("        case \" $_cp \" in\n");
                sb.Append("          *' eth0 '*)\n");
                sb.Append("            _left=0; for _lp in $_cp; do [ \"$_lp\" != 'eth0' ] && _left=$((_left+1)); done\n");
                sb.Append("            if [ \"$_left\" -lt 1 ]; then echo '[WARN] 移出 eth0 后 LAN 桥将无剩余网口，已禁止操作以防失联'; _eok=0;\n");
                sb.Append("            else uci -q del_list \"${_ds}.ports=eth0\" || _eok=0; _np=\" $(uci -q get \"${_ds}.ports\" || echo '') \"; case \"$_np\" in *' eth0 '*) _eok=0 ;; esac; fi ;;\n");
                sb.Append("        esac\n");
                sb.Append("      fi\n");
                sb.Append("      if [ \"$_eok\" = 1 ] && uci set network.wan=interface && uci set network.wan.device='eth0' && uci commit network; then\n");
                sb.Append("        NET_CHG=1; echo '[OK] 已保存 eth0 为 WAN 口配置（尚未重启网络生效；如需撤销可执行: cp -f /etc/config/network.rfi.bak /etc/config/network）'\n");
                sb.Append("      else\n");
                sb.Append("        uci -q revert network 2>/dev/null || true; [ -f /etc/config/network.rfi.bak ] && cp -f /etc/config/network.rfi.bak /etc/config/network; echo '[WARN] eth0->WAN 已中止或失败，已恢复网络配置'\n");
                sb.Append("      fi\n");
                sb.Append("    fi\n");
                sb.Append("  fi\n");
                sb.Append("fi\n");
            }
            if (https)
            {
                sb.Append("if [ ! -f /etc/config/uhttpd ]; then echo '[SKIP] 未找到 uhttpd 配置';\n");
                sb.Append("else\n");
                sb.Append("  echo '[CHECK] HTTPS 后台检测中...'\n");
                sb.Append("  CUR_HTTPS=$(uci -q get uhttpd.main.redirect_https || echo '0')\n");
                sb.Append("  if [ \"$DRY\" = 1 ]; then\n");
                sb.Append("    if [ -s /etc/uhttpd.crt ] && [ -s /etc/uhttpd.key ]; then\n");
                sb.Append("      [ \"$CUR_HTTPS\" = 1 ] && echo '[OK] 已有证书且已开启 HTTPS 强制跳转，无需重复修改' || echo '[OK] 已有证书，可直接开启 HTTPS'\n");
                sb.Append("    elif command -v openssl >/dev/null 2>&1; then\n");
                sb.Append("      echo '[CHECK] 暂无证书，但本地已装 openssl，可直接生成证书（无需联网）'\n");
                sb.Append("    elif pkg_installed px5g-mbedtls || pkg_installed px5g || has_local_cache; then\n");
                sb.Append("      echo '[CHECK] 暂无证书，将优先使用本地证书工具/缓存尝试生成，必要时联网（超时自动切国内源）'\n");
                sb.Append("    else echo '[INFO] 暂无证书，正式执行时将优先查本地缓存，必要时联网安装 px5g-mbedtls/luci-ssl 或 openssl-util（超时自动切国内源）'; fi\n");
                sb.Append("  else\n");
                sb.Append("    if [ ! -s /etc/uhttpd.crt ] || [ ! -s /etc/uhttpd.key ]; then\n");
                sb.Append("      if command -v openssl >/dev/null 2>&1; then\n");
                sb.Append("        echo '[INFO] 优先使用本地 openssl 生成自签名证书...'\n");
                sb.Append("        openssl req -x509 -newkey rsa:2048 -nodes -keyout /etc/uhttpd.key -out /etc/uhttpd.crt -days 3650 -subj '/CN=OpenWrt' >/dev/null 2>&1 || true\n");
                sb.Append("      elif pkg_installed px5g-mbedtls || pkg_installed px5g; then\n");
                sb.Append("        echo '[INFO] 优先尝试本地 px5g/uhttpd 自动生成证书...'\n");
                sb.Append("        /etc/init.d/uhttpd restart >/dev/null 2>&1 || true\n");
                sb.Append("      fi\n");
                sb.Append("      if [ ! -s /etc/uhttpd.crt ] || [ ! -s /etc/uhttpd.key ]; then\n");
                sb.Append("        if [ \"$ONLINE\" = 1 ] || has_local_cache; then\n");
                sb.Append("          pkg_install px5g-mbedtls libustream-mbedtls luci-ssl || pkg_install openssl-util || true\n");
                sb.Append("          /etc/init.d/uhttpd restart >/dev/null 2>&1 || true\n");
                sb.Append("          if [ ! -s /etc/uhttpd.crt ] || [ ! -s /etc/uhttpd.key ]; then\n");
                sb.Append("            command -v openssl >/dev/null 2>&1 && openssl req -x509 -newkey rsa:2048 -nodes -keyout /etc/uhttpd.key -out /etc/uhttpd.crt -days 3650 -subj '/CN=OpenWrt' >/dev/null 2>&1 || true\n");
                sb.Append("          fi\n");
                sb.Append("        else echo '[WARN] 离线且无本地缓存/证书工具，已保留 HTTP 防止失联'; fi\n");
                sb.Append("      fi\n");
                sb.Append("    fi\n");
                sb.Append("    if [ -s /etc/uhttpd.crt ] && [ -s /etc/uhttpd.key ]; then\n");
                sb.Append("      if [ \"$CUR_HTTPS\" = 1 ]; then echo '[SKIP] 已开启 HTTPS 强制跳转，无需重复修改';\n");
                sb.Append("      else uci set uhttpd.main.redirect_https='1' && uci commit uhttpd && HTTP_CHG=1 && echo '[OK] 证书就绪，已开启 HTTPS 强制跳转'; fi\n");
                sb.Append("    else echo '[WARN] 证书仍缺失，已保留 HTTP 访问'; fi\n");
                sb.Append("  fi\n");
                sb.Append("fi\n");
            }
            if (zhCn || temp)
            {
                sb.Append("CUR_LANG=$(uci -q get luci.main.lang || echo '')\n");
                sb.Append("ZH_BASE_OK=0; pkg_installed luci-i18n-base-zh-cn && ZH_BASE_OK=1\n");
                sb.Append("WANT_PKGS=''\n");
                if (zhCn) sb.Append("WANT_PKGS=\"$WANT_PKGS luci-i18n-base-zh-cn\"\n");
                if (temp)
                {
                    sb.Append("WANT_PKGS=\"$WANT_PKGS collectd-mod-thermal luci-app-statistics\"\n");
                    if (zhCn) sb.Append("WANT_PKGS=\"$WANT_PKGS luci-i18n-statistics-zh-cn\"\n");
                    else sb.Append("if [ \"$ZH_BASE_OK\" = 1 ] || [ \"$CUR_LANG\" = zh_cn ] || [ \"$CUR_LANG\" = zh-cn ]; then WANT_PKGS=\"$WANT_PKGS luci-i18n-statistics-zh-cn\"; fi\n");
                }
                sb.Append("pkg_label() {\n");
                sb.Append("  case \"$1\" in\n");
                sb.Append("    luci-i18n-base-zh-cn) echo '中文语言包（luci-i18n-base-zh-cn）' ;;\n");
                sb.Append("    collectd-mod-thermal) echo '温度传感器模块（collectd-mod-thermal）' ;;\n");
                sb.Append("    luci-app-statistics) echo '系统统计面板（luci-app-statistics）' ;;\n");
                sb.Append("    luci-i18n-statistics-zh-cn) echo '统计面板中文包（luci-i18n-statistics-zh-cn）' ;;\n");
                sb.Append("    *) echo \"$1\" ;;\n");
                sb.Append("  esac\n");
                sb.Append("}\n");
                sb.Append("INSTALLED_PKGS=''; MISSING_PKGS=''\n");
                sb.Append("for _p in $WANT_PKGS; do\n");
                sb.Append("  if pkg_installed \"$_p\"; then\n");
                sb.Append("    INSTALLED_PKGS=\"${INSTALLED_PKGS:+$INSTALLED_PKGS }$_p\"\n");
                sb.Append("    echo \"[OK] 已安装（无需重复）: $(pkg_label \"$_p\")\"\n");
                sb.Append("  else\n");
                sb.Append("    MISSING_PKGS=\"${MISSING_PKGS:+$MISSING_PKGS }$_p\"\n");
                sb.Append("  fi\n");
                sb.Append("done\n");
                sb.Append("if [ -n \"$MISSING_PKGS\" ]; then\n");
                sb.Append("  MISS_LABELS=''\n");
                sb.Append("  for _p in $MISSING_PKGS; do MISS_LABELS=\"${MISS_LABELS:+$MISS_LABELS、}$(pkg_label \"$_p\")\"; done\n");
                sb.Append("  if [ \"$ONLINE\" = 0 ] && ! has_local_cache; then echo \"[SKIP] 未联网且无本地缓存，跳过安装缺失项: $MISS_LABELS\"\n");
                sb.Append("  elif [ -z \"$PKG\" ]; then echo \"[SKIP] 未找到 apk/opkg，无法安装缺失项: $MISS_LABELS\"\n");
                sb.Append("  elif [ \"${FREE_KB:-0}\" -lt 8192 ]; then echo \"[WARN] 可用空间不足 8 MB，暂不安装缺失项: $MISS_LABELS\"\n");
                sb.Append("  else\n");
                sb.Append("    echo \"[CHECK] 计划安装（仅缺失项）: $MISS_LABELS\"\n");
                sb.Append("    if [ \"$DRY\" = 0 ]; then\n");
                sb.Append("      pkg_install $MISSING_PKGS || true\n");
                sb.Append("      STILL_LABELS=''\n");
                sb.Append("      for _p in $MISSING_PKGS; do pkg_installed \"$_p\" || STILL_LABELS=\"${STILL_LABELS:+$STILL_LABELS、}$(pkg_label \"$_p\")\"; done\n");
                sb.Append("      if [ -z \"$STILL_LABELS\" ]; then echo '[OK] 缺失软件包已全部安装完成'\n");
                sb.Append("      else echo \"[WARN] 以下软件包仍未安装成功，请检查软件源: $STILL_LABELS\"; fi\n");
                sb.Append("    fi\n");
                sb.Append("  fi\n");
                sb.Append("fi\n");
                if (zhCn)
                {
                    sb.Append("if pkg_installed luci-i18n-base-zh-cn; then\n");
                    sb.Append("  CUR_LANG=$(uci -q get luci.main.lang || echo '')\n");
                    sb.Append("  if [ \"$CUR_LANG\" = zh_cn ] || [ \"$CUR_LANG\" = zh-cn ]; then\n");
                    sb.Append("    echo \"[OK] LuCI 界面语言已为中文 ($CUR_LANG)\"\n");
                    sb.Append("  elif [ \"$DRY\" = 1 ]; then\n");
                    sb.Append("    echo \"[CHECK] 当前 LuCI 语言为 ${CUR_LANG:-默认}，正式执行时将切换为 zh_cn\"\n");
                    sb.Append("  else\n");
                    sb.Append("    uci set luci.main.lang='zh_cn' && uci commit luci && echo '[OK] 已将 LuCI 语言切换为 zh_cn（刷新浏览器生效）'\n");
                    sb.Append("  fi\n");
                    sb.Append("fi\n");
                }
                if (temp)
                {
                    sb.Append("HAS_SENSOR=0\n");
                    sb.Append("for _s in /sys/class/thermal/thermal_zone* /sys/class/hwmon/hwmon*/temp*_input; do [ -e \"$_s\" ] && { HAS_SENSOR=1; break; }; done\n");
                    sb.Append("[ \"$HAS_SENSOR\" = 0 ] && echo '[INFO] 未检测到 thermal_zone/hwmon 温度传感器，可能无法读取 CPU/GPU 温度（常见于部分虚拟机/容器）'\n");
                    sb.Append("if pkg_installed collectd-mod-thermal && pkg_installed luci-app-statistics; then\n");
                    sb.Append("  TH_EN=$(uci -q get luci_statistics.collectd_thermal.enable || echo '')\n");
                    sb.Append("  if [ \"$TH_EN\" = 1 ]; then\n");
                    sb.Append("    echo '[OK] 温度监控组件已安装且已启用 collectd_thermal'\n");
                    sb.Append("  elif [ -f /etc/config/luci_statistics ]; then\n");
                    sb.Append("    if [ \"$DRY\" = 1 ]; then echo '[CHECK] 温度监控组件已安装，但尚未启用 collectd_thermal，正式执行时将自动启用'\n");
                    sb.Append("    else uci -q set luci_statistics.collectd_thermal.enable='1' && uci commit luci_statistics && STAT_CHG=1 && echo '[OK] 已启用 collectd_thermal 温度采集'; fi\n");
                    sb.Append("  fi\n");
                    sb.Append("fi\n");
                }
            }
            if (expand)
            {
                sb.Append(QkaAutomationScripts.BuildAutoExpandScript());
            }
            if (openBox)
            {
                if (dryRun)
                {
                    sb.Append("echo ''\n");
                    sb.Append("echo '=== Open-Box 环境预检 ==='\n");
                    sb.Append("OB_ARCH=$(uname -m 2>/dev/null || echo unknown)\n");
                    sb.Append("MEM_KB=$(awk '/MemTotal:/{print $2}' /proc/meminfo 2>/dev/null || echo 0)\n");
                    sb.Append("MEM_MB=$((MEM_KB / 1024))\n");
                    sb.Append("OB_INSTALLED=0; if [ -d /opt/open-box ] || command -v open-box >/dev/null 2>&1; then OB_INSTALLED=1; fi\n");
                    sb.Append("echo \"架构: $OB_ARCH  内存: $(fmt_kb \"${MEM_KB:-0}\")  可用空间: $(fmt_kb \"${FREE_KB:-0}\")\"\n");
                    sb.Append("case \"$OB_ARCH\" in x86_64|aarch64|arm64|armv7*) ;; *) echo '注意: 架构可能不受官方二进制支持，请核对 Release 资产' ;; esac\n");
                    sb.Append("[ \"${MEM_MB:-0}\" -lt 128 ] && echo '注意: 内存低于 128 MB，运行 Open-Box 可能不稳定'\n");
                    sb.Append("[ \"${FREE_KB:-0}\" -lt 65536 ] && echo '注意: 可用空间低于 64 MB，建议先扩容'\n");
                    sb.Append("PORT_USED=0; PORT_CHK=0; if command -v ss >/dev/null 2>&1; then PORT_CHK=1; ss -ltn 2>/dev/null | grep -q ':").Append(openBoxPort).Append(" ' && PORT_USED=1; elif command -v netstat >/dev/null 2>&1; then PORT_CHK=1; netstat -ltn 2>/dev/null | grep -q ':").Append(openBoxPort).Append(" ' && PORT_USED=1; fi\n");
                    sb.Append("if [ \"$OB_INSTALLED\" = 1 ]; then\n");
                    sb.Append("  echo '安装状态: [已安装] 检测到 Open-Box 文件或命令已存在'\n");
                    sb.Append("  if [ \"$PORT_USED\" = 1 ]; then echo '端口 ").Append(openBoxPort).Append(": [正常] 正在监听（通常是已安装的 Open-Box 面板本身）'; elif [ \"$PORT_CHK\" = 1 ]; then echo '端口 ").Append(openBoxPort).Append(": [未监听] 当前空闲'; fi\n");
                    sb.Append("else\n");
                    sb.Append("  echo '安装状态: [未安装] 正式执行时将补齐依赖并按配置拉取安装 Open-Box'\n");
                    sb.Append("  if [ \"$PORT_CHK\" = 0 ]; then echo '端口 ").Append(openBoxPort).Append(": [未知] 未找到 ss/netstat'; elif [ \"$PORT_USED\" = 1 ]; then echo '端口 ").Append(openBoxPort).Append(": [冲突] 已被其他程序占用，请更换面板端口'; else echo '端口 ").Append(openBoxPort).Append(": [空闲] 可用于安装'; fi\n");
                    sb.Append("fi\n");
                }
                else
                {
                    sb.Append(QkaAutomationScripts.BuildInstallOpenBoxScript(openBoxPort, "https://raw.githubusercontent.com/liandu2024/Open-Box/main/scripts/install.sh"));
                }
            }
            if (openClash)
            {
                if (dryRun)
                {
                    sb.Append("echo ''\n");
                    sb.Append("echo '=== OpenClash 环境预检 ==='\n");
                    sb.Append("OC_ARCH=$(uname -m 2>/dev/null || echo unknown)\n");
                    sb.Append("FW='未知'; (pkg_installed firewall4 || command -v fw4 >/dev/null 2>&1) && FW='fw4/nftables' || { command -v iptables >/dev/null 2>&1 && FW='fw3/iptables'; }\n");
                    sb.Append("DM='未安装'; if pkg_installed dnsmasq-full; then DM='dnsmasq-full（已装）'; elif command -v dnsmasq >/dev/null 2>&1; then _dm_opts=$(dnsmasq --version 2>/dev/null | grep '^Compile time options:' || true); if echo \"$_dm_opts\" | grep -qE '(^|[[:space:]])(nftset|ipset)([[:space:]]|$)'; then DM='dnsmasq（已编译 nftset/ipset，未装 dnsmasq-full 包）'; else DM='dnsmasq 精简版（不含 ipset/nftset，需替换为 dnsmasq-full）'; fi; fi\n");
                    sb.Append("echo \"架构: $OC_ARCH  防火墙: $FW  可用空间: $(fmt_kb \"${FREE_KB:-0}\")\"\n");
                    sb.Append("echo \"DNS 组件: $DM\"\n");
                    sb.Append("[ \"${FREE_KB:-0}\" -lt 65536 ] && echo '注意: 可用空间低于 64 MB，建议先扩容'\n");
                    sb.Append("if pkg_installed luci-app-openclash; then echo '安装状态: [已安装] luci-app-openclash'; else echo '安装状态: [未安装] 正式执行时将装依赖并执行 dnsmasq-full 事务替换（带失败回滚）'; fi\n");
                }
                else
                {
                    sb.Append(QkaAutomationScripts.BuildInstallOpenClashScript("https://api.github.com/repos/vernesong/OpenClash/releases/latest"));
                }
            }
            sb.Append("[ \"$HTTP_CHG\" = 1 ] && /etc/init.d/uhttpd restart >/dev/null 2>&1 || true\n");
            sb.Append("[ \"$STAT_CHG\" = 1 ] && [ -x /etc/init.d/luci_statistics ] && /etc/init.d/luci_statistics restart >/dev/null 2>&1 || true\n");
            sb.Append("[ \"$NET_CHG\" = 1 ] && echo '[提示] 网络配置已保存，确认无误后执行: /etc/init.d/network restart 或 reboot'\n");
            sb.Append("echo ''\n");
            sb.Append("echo '=== 完成 ==='\n");
            return sb.ToString();
        }

        private void InitSshWorkspace()
        {
            snippetStore = SshSnippetService.Load();
            sshDeviceStore = SshDeviceService.Load();

            var tabConfig = Window.FindName("SshSubTabConfig") as RadioButton;
            var tabSnippets = Window.FindName("SshSubTabSnippets") as RadioButton;
            var tabPlugins = Window.FindName("SshSubTabPlugins") as RadioButton;
            var configPane = Window.FindName("SshConfigPane") as UIElement;
            var snippetsPane = Window.FindName("SshSnippetsPane") as UIElement;
            var pluginsPane = Window.FindName("PluginsPane") as UIElement;
            if (tabConfig != null && tabSnippets != null && configPane != null && snippetsPane != null)
            {
                tabConfig.Checked += (s, a) =>
                {
                    configPane.Visibility = Visibility.Visible;
                    snippetsPane.Visibility = Visibility.Collapsed;
                    if (pluginsPane != null) pluginsPane.Visibility = Visibility.Collapsed;
                };
                tabSnippets.Checked += (s, a) =>
                {
                    configPane.Visibility = Visibility.Collapsed;
                    snippetsPane.Visibility = Visibility.Visible;
                    if (pluginsPane != null) pluginsPane.Visibility = Visibility.Collapsed;
                    RefreshSnippetFolders(null);
                };
                if (tabPlugins != null && pluginsPane != null)
                {
                    tabPlugins.Checked += (s, a) =>
                    {
                        configPane.Visibility = Visibility.Collapsed;
                        snippetsPane.Visibility = Visibility.Collapsed;
                        pluginsPane.Visibility = Visibility.Visible;
                        SyncSshFieldsFromMain();
                    };
                }
            }

            var deviceList = Window.FindName("SshDeviceList") as ListBox;
            var deviceHost = Window.FindName("SshDeviceListHost") as FrameworkElement;
            if (deviceList != null)
            {
                deviceList.SelectionChanged += (s, a) => SelectActiveSshDevice(deviceList.SelectedItem as SshDeviceItem);
                deviceList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs args)
                {
                    var btn = args.OriginalSource as Button;
                    if (btn == null || btn.Tag == null) return;
                    string id = btn.Tag.ToString();
                    if (sshDeviceStore == null) return;
                    for (int i = 0; i < sshDeviceStore.Devices.Count; i++)
                    {
                        var dev = sshDeviceStore.Devices[i];
                        if (dev.Id == id)
                        {
                            deviceList.SelectedItem = dev;
                            SelectActiveSshDevice(dev);
                            if (dev.IsConnected)
                            {
                                StopTerminalSession(false);
                            }
                            else
                            {
                                LaunchSsh();
                            }
                            args.Handled = true;
                            return;
                        }
                    }
                }));
                deviceList.MouseDoubleClick += (s, a) =>
                {
                    a.Handled = true;
                    DependencyObject src = a.OriginalSource as DependencyObject;
                    ListBoxItem hitItem = null;
                    while (src != null && src != deviceList)
                    {
                        hitItem = src as ListBoxItem;
                        if (hitItem != null) break;
                        src = VisualTreeHelper.GetParent(src);
                    }
                    var d = hitItem != null ? hitItem.DataContext as SshDeviceItem : null;
                    if (d != null)
                    {
                        deviceList.SelectedItem = d;
                        string targetKey = MakeSshSessionKey(d.User, d.Host, d.Port);
                        if (terminalSession != null && terminalSession.IsRunning)
                        {
                            if (!string.IsNullOrEmpty(activeSshSessionKey) && string.Equals(activeSshSessionKey, targetKey, StringComparison.OrdinalIgnoreCase))
                            {
                                StopTerminalSession(false);
                                return;
                            }
                            string curDesc = string.IsNullOrEmpty(activeSshSessionKey) ? "当前 SSH 会话" : activeSshSessionKey;
                            string devLabel = !string.IsNullOrEmpty(d.Name) ? d.Name : d.Host;
                            if (!ShowThemedDialog("已有 SSH 会话正在运行", "当前已有 SSH 会话（" + curDesc + "）正在运行。是否终止并切换到「" + devLabel + "（" + targetKey + "）」？", "切换连接", "取消", false))
                                return;
                            StopTerminalSession(true);
                        }
                        SelectActiveSshDevice(d);
                        LaunchSsh();
                    }
                    else
                    {
                        OpenAddOrEditSshDevice(null);
                    }
                };
            }
            if (deviceHost != null)
            {
                deviceHost.MouseLeftButtonDown += (s, a) =>
                {
                    if (a.ClickCount == 2 && !a.Handled && a.OriginalSource == deviceHost)
                    {
                        a.Handled = true;
                        OpenAddOrEditSshDevice(null);
                    }
                };
            }

            var addBtnDev = Window.FindName("SshAddDeviceBtn") as Button;
            if (addBtnDev != null) addBtnDev.Click += (s, a) => OpenAddOrEditSshDevice(null);
            var emptyAddBtn = Window.FindName("SshEmptyAddBtn") as Button;
            if (emptyAddBtn != null) emptyAddBtn.Click += (s, a) => OpenAddOrEditSshDevice(null);
            var editBtnDev = Window.FindName("SshEditDeviceBtn") as Button;
            if (editBtnDev != null) editBtnDev.Click += (s, a) => { if (activeSshDevice != null) OpenAddOrEditSshDevice(activeSshDevice); };
            var editActiveBtn = Window.FindName("SshEditActiveDeviceBtn") as Button;
            if (editActiveBtn != null) editActiveBtn.Click += (s, a) => { if (activeSshDevice != null) OpenAddOrEditSshDevice(activeSshDevice); };
            var delBtnDev = Window.FindName("SshDeleteDeviceBtn") as Button;
            if (delBtnDev != null) delBtnDev.Click += (s, a) => DeleteActiveSshDevice();
            var openInitBtn = Window.FindName("SshOpenInitFromPaneBtn") as Button;
            if (openInitBtn != null) openInitBtn.Click += (s, a) => ShowSshInitScriptDialog();
            var termInitBtn = Window.FindName("TerminalInitScriptButton") as Button;
            if (termInitBtn != null) termInitBtn.Click += (s, a) => ShowSshInitScriptDialog();

            var menuConnect = Window.FindName("SshMenuConnect") as MenuItem;
            if (menuConnect != null) menuConnect.Click += (s, a) =>
            {
                if (activeSshDevice == null) return;
                if (activeSshDevice.IsConnected) StopTerminalSession(false);
                else LaunchSsh();
            };
            var menuEdit = Window.FindName("SshMenuEdit") as MenuItem;
            if (menuEdit != null) menuEdit.Click += (s, a) => { if (activeSshDevice != null) OpenAddOrEditSshDevice(activeSshDevice); };
            var menuCopyIp = Window.FindName("SshMenuCopyIp") as MenuItem;
            if (menuCopyIp != null) menuCopyIp.Click += (s, a) =>
            {
                if (activeSshDevice != null && !string.IsNullOrEmpty(activeSshDevice.Host))
                {
                    Clipboard.SetText(activeSshDevice.Host);
                    SetFeedback("SshFeedback", "已复制 IP：" + activeSshDevice.Host, "Success");
                }
            };
            var menuDel = Window.FindName("SshMenuDelete") as MenuItem;
            if (menuDel != null) menuDel.Click += (s, a) => DeleteActiveSshDevice();
            var menuAdd = Window.FindName("SshMenuAdd") as MenuItem;
            if (menuAdd != null) menuAdd.Click += (s, a) => OpenAddOrEditSshDevice(null);
            var menuSep = Window.FindName("SshMenuSep") as Separator;
            if (deviceList != null)
            {
                deviceList.ContextMenuOpening += (s, a) =>
                {
                    DependencyObject src = a.OriginalSource as DependencyObject;
                    ListBoxItem hitItem = null;
                    while (src != null && src != deviceList)
                    {
                        hitItem = src as ListBoxItem;
                        if (hitItem != null) break;
                        src = VisualTreeHelper.GetParent(src);
                    }
                    var hitDev = hitItem != null ? hitItem.DataContext as SshDeviceItem : null;
                    bool onCard = hitDev != null;
                    if (onCard)
                    {
                        deviceList.SelectedItem = hitDev;
                        SelectActiveSshDevice(hitDev);
                    }
                    Visibility cardVis = onCard ? Visibility.Visible : Visibility.Collapsed;
                    Visibility blankVis = onCard ? Visibility.Collapsed : Visibility.Visible;
                    if (menuConnect != null)
                    {
                        menuConnect.Visibility = cardVis;
                        menuConnect.Header = (onCard && hitDev.IsConnected) ? "断开连接" : "连接";
                    }
                    if (menuEdit != null) menuEdit.Visibility = cardVis;
                    if (menuCopyIp != null)
                    {
                        menuCopyIp.Visibility = cardVis;
                        menuCopyIp.IsEnabled = onCard && !string.IsNullOrEmpty(hitDev.Host);
                    }
                    if (menuSep != null) menuSep.Visibility = cardVis;
                    if (menuDel != null) menuDel.Visibility = cardVis;
                    if (menuAdd != null) menuAdd.Visibility = blankVis;
                };
            }

            RefreshSshDeviceList(sshDeviceStore.Devices.Count > 0 ? sshDeviceStore.Devices[0].Id : null);

            var refreshBtn = Window.FindName("SshRefreshInfoButton") as Button;
            if (refreshBtn != null) refreshBtn.Click += async (s, a) => await RefreshSshSysInfoAsync();

            var runInTermBtn = Window.FindName("SshRunProbeInTermButton") as Button;
            if (runInTermBtn != null) runInTermBtn.Click += (s, a) =>
            {
                OpenTerminalDrawer();
                if (terminalSession != null && terminalSession.IsRunning)
                {
                    terminalSession.WriteText(SshSysProbeHelper.ProbeShellCommand + "\r");
                    SetSshSideStatus("已发送至终端", "Accent");
                }
                else
                {
                    var hint = Window.FindName("SshSysInfoHint") as TextBlock;
                    if (hint != null) hint.Text = "当前没有运行中的 SSH 终端，请先点击「打开 SSH 终端」。";
                    SetSshSideStatus("终端未连接", "Muted");
                }
            };

            var folderList = Window.FindName("SnippetFolderList") as ListBox;
            var snippetList = Window.FindName("SnippetList") as ListBox;
            if (folderList != null)
            {
                folderList.SelectionChanged += (s, a) => RefreshSnippetItems(null);
            }
            if (snippetList != null)
            {
                snippetList.MouseDoubleClick += (s, a) => SendSelectedSnippetToTerminal();
            }

            var addFolderBtn = Window.FindName("SnippetAddFolderBtn") as Button;
            if (addFolderBtn != null) addFolderBtn.Click += (s, a) =>
            {
                string name = ShowSingleLineInputDialog("新建文件夹", "请输入文件夹名称：", "");
                if (string.IsNullOrEmpty(name)) return;
                var folder = new SshSnippetFolder { Id = Guid.NewGuid().ToString("N"), Name = name };
                snippetStore.Folders.Add(folder);
                SaveSnippetsSafe();
                RefreshSnippetFolders(folder.Id);
            };

            var renameFolderBtn = Window.FindName("SnippetRenameFolderBtn") as Button;
            if (renameFolderBtn != null) renameFolderBtn.Click += (s, a) =>
            {
                var folder = SelectedSnippetFolder();
                if (folder == null) return;
                string name = ShowSingleLineInputDialog("重命名文件夹", "请输入新的文件夹名称：", folder.Name);
                if (string.IsNullOrEmpty(name)) return;
                folder.Name = name;
                SaveSnippetsSafe();
                RefreshSnippetFolders(folder.Id);
            };

            var delFolderBtn = Window.FindName("SnippetDelFolderBtn") as Button;
            if (delFolderBtn != null) delFolderBtn.Click += (s, a) =>
            {
                var folder = SelectedSnippetFolder();
                if (folder == null) return;
                if (snippetStore.Folders.Count <= 1)
                {
                    ShowThemedDialog("提示", "至少保留一个命令收藏夹。", "知道了", null, false);
                    return;
                }
                if (!ShowThemedDialog("删除文件夹", "确定删除收藏夹「" + folder.Name + "」及其中的 " + folder.Items.Count + " 条命令吗？", "删除", "取消", true))
                    return;
                snippetStore.Folders.Remove(folder);
                SaveSnippetsSafe();
                RefreshSnippetFolders(null);
            };

            var addBtn = Window.FindName("SnippetAddBtn") as Button;
            if (addBtn != null) addBtn.Click += (s, a) =>
            {
                var folder = SelectedSnippetFolder();
                if (folder == null) return;
                string title, cmd;
                if (!ShowSnippetItemDialog("添加命令", "", "", out title, out cmd)) return;
                var item = new SshSnippetItem { Id = Guid.NewGuid().ToString("N"), Title = title, Command = cmd };
                folder.Items.Add(item);
                SaveSnippetsSafe();
                RefreshSnippetItems(item.Id);
            };

            var editBtn = Window.FindName("SnippetEditBtn") as Button;
            if (editBtn != null) editBtn.Click += (s, a) =>
            {
                var folder = SelectedSnippetFolder();
                var item = SelectedSnippetItem();
                if (folder == null || item == null) return;
                string title, cmd;
                if (!ShowSnippetItemDialog("编辑命令", item.Title, item.Command, out title, out cmd)) return;
                item.Title = title;
                item.Command = cmd;
                SaveSnippetsSafe();
                RefreshSnippetItems(item.Id);
            };

            var delBtn = Window.FindName("SnippetDelBtn") as Button;
            if (delBtn != null) delBtn.Click += (s, a) =>
            {
                var folder = SelectedSnippetFolder();
                var item = SelectedSnippetItem();
                if (folder == null || item == null) return;
                if (!ShowThemedDialog("删除命令", "确定删除命令「" + item.Title + "」吗？", "删除", "取消", true))
                    return;
                folder.Items.Remove(item);
                SaveSnippetsSafe();
                RefreshSnippetItems(null);
            };

            var sendBtn = Window.FindName("SnippetSendBtn") as Button;
            if (sendBtn != null) sendBtn.Click += (s, a) => SendSelectedSnippetToTerminal();

            var importBtn = Window.FindName("SnippetImportBtn") as Button;
            if (importBtn != null) importBtn.Click += (s, a) =>
            {
                var ofd = new OpenFileDialog { Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*", Title = "导入命令收藏" };
                if (ofd.ShowDialog(Window) != true) return;
                try
                {
                    var imported = SshSnippetService.ImportFromFile(ofd.FileName);
                    snippetStore = imported;
                    SaveSnippetsSafe();
                    RefreshSnippetFolders(null);
                    ShowThemedDialog("导入成功", "已导入 " + imported.Folders.Count + " 个收藏夹。", "知道了", null, false);
                }
                catch (Exception ex)
                {
                    ShowThemedDialog("导入失败", ex.Message, "知道了", null, true);
                }
            };

            var exportBtn = Window.FindName("SnippetExportBtn") as Button;
            if (exportBtn != null) exportBtn.Click += (s, a) =>
            {
                var sfd = new SaveFileDialog { Filter = "JSON 文件 (*.json)|*.json", FileName = "luzhou-ssh-snippets.json", Title = "导出命令收藏" };
                if (sfd.ShowDialog(Window) != true) return;
                try
                {
                    SshSnippetService.ExportToFile(snippetStore, sfd.FileName);
                    ShowThemedDialog("导出成功", "命令收藏已保存至：" + sfd.FileName, "知道了", null, false);
                }
                catch (Exception ex)
                {
                    ShowThemedDialog("导出失败", ex.Message, "知道了", null, true);
                }
            };

            RefreshSnippetFolders(null);
        }

        private void SetSshSideStatus(string text, string brushKey)
        {
            var dot = Window.FindName("SshSideStatusDot") as Ellipse;
            var lbl = Window.FindName("SshSideStatusText") as TextBlock;
            if (dot != null) dot.SetResourceReference(Shape.FillProperty, brushKey);
            if (lbl != null)
            {
                lbl.Text = text;
                lbl.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            }
        }

        private async Task RefreshSshSysInfoAsync()
        {
            await RefreshSshSysInfoAsync(false);
        }

        private async Task RefreshSshSysInfoAsync(bool silentIfNeedsAuth)
        {
            if (sshSysInfoProbing) return;
            if (!silentIfNeedsAuth && (terminalSession == null || !terminalSession.IsRunning))
            {
                SetSshSideStatus("未连接", "Muted");
                var discHint = Window.FindName("SshSysInfoHint") as TextBlock;
                if (discHint != null) discHint.Text = "当前未连接设备，请先在左侧点击「连接」后再刷新。";
                return;
            }
            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            int port;
            if (!IsSafeSshHost(host) || !IsSafeSshUser(user) || !Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out port) || port < 1 || port > 65535)
            {
                if (!silentIfNeedsAuth)
                {
                    var hint = Window.FindName("SshSysInfoHint") as TextBlock;
                    if (hint != null) hint.Text = "请先在右侧填写有效的 SSH 主机、端口与用户名。";
                    SetSshSideStatus("参数无效", "Error");
                }
                return;
            }
            string keyPath = (activeSshDevice != null) ? activeSshDevice.PrivateKeyPath : null;
            sshSysInfoProbing = true;
            var btn = Window.FindName("SshRefreshInfoButton") as Button;
            if (btn != null) btn.IsEnabled = false;
            SetSshSideStatus("采集中…", "Accent");
            try
            {
                SshSysSnapshot snap = await Task.Run(delegate { return SshSysProbeHelper.ProbeBatchMode(host, port, user, keyPath); });
                if (snap != null && !snap.Ok && snap.NeedsAuth && terminalSession != null && terminalSession.IsRunning)
                {
                    string targetKey = MakeSshSessionKey(user, host, port);
                    if (string.IsNullOrEmpty(activeSshSessionKey) || string.Equals(activeSshSessionKey, targetKey, StringComparison.OrdinalIgnoreCase))
                    {
                        StartActiveSessionSysInfoCapture();
                        return;
                    }
                }
                if (snap != null && !snap.Ok && snap.NeedsAuth && silentIfNeedsAuth)
                {
                    SetSshSideStatus("已连接", "Success");
                    var hint = Window.FindName("SshSysInfoHint") as TextBlock;
                    if (hint != null) hint.Text = "已登录终端；未配置免密公钥，点「刷新」采样。";
                    return;
                }
                ApplySshSysSnapshot(snap);
            }
            finally
            {
                sshSysInfoProbing = false;
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private void StartActiveSessionSysInfoCapture()
        {
            if (terminalSession == null || !terminalSession.IsRunning) return;
            sshSysInfoCaptureBuffer.Length = 0;
            sshSysInfoCaptureActive = true;
            SetSshSideStatus("会话采样中…", "Accent");
            var hint = Window.FindName("SshSysInfoHint") as TextBlock;
            if (hint != null) hint.Text = "正在通过当前已登录 SSH 会话采集系统指标（无需免密公钥）…";
            string cmd = "echo __RFI_SYS_BEGIN__; " + SshSysProbeHelper.ProbeShellCommand + "; echo __RFI_SYS_END__\r";
            terminalSession.WriteText(cmd);
        }

        private void TryConsumeSysInfoCaptureChunk(string rawChunk)
        {
            if (!sshSysInfoCaptureActive || string.IsNullOrEmpty(rawChunk)) return;
            sshSysInfoCaptureBuffer.Append(rawChunk);
            if (sshSysInfoCaptureBuffer.Length > 16384)
            {
                sshSysInfoCaptureActive = false;
                sshSysInfoCaptureBuffer.Length = 0;
                return;
            }
            string buf = sshSysInfoCaptureBuffer.ToString();
            int startIdx = buf.LastIndexOf("__RFI_SYS_BEGIN__", StringComparison.Ordinal);
            if (startIdx < 0) return;
            int contentStart = startIdx + "__RFI_SYS_BEGIN__".Length;
            int endIdx = buf.IndexOf("__RFI_SYS_END__", contentStart, StringComparison.Ordinal);
            if (endIdx < 0) return;
            string payload = buf.Substring(contentStart, endIdx - contentStart);
            // Skip echoed command line if it contains the literal marker
            if (payload.IndexOf("ProbeShellCommand", StringComparison.Ordinal) >= 0 || payload.IndexOf("cat /proc/uptime", StringComparison.Ordinal) >= 0)
                return;
            sshSysInfoCaptureActive = false;
            sshSysInfoCaptureBuffer.Length = 0;
            SshSysSnapshot snap = SshSysProbeHelper.ParseSnapshot(payload);
            ApplySshSysSnapshot(snap);
            if (snap != null && snap.Ok)
            {
                var hint = Window.FindName("SshSysInfoHint") as TextBlock;
                if (hint != null) hint.Text = "已通过当前 SSH 会话实时采样于 " + DateTime.Now.ToString("HH:mm:ss");
            }
        }

        private void TryConsumePluginProbeCaptureChunk(string rawChunk)
        {
            if (!pluginProbeCaptureActive || string.IsNullOrEmpty(rawChunk)) return;
            pluginProbeCaptureBuffer.Append(rawChunk);
            if (pluginProbeCaptureBuffer.Length > 32768)
            {
                pluginProbeCaptureActive = false;
                pluginProbeCaptureTarget = null;
                pluginProbeNeedsSysInfoAfter = false;
                pluginProbeCaptureBuffer.Length = 0;
                return;
            }
            string raw = pluginProbeCaptureBuffer.ToString();
            const string beginMarker = "=== 路由器环境探测结果";
            const string endMarker = "===================================================";
            int rawBeginIdx = raw.IndexOf(beginMarker, StringComparison.Ordinal);
            if (rawBeginIdx < 0) return;
            int rawEndIdx = raw.IndexOf(endMarker, rawBeginIdx + beginMarker.Length, StringComparison.Ordinal);
            if (rawEndIdx < 0) return;

            string cleaned = System.Text.RegularExpressions.Regex.Replace(raw, @"\x1b\[[0-9;?]*[A-Za-z]", "");
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", "");
            cleaned = cleaned.Replace("\r\n", "\n").Replace("\r", "\n");

            int beginIdx = cleaned.LastIndexOf(beginMarker, StringComparison.Ordinal);
            if (beginIdx < 0) return;
            int lineEndIdx = cleaned.IndexOf('\n', beginIdx);
            int contentStart = lineEndIdx >= 0 ? (lineEndIdx + 1) : (beginIdx + beginMarker.Length);
            int endIdx = cleaned.IndexOf(endMarker, contentStart, StringComparison.Ordinal);
            if (endIdx < 0) return;

            string body = cleaned.Substring(contentStart, endIdx - contentStart);
            string[] lines = body.Split('\n');
            var outSb = new System.Text.StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd();
                if (line.Length == 0 && outSb.Length == 0) continue;
                outSb.AppendLine(line);
            }
            string reportText = outSb.ToString().TrimEnd('\r', '\n');
            if (reportText.Length == 0) return;

            string target = pluginProbeCaptureTarget;
            bool needsSysInfoAfter = pluginProbeNeedsSysInfoAfter;
            pluginProbeCaptureActive = false;
            pluginProbeCaptureTarget = null;
            pluginProbeNeedsSysInfoAfter = false;
            pluginProbeCaptureBuffer.Length = 0;

            SetFeedback("PluginFeedback",
                string.IsNullOrEmpty(target)
                    ? "环境探测完成，已弹出结果。"
                    : "环境探测完成（" + target + "），已弹出结果。",
                "Success");

            if (needsSysInfoAfter && terminalSession != null && terminalSession.IsRunning)
            {
                sshSysInfoAutoCapturedForSession = true;
                var ignoredTask = RefreshSshSysInfoAsync(true);
            }

            ShowProbeResultDialog(target, reportText);
        }

        private void PromptExpandRebootAndWait()
        {
            if (rfiRebootPolling) return;
            string host = Get<TextBox>("SshHost").Text.Trim();
            string user = Get<TextBox>("SshUser").Text.Trim();
            int port = 22;
            Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out port);
            if (!IsSafeSshHost(host) || port < 1 || port > 65535) return;
            string targetKey = MakeSshSessionKey(user, host, port);

            bool rebootNow = ShowThemedDialog(
                "扩容阶段一已完成",
                "分区表已扩展并写入开机续跑脚本 /etc/uci-defaults/99-rfi-resize。\n\n是否立即发送 reboot 重启路由器，并在 SSH 端口恢复后自动提示重连？",
                "立即重启并等待恢复",
                "稍后手动重启",
                false);
            if (!rebootNow) return;

            bool matchesActive = terminalSession != null && terminalSession.IsRunning
                && !string.IsNullOrEmpty(activeSshSessionKey)
                && string.Equals(activeSshSessionKey, targetKey, StringComparison.OrdinalIgnoreCase);
            if (!matchesActive)
            {
                AppendTerminalSystemLine("[WARN] 当前活动会话与目标设备 (" + targetKey + ") 不匹配，未发送 reboot。", "Error");
                return;
            }
            terminalSession.WriteText("sync; reboot &\r");
            rfiRebootPolling = true;
            AppendTerminalSystemLine("[自动扩容] 已发送 reboot，5 秒后开始轮询 " + host + ":" + port + " 恢复…", "Muted");
            Task.Run(delegate
            {
                System.Threading.Thread.Sleep(5000);
                bool back = QkaAutomationScripts.WaitForTcpPort(
                    host,
                    port,
                    180,
                    delegate(string msg)
                    {
                        if (Window != null && Window.IsLoaded)
                            Window.Dispatcher.BeginInvoke(new Action(delegate { AppendTerminalSystemLine(msg, "Muted"); }));
                    },
                    delegate { return !rfiRebootPolling; });
                if (back)
                {
                    System.Threading.Thread.Sleep(6000);
                }
                if (Window == null || !Window.IsLoaded) { rfiRebootPolling = false; return; }
                Window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    rfiRebootPolling = false;
                    if (!Window.IsLoaded) return;
                    if (back)
                    {
                        string curHost = Get<TextBox>("SshHost").Text.Trim();
                        string curUser = Get<TextBox>("SshUser").Text.Trim();
                        int curPort = 22;
                        Int32.TryParse(Get<TextBox>("SshPort").Text.Trim(), out curPort);
                        string curKey = MakeSshSessionKey(curUser, curHost, curPort);
                        if (!string.Equals(curKey, targetKey, StringComparison.OrdinalIgnoreCase))
                        {
                            AppendTerminalSystemLine("[OK] " + targetKey + " 已重启恢复（当前已切换到 " + curKey + "，未自动重连）。", "Success");
                            return;
                        }
                        AppendTerminalSystemLine("[OK] 路由器已重启恢复并就绪，正在尝试自动重连以确认扩容结果。", "Success");
                        LaunchSsh();
                    }
                    else
                    {
                        AppendTerminalSystemLine("[WARN] 未在 180 秒内检测到路由器恢复，请确认网络或手动点击「连接」。", "Error");
                    }
                }));
            });
        }

        private void ApplySshSysSnapshot(SshSysSnapshot snap)
        {
            var hint = Window.FindName("SshSysInfoHint") as TextBlock;
            if (snap == null || !snap.Ok)
            {
                string err = (snap != null && !string.IsNullOrEmpty(snap.ErrorText)) ? snap.ErrorText : "采集失败";
                SetSshSideStatus(snap != null && snap.NeedsAuth ? "需免密公钥" : "未连接", "Error");
                if (hint != null) hint.Text = err;
                return;
            }
            SetSshSideStatus("已采样", "Success");
            if (terminalSession != null && terminalSession.IsRunning)
            {
                Get<Ellipse>("TerminalStatusDot").SetResourceReference(Shape.FillProperty, "Success");
                SetTerminalConnState("已连接", "Success");
            }
            var sshFb = Label("SshFeedback");
            if (sshFb != null && !string.IsNullOrEmpty(sshFb.Text) && sshFb.Text.StartsWith("正在连接", StringComparison.Ordinal))
                SetFeedback("SshFeedback", "已连接 " + (string.IsNullOrEmpty(activeSshSessionKey) ? "" : activeSshSessionKey), "Success");
            var uptime = Window.FindName("SshUptimeText") as TextBlock;
            var load = Window.FindName("SshLoadText") as TextBlock;
            var cpuBar = Window.FindName("SshCpuBar") as ProgressBar;
            var cpuTxt = Window.FindName("SshCpuText") as TextBlock;
            var memBar = Window.FindName("SshMemBar") as ProgressBar;
            var memTxt = Window.FindName("SshMemText") as TextBlock;
            var swapBar = Window.FindName("SshSwapBar") as ProgressBar;
            var swapTxt = Window.FindName("SshSwapText") as TextBlock;

            if (uptime != null) uptime.Text = snap.UptimeText ?? "—";
            if (load != null) load.Text = snap.LoadText ?? "—";
            if (cpuBar != null) cpuBar.Value = snap.CpuPercent;
            if (cpuTxt != null) cpuTxt.Text = snap.CpuPercent + "%";
            if (memBar != null)
            {
                memBar.Maximum = snap.MemTotalMb > 0 ? snap.MemTotalMb : 100;
                memBar.Value = snap.MemUsedMb;
            }
            if (memTxt != null)
            {
                if (snap.MemTotalMb > 0)
                {
                    double usedG = snap.MemUsedMb / 1024.0;
                    double totalG = snap.MemTotalMb / 1024.0;
                    int memPct = (int)Math.Round(snap.MemUsedMb * 100.0 / snap.MemTotalMb);
                    memTxt.Text = usedG.ToString("0.0") + " / " + totalG.ToString("0.0") + " G (" + memPct + "%)";
                }
                else
                {
                    memTxt.Text = "—";
                }
            }
            if (swapBar != null)
            {
                swapBar.Maximum = snap.SwapTotalMb > 0 ? snap.SwapTotalMb : 100;
                swapBar.Value = snap.SwapUsedMb;
            }
            if (swapTxt != null)
            {
                if (snap.SwapTotalMb > 0)
                {
                    double sUsedG = snap.SwapUsedMb / 1024.0;
                    double sTotalG = snap.SwapTotalMb / 1024.0;
                    int sPct = (int)Math.Round(snap.SwapUsedMb * 100.0 / snap.SwapTotalMb);
                    swapTxt.Text = sUsedG.ToString("0.0") + " / " + sTotalG.ToString("0.0") + " G (" + sPct + "%)";
                }
                else
                {
                    swapTxt.Text = "未启用";
                }
            }
            if (hint != null) hint.Text = "已通过免密 SSH（BatchMode）采样于 " + DateTime.Now.ToString("HH:mm:ss");
        }

        private void ResetSshSysInfoPanel(string statusText, string hintText)
        {
            SetSshSideStatus(string.IsNullOrEmpty(statusText) ? "未连接" : statusText, "Muted");
            var uptime = Window.FindName("SshUptimeText") as TextBlock;
            var load = Window.FindName("SshLoadText") as TextBlock;
            var cpuBar = Window.FindName("SshCpuBar") as ProgressBar;
            var cpuTxt = Window.FindName("SshCpuText") as TextBlock;
            var memBar = Window.FindName("SshMemBar") as ProgressBar;
            var memTxt = Window.FindName("SshMemText") as TextBlock;
            var swapBar = Window.FindName("SshSwapBar") as ProgressBar;
            var swapTxt = Window.FindName("SshSwapText") as TextBlock;
            var hint = Window.FindName("SshSysInfoHint") as TextBlock;

            if (uptime != null) uptime.Text = "—";
            if (load != null) load.Text = "—";
            if (cpuBar != null) cpuBar.Value = 0;
            if (cpuTxt != null) cpuTxt.Text = "—";
            if (memBar != null) { memBar.Maximum = 100; memBar.Value = 0; }
            if (memTxt != null) memTxt.Text = "—";
            if (swapBar != null) { swapBar.Maximum = 100; swapBar.Value = 0; }
            if (swapTxt != null) swapTxt.Text = "未启用";
            if (hint != null) hint.Text = string.IsNullOrEmpty(hintText) ? "会话已断开；重新连接后自动刷新。" : hintText;
        }

        private SshSnippetFolder SelectedSnippetFolder()
        {
            var list = Window.FindName("SnippetFolderList") as ListBox;
            return list != null ? list.SelectedItem as SshSnippetFolder : null;
        }

        private SshSnippetItem SelectedSnippetItem()
        {
            var list = Window.FindName("SnippetList") as ListBox;
            return list != null ? list.SelectedItem as SshSnippetItem : null;
        }

        private void SaveSnippetsSafe()
        {
            try { SshSnippetService.Save(snippetStore); }
            catch (Exception ex) { ShowThemedDialog("保存失败", ex.Message, "知道了", null, true); }
        }

        private void RefreshSnippetFolders(string selectFolderId)
        {
            var list = Window.FindName("SnippetFolderList") as ListBox;
            if (list == null || snippetStore == null) return;
            list.ItemsSource = null;
            list.ItemsSource = snippetStore.Folders;
            if (snippetStore.Folders.Count > 0)
            {
                int idx = 0;
                if (!string.IsNullOrEmpty(selectFolderId))
                {
                    for (int i = 0; i < snippetStore.Folders.Count; i++)
                    {
                        if (snippetStore.Folders[i].Id == selectFolderId) { idx = i; break; }
                    }
                }
                list.SelectedIndex = idx;
            }
            RefreshSnippetItems(null);
        }

        private void RefreshSnippetItems(string selectItemId)
        {
            var list = Window.FindName("SnippetList") as ListBox;
            if (list == null) return;
            var folder = SelectedSnippetFolder();
            list.ItemsSource = null;
            if (folder == null) return;
            list.ItemsSource = folder.Items;
            if (folder.Items.Count > 0)
            {
                int idx = 0;
                if (!string.IsNullOrEmpty(selectItemId))
                {
                    for (int i = 0; i < folder.Items.Count; i++)
                    {
                        if (folder.Items[i].Id == selectItemId) { idx = i; break; }
                    }
                }
                list.SelectedIndex = idx;
            }
        }

        private void SendSelectedSnippetToTerminal()
        {
            var item = SelectedSnippetItem();
            if (item == null || string.IsNullOrEmpty(item.Command)) return;
            FillTerminalCommand(item.Command);
        }

        private void FillTerminalCommand(string command)
        {
            OpenTerminalDrawer();
            if (terminalPasswordMode) SetTerminalPasswordMode(false, false, false);
            var inputBox = Window.FindName("TerminalInputBox") as TextBox;
            if (inputBox != null)
            {
                inputBox.Text = command;
                inputBox.CaretIndex = inputBox.Text.Length;
                inputBox.Focus();
            }
            UpdateTerminalInputHints();
        }

        private void RebuildTerminalQuickCmdMenu()
        {
            var panel = Window.FindName("TerminalQuickCmdPanel") as StackPanel;
            var popup = Window.FindName("TerminalQuickCmdPopup") as Popup;
            if (panel == null || popup == null) return;
            panel.Children.Clear();

            Action<string, string> addSectionHeader = delegate(string label, string key)
            {
                var tb = new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 6, 8, 3) };
                tb.SetResourceReference(TextBlock.ForegroundProperty, key);
                panel.Children.Add(tb);
            };

            Action<string, string> addCmdButton = delegate(string title, string cmd)
            {
                var btn = new Button
                {
                    Content = title,
                    ToolTip = cmd,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(8, 5, 8, 5),
                    MinHeight = 28,
                    FontSize = 12.5,
                    Margin = new Thickness(0, 1, 0, 1)
                };
                btn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
                btn.Click += (s, a) => { popup.IsOpen = false; FillTerminalCommand(cmd); };
                panel.Children.Add(btn);
            };

            if (snippetStore != null)
            {
                for (int i = 0; i < snippetStore.Folders.Count; i++)
                {
                    var f = snippetStore.Folders[i];
                    if (f.Items == null || f.Items.Count == 0) continue;
                    addSectionHeader(f.Name, "Muted");
                    for (int j = 0; j < f.Items.Count; j++)
                    {
                        addCmdButton(f.Items[j].Title, f.Items[j].Command);
                    }
                }
            }

            var saveBtn = new Button
            {
                Content = "+ 收藏当前命令…",
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 5, 8, 5),
                MinHeight = 28,
                FontSize = 12.5,
                Margin = new Thickness(0, 6, 0, 1)
            };
            saveBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            saveBtn.SetResourceReference(Control.ForegroundProperty, "Accent");
            saveBtn.Click += (s, a) =>
            {
                popup.IsOpen = false;
                var inputBox = Window.FindName("TerminalInputBox") as TextBox;
                string current = inputBox != null ? inputBox.Text.Trim() : "";
                if (snippetStore == null || snippetStore.Folders.Count == 0) return;
                string title, cmd;
                if (!ShowSnippetItemDialog("收藏命令", "", current, out title, out cmd)) return;
                var folder = SelectedSnippetFolder() ?? snippetStore.Folders[0];
                folder.Items.Add(new SshSnippetItem { Id = Guid.NewGuid().ToString("N"), Title = title, Command = cmd });
                SaveSnippetsSafe();
                RefreshSnippetItems(null);
            };
            panel.Children.Add(saveBtn);
        }

        private string ShowSingleLineInputDialog(string dialogTitle, string promptText, string defaultValue)
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = dialogTitle,
                Width = 380,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };
            var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(20, 16, 20, 16) };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "SelectedStroke");
            var sp = new StackPanel();
            var title = new TextBlock { Text = dialogTitle, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            sp.Children.Add(title);
            var lbl = new TextBlock { Text = promptText, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 6) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(lbl);
            var tb = new TextBox { Text = defaultValue ?? "", Height = 32, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 0, 14) };
            tb.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            sp.Children.Add(tb);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "取消", MinWidth = 72, MinHeight = 32, Margin = new Thickness(0, 0, 8, 0) };
            cancelBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            var okBtn = new Button { Content = "确定", MinWidth = 76, MinHeight = 32 };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            string result = null;
            cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
            okBtn.Click += (s, a) => { result = tb.Text.Trim(); dlg.DialogResult = true; dlg.Close(); };
            row.Children.Add(cancelBtn);
            row.Children.Add(okBtn);
            sp.Children.Add(row);
            card.Child = sp;
            dlg.Content = card;
            dlg.Loaded += (s, a) => { tb.Focus(); tb.SelectAll(); };
            return dlg.ShowDialog() == true && !string.IsNullOrEmpty(result) ? result : null;
        }

        private bool ShowSnippetItemDialog(string dialogTitle, string defaultTitle, string defaultCmd, out string titleOut, out string cmdOut)
        {
            titleOut = null;
            cmdOut = null;
            var dlg = new Window
            {
                Owner = Window,
                Title = dialogTitle,
                Width = 460,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };
            var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(20, 16, 20, 16) };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "SelectedStroke");
            var sp = new StackPanel();
            var title = new TextBlock { Text = dialogTitle, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            sp.Children.Add(title);
            var l1 = new TextBlock { Text = "标题", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            l1.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(l1);
            var tbTitle = new TextBox { Text = defaultTitle ?? "", Height = 32, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 0, 10) };
            tbTitle.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            sp.Children.Add(tbTitle);
            var l2 = new TextBlock { Text = "命令（支持多行）", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            l2.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(l2);
            var tbCmd = new TextBox { Text = defaultCmd ?? "", MinHeight = 76, MaxHeight = 160, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8, 6, 8, 6), FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"), Margin = new Thickness(0, 0, 0, 10) };
            tbCmd.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            sp.Children.Add(tbCmd);
            var err = new TextBlock { FontSize = 12, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
            err.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            sp.Children.Add(err);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "取消", MinWidth = 72, MinHeight = 32, Margin = new Thickness(0, 0, 8, 0) };
            cancelBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            var okBtn = new Button { Content = "保存", MinWidth = 76, MinHeight = 32 };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            string resTitle = null, resCmd = null;
            cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
            okBtn.Click += (s, a) =>
            {
                string t = tbTitle.Text.Trim();
                string c = tbCmd.Text.Trim();
                if (string.IsNullOrEmpty(c))
                {
                    err.Text = "命令内容不能为空。";
                    err.Visibility = Visibility.Visible;
                    return;
                }
                resTitle = string.IsNullOrEmpty(t) ? (c.Length > 24 ? c.Substring(0, 24) : c) : t;
                resCmd = c;
                dlg.DialogResult = true;
                dlg.Close();
            };
            row.Children.Add(cancelBtn);
            row.Children.Add(okBtn);
            sp.Children.Add(row);
            card.Child = sp;
            dlg.Content = card;
            dlg.Loaded += (s, a) => { if (string.IsNullOrEmpty(tbTitle.Text)) tbTitle.Focus(); else tbCmd.Focus(); };
            if (dlg.ShowDialog() == true && resCmd != null)
            {
                titleOut = resTitle;
                cmdOut = resCmd;
                return true;
            }
            return false;
        }

        private void SaveSshDevicesSafe()
        {
            try { SshDeviceService.Save(sshDeviceStore); }
            catch (Exception ex) { ShowThemedDialog("保存失败", ex.Message, "知道了", null, true); }
        }

        private void RefreshSshDeviceList(string selectId)
        {
            var list = Window.FindName("SshDeviceList") as ListBox;
            var emptyHint = Window.FindName("SshDeviceEmptyHint") as UIElement;
            if (list == null || sshDeviceStore == null) return;
            list.ItemsSource = null;
            list.ItemsSource = sshDeviceStore.Devices;
            if (emptyHint != null) emptyHint.Visibility = sshDeviceStore.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (sshDeviceStore.Devices.Count > 0)
            {
                int idx = 0;
                if (!string.IsNullOrEmpty(selectId))
                {
                    for (int i = 0; i < sshDeviceStore.Devices.Count; i++)
                    {
                        if (sshDeviceStore.Devices[i].Id == selectId) { idx = i; break; }
                    }
                }
                list.SelectedIndex = idx;
                SelectActiveSshDevice(sshDeviceStore.Devices[idx]);
            }
            else
            {
                SelectActiveSshDevice(null);
            }
        }

        private void SelectActiveSshDevice(SshDeviceItem dev)
        {
            activeSshDevice = dev;
            var noDev = Window.FindName("SshNoDeviceState") as UIElement;
            var activePanel = Window.FindName("SshActiveDevicePanel") as UIElement;
            var editBtn = Window.FindName("SshEditDeviceBtn") as Button;
            var delBtn = Window.FindName("SshDeleteDeviceBtn") as Button;
            if (editBtn != null) editBtn.IsEnabled = dev != null;
            if (delBtn != null) delBtn.IsEnabled = dev != null;
            if (noDev != null) noDev.Visibility = dev == null ? Visibility.Visible : Visibility.Collapsed;
            if (activePanel != null) activePanel.Visibility = dev != null ? Visibility.Visible : Visibility.Collapsed;
            if (dev == null) return;

            var nameBlock = Window.FindName("SshActiveDeviceName") as TextBlock;
            var epBlock = Window.FindName("SshActiveDeviceEndpoint") as TextBlock;
            if (nameBlock != null) nameBlock.Text = dev.Name;
            if (epBlock != null) epBlock.Text = dev.DisplayEndpoint + (dev.HasSavedPassword ? "  ·  已加密记住密码" : "");

            var hBox = Window.FindName("SshHost") as TextBox;
            var pBox = Window.FindName("SshPort") as TextBox;
            var uBox = Window.FindName("SshUser") as TextBox;
            if (hBox != null) hBox.Text = dev.Host ?? "";
            if (pBox != null) pBox.Text = dev.Port.ToString();
            if (uBox != null) uBox.Text = string.IsNullOrEmpty(dev.User) ? "root" : dev.User;
            SyncSshFieldsFromMain();
        }

        private void OpenAddOrEditSshDevice(SshDeviceItem existing)
        {
            if (isSshDeviceDialogOpen) return;
            SshDeviceItem saved;
            isSshDeviceDialogOpen = true;
            try
            {
                saved = ShowSshDeviceDialog(existing);
            }
            finally
            {
                isSshDeviceDialogOpen = false;
            }
            if (saved == null) return;
            if (existing == null)
            {
                sshDeviceStore.Devices.Add(saved);
            }
            else
            {
                existing.Name = saved.Name;
                existing.Host = saved.Host;
                existing.Port = saved.Port;
                existing.User = saved.User;
                existing.RememberPassword = saved.RememberPassword;
                existing.EncryptedPassword = saved.EncryptedPassword;
                existing.PrivateKeyPath = saved.PrivateKeyPath;
                saved = existing;
            }
            SaveSshDevicesSafe();
            RefreshSshDeviceList(saved.Id);
        }

        private void DeleteActiveSshDevice()
        {
            if (activeSshDevice == null || sshDeviceStore == null) return;
            var d = activeSshDevice;
            if (!ShowThemedDialog("移除 SSH 设备", "确定移除设备「" + d.Name + "」（" + d.Host + "）及已保存的加密密码吗？", "移除设备", "取消", true))
                return;
            sshDeviceStore.Devices.Remove(d);
            SaveSshDevicesSafe();
            RefreshSshDeviceList(sshDeviceStore.Devices.Count > 0 ? sshDeviceStore.Devices[0].Id : null);
        }

        private SshDeviceItem ShowSshDeviceDialog(SshDeviceItem existing)
        {
            bool isEdit = existing != null;
            var dlg = new Window
            {
                Owner = Window,
                Title = isEdit ? "编辑 SSH 设备" : "添加 SSH 设备",
                Width = 430,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };
            var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(22, 18, 22, 18) };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "SelectedStroke");
            var sp = new StackPanel();
            var title = new TextBlock { Text = isEdit ? "编辑 SSH 设备" : "添加 SSH 设备", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            sp.Children.Add(title);

            Func<string, FrameworkElement, TextBlock> addField = delegate(string labelText, FrameworkElement input)
            {
                var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                var lbl = new TextBlock { Text = labelText, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                var hintTb = new TextBlock
                {
                    FontSize = 11.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Visibility = Visibility.Collapsed
                };
                headerRow.Children.Add(lbl);
                headerRow.Children.Add(hintTb);
                sp.Children.Add(headerRow);
                input.Margin = new Thickness(0, 0, 0, 10);
                sp.Children.Add(input);
                return hintTb;
            };

            Action<TextBlock, string, string> setRowHint = delegate(TextBlock tb, string msg, string brushKey)
            {
                if (tb == null) return;
                if (string.IsNullOrEmpty(msg))
                {
                    tb.Text = "";
                    tb.ToolTip = null;
                    tb.Visibility = Visibility.Collapsed;
                }
                else
                {
                    tb.Text = msg;
                    tb.ToolTip = msg;
                    tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
                    tb.Visibility = Visibility.Visible;
                }
            };

            var tbName = new TextBox { Text = isEdit ? (existing.Name ?? "") : "", Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            tbName.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            var namePlaceholder = new TextBlock
            {
                Text = "留空默认使用主机地址",
                FontSize = 12.5,
                Margin = new Thickness(10, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = string.IsNullOrEmpty(tbName.Text) ? Visibility.Visible : Visibility.Collapsed
            };
            namePlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var nameGrid = new Grid();
            nameGrid.Children.Add(tbName);
            nameGrid.Children.Add(namePlaceholder);
            tbName.TextChanged += (s, a) => { namePlaceholder.Visibility = string.IsNullOrEmpty(tbName.Text) ? Visibility.Visible : Visibility.Collapsed; };
            var nameHint = addField("设备名称", nameGrid);

            var tbHost = new TextBox { Text = isEdit ? (existing.Host ?? "") : "", Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            tbHost.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            var hostRow = new Grid();
            hostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(tbHost, 0);
            var hostGwBtn = new Button { Content = "当前网关", Height = 32, MinHeight = 32, Padding = new Thickness(8, 0, 8, 0), FontSize = 12, Margin = new Thickness(6, 0, 0, 0), ToolTip = "填入当前活动网卡的 IPv4 默认网关" };
            hostGwBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            Grid.SetColumn(hostGwBtn, 1);
            hostRow.Children.Add(tbHost);
            hostRow.Children.Add(hostGwBtn);
            var hostHint = addField("主机或 IP 地址", hostRow);
            hostGwBtn.Click += (s, a) =>
            {
                string gw = NetworkGatewayHelper.GetPrimaryIpv4Gateway();
                if (string.IsNullOrEmpty(gw))
                {
                    setRowHint(hostHint, "未检测到活动网关", "Accent");
                    return;
                }
                tbHost.Text = gw;
                tbHost.Focus();
                tbHost.CaretIndex = tbHost.Text.Length;
            };

            var tbUser = new TextBox { Text = isEdit ? (existing.User ?? "root") : "root", Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            tbUser.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            var userPlaceholder = new TextBlock
            {
                Text = "留空默认 root",
                FontSize = 12.5,
                Margin = new Thickness(10, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = string.IsNullOrEmpty(tbUser.Text) ? Visibility.Visible : Visibility.Collapsed
            };
            userPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var userGrid = new Grid();
            userGrid.Children.Add(tbUser);
            userGrid.Children.Add(userPlaceholder);
            tbUser.TextChanged += (s, a) => { userPlaceholder.Visibility = string.IsNullOrEmpty(tbUser.Text) ? Visibility.Visible : Visibility.Collapsed; };
            var userHint = addField("SSH 用户名", userGrid);

            var tbPort = new TextBox { Text = isEdit ? existing.Port.ToString() : "22", MaxLength = 5, Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            tbPort.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            var portHint = addField("端口", tbPort);

            var pwdBorder = new Border { CornerRadius = new CornerRadius(8), Height = 32, MinHeight = 32 };
            pwdBorder.SetResourceReference(Border.BackgroundProperty, "EditorSurface");
            var pwdGrid = new Grid();
            pwdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pwdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var pwdBox = new PasswordBox { Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 4, 4), VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            pwdBox.SetResourceReference(Control.ForegroundProperty, "Ink");
            var pwdVisibleBox = new TextBox { Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 4, 4), VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
            pwdVisibleBox.SetResourceReference(Control.ForegroundProperty, "Ink");
            pwdVisibleBox.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
            pwdVisibleBox.SetResourceReference(TextBoxBase.SelectionBrushProperty, "HoverStroke");
            var pwdHint = new TextBlock
            {
                Text = isEdit && existing.HasSavedPassword ? "已记住，留空保留原密码" : "可选，也可连接时再输入",
                FontSize = 12.5,
                Margin = new Thickness(10, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            pwdHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var pwdToggleBtn = new Button { Content = "显示", FontSize = 12, Padding = new Thickness(8, 2, 8, 2), MinHeight = 24, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            pwdToggleBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            Grid.SetColumn(pwdBox, 0);
            Grid.SetColumn(pwdVisibleBox, 0);
            Grid.SetColumn(pwdHint, 0);
            Grid.SetColumn(pwdToggleBtn, 1);
            pwdGrid.Children.Add(pwdBox);
            pwdGrid.Children.Add(pwdVisibleBox);
            pwdGrid.Children.Add(pwdHint);
            pwdGrid.Children.Add(pwdToggleBtn);
            pwdBorder.Child = pwdGrid;
            bool showingPwd = false;
            bool syncingPwd = false;
            CheckBox chkRemember = null;
            Action updatePwdHint = delegate
            {
                string cur = showingPwd ? pwdVisibleBox.Text : pwdBox.Password;
                pwdHint.Visibility = string.IsNullOrEmpty(cur) ? Visibility.Visible : Visibility.Collapsed;
                if (chkRemember != null)
                {
                    bool canRemember = !string.IsNullOrEmpty(cur) || (isEdit && existing.HasSavedPassword);
                    chkRemember.IsEnabled = canRemember;
                    if (!canRemember) chkRemember.IsChecked = false;
                }
            };
            pwdBox.PasswordChanged += (s, a) =>
            {
                if (syncingPwd) return;
                syncingPwd = true;
                pwdVisibleBox.Text = pwdBox.Password;
                syncingPwd = false;
                updatePwdHint();
            };
            pwdVisibleBox.TextChanged += (s, a) =>
            {
                if (syncingPwd) return;
                syncingPwd = true;
                pwdBox.Password = pwdVisibleBox.Text;
                syncingPwd = false;
                updatePwdHint();
            };
            pwdToggleBtn.Click += (s, a) =>
            {
                showingPwd = !showingPwd;
                if (showingPwd)
                {
                    syncingPwd = true;
                    pwdVisibleBox.Text = pwdBox.Password;
                    syncingPwd = false;
                    pwdBox.Visibility = Visibility.Collapsed;
                    pwdVisibleBox.Visibility = Visibility.Visible;
                    pwdToggleBtn.Content = "隐藏";
                    pwdVisibleBox.Focus();
                    pwdVisibleBox.CaretIndex = pwdVisibleBox.Text.Length;
                }
                else
                {
                    syncingPwd = true;
                    pwdBox.Password = pwdVisibleBox.Text;
                    syncingPwd = false;
                    pwdVisibleBox.Visibility = Visibility.Collapsed;
                    pwdBox.Visibility = Visibility.Visible;
                    pwdToggleBtn.Content = "显示";
                    pwdBox.Focus();
                }
                updatePwdHint();
            };
            addField("登录密码", pwdBorder);

            chkRemember = new CheckBox
            {
                Content = "记住登录密码（使用 Windows DPAPI 当前用户加密保存）",
                IsChecked = isEdit && existing.RememberPassword,
                Margin = new Thickness(0, 0, 0, 10)
            };
            sp.Children.Add(chkRemember);
            updatePwdHint();

            var tbKey = new TextBox { Text = isEdit ? (existing.PrivateKeyPath ?? "") : "", Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4) };
            tbKey.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            var keyHint = addField("私钥文件路径（可选，免密登录）", tbKey);
            tbName.ContextMenu = BuildThemedTextContextMenu();
            tbHost.ContextMenu = BuildThemedTextContextMenu();
            tbUser.ContextMenu = BuildThemedTextContextMenu();
            tbPort.ContextMenu = BuildThemedTextContextMenu();
            pwdBox.ContextMenu = BuildThemedTextContextMenu();
            pwdVisibleBox.ContextMenu = BuildThemedTextContextMenu();
            tbKey.ContextMenu = BuildThemedTextContextMenu();

            bool hostTouched = isEdit;
            bool portTouched = isEdit;
            Func<bool, Control> validateFields = delegate(bool forceRequired)
            {
                Control firstInvalid = null;

                setRowHint(nameHint, null, "Muted");

                string host = tbHost.Text.Trim();
                if (string.IsNullOrEmpty(host))
                {
                    if (hostTouched || forceRequired)
                    {
                        setRowHint(hostHint, "请填写主机或 IP 地址", "Error");
                        if (firstInvalid == null) firstInvalid = tbHost;
                    }
                    else setRowHint(hostHint, null, "Muted");
                }
                else if (!IsSafeSshHost(host))
                {
                    setRowHint(hostHint, "IP 或域名格式无效", "Error");
                    if (firstInvalid == null) firstInvalid = tbHost;
                }
                else
                {
                    setRowHint(hostHint, null, "Muted");
                }

                string rawUser = tbUser.Text.Trim();
                string user = string.IsNullOrEmpty(rawUser) ? "root" : rawUser;
                if (string.IsNullOrEmpty(rawUser))
                    setRowHint(userHint, null, "Muted");
                else if (!IsSafeSshUser(user))
                {
                    setRowHint(userHint, "用户名格式无效", "Error");
                    if (firstInvalid == null) firstInvalid = tbUser;
                }
                else
                    setRowHint(userHint, null, "Muted");

                string portText = tbPort.Text.Trim();
                int portNum;
                if (string.IsNullOrEmpty(portText))
                {
                    if (portTouched || forceRequired)
                    {
                        setRowHint(portHint, "请填写 1–65535 整数", "Error");
                        if (firstInvalid == null) firstInvalid = tbPort;
                    }
                    else setRowHint(portHint, null, "Muted");
                }
                else if (!Int32.TryParse(portText, out portNum) || portNum < 1 || portNum > 65535)
                {
                    setRowHint(portHint, "须为 1–65535 整数", "Error");
                    if (firstInvalid == null) firstInvalid = tbPort;
                }
                else
                {
                    setRowHint(portHint, null, "Muted");
                }

                string keyPath = tbKey.Text.Trim();
                if (string.IsNullOrEmpty(keyPath))
                {
                    setRowHint(keyHint, null, "Muted");
                }
                else if (keyPath.IndexOf('"') >= 0 || keyPath.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
                {
                    setRowHint(keyHint, "路径包含非法字符", "Error");
                    if (firstInvalid == null) firstInvalid = tbKey;
                }
                else if (!System.IO.File.Exists(keyPath))
                {
                    setRowHint(keyHint, "文件暂不存在（可先保存）", "Accent");
                }
                else
                {
                    setRowHint(keyHint, null, "Muted");
                }

                return firstInvalid;
            };

            tbName.TextChanged += (s, a) => { validateFields(false); };
            tbHost.TextChanged += (s, a) => { hostTouched = true; validateFields(false); };
            tbUser.TextChanged += (s, a) => { validateFields(false); };
            tbPort.TextChanged += (s, a) => { portTouched = true; validateFields(false); };
            tbKey.TextChanged += (s, a) => { validateFields(false); };
            validateFields(false);

            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
            var cancelBtn = new Button { Content = "取消", MinWidth = 72, MinHeight = 32, Margin = new Thickness(0, 0, 8, 0) };
            cancelBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            var okBtn = new Button { Content = "保存", MinWidth = 76, MinHeight = 32 };
            okBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");

            SshDeviceItem result = null;
            cancelBtn.Click += (s, a) => { dlg.DialogResult = false; dlg.Close(); };
            okBtn.Click += (s, a) =>
            {
                Control invalidCtrl = validateFields(true);
                if (invalidCtrl != null)
                {
                    invalidCtrl.Focus();
                    return;
                }
                string host = tbHost.Text.Trim();
                string user = string.IsNullOrEmpty(tbUser.Text.Trim()) ? "root" : tbUser.Text.Trim();
                int port = Int32.Parse(tbPort.Text.Trim());
                bool remember = chkRemember.IsChecked == true;
                string currentPwd = showingPwd ? pwdVisibleBox.Text : pwdBox.Password;
                string encPwd = "";
                if (remember)
                {
                    if (!string.IsNullOrEmpty(currentPwd))
                        encPwd = SshDeviceService.ProtectPassword(currentPwd);
                    else if (isEdit && !string.IsNullOrEmpty(existing.EncryptedPassword))
                        encPwd = existing.EncryptedPassword;
                }
                result = new SshDeviceItem
                {
                    Id = isEdit ? existing.Id : Guid.NewGuid().ToString("N"),
                    Name = string.IsNullOrEmpty(tbName.Text.Trim()) ? host : tbName.Text.Trim(),
                    Host = host,
                    Port = port,
                    User = user,
                    RememberPassword = remember && !string.IsNullOrEmpty(encPwd),
                    EncryptedPassword = encPwd,
                    PrivateKeyPath = tbKey.Text.Trim()
                };
                dlg.DialogResult = true;
                dlg.Close();
            };
            row.Children.Add(cancelBtn);
            row.Children.Add(okBtn);
            sp.Children.Add(row);
            card.Child = sp;
            dlg.Content = card;
            dlg.Loaded += (s, a) => { tbName.Focus(); };
            return dlg.ShowDialog() == true ? result : null;
        }

        private void ShowSshInitScriptDialog()
        {
            var dlg = new Window
            {
                Owner = Window,
                Title = "开机后安全初始化脚本",
                Width = 500,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Resources = Window.Resources
            };
            var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(0), BorderBrush = Brushes.Transparent, Padding = new Thickness(22, 18, 22, 18) };
            card.SetResourceReference(Border.BackgroundProperty, "Inset");
            var sp = new StackPanel();
            var title = new TextBlock { Text = "开机后安全初始化（一键脚本）", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            sp.Children.Add(title);
            var desc = new TextBlock
            {
                Text = "内置单网口防失联、配置备份、HTTPS 证书校验、apk/opkg 自动识别与断网跳过保护。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(desc);

            var ipHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var lblIp = new TextBlock { Text = "可选：新 LAN 管理 IP", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            lblIp.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var ipErrHint = new TextBlock
            {
                FontSize = 11.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = Visibility.Collapsed
            };
            ipHeader.Children.Add(lblIp);
            ipHeader.Children.Add(ipErrHint);
            sp.Children.Add(ipHeader);

            var ipBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Height = 34,
                Margin = new Thickness(0, 0, 0, 10)
            };
            ipBorder.SetResourceReference(Border.BackgroundProperty, "EditorSurface");
            var ipGrid = new Grid { Margin = new Thickness(10, 0, 4, 0) };
            ipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tbLanIp = new TextBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Padding = new Thickness(0),
                FocusVisualStyle = null
            };
            tbLanIp.SetResourceReference(TextBox.ForegroundProperty, "Ink");
            tbLanIp.SetResourceReference(TextBox.CaretBrushProperty, "Accent");
            tbLanIp.SetResourceReference(TextBox.SelectionBrushProperty, "HoverStroke");
            tbLanIp.ContextMenu = BuildThemedTextContextMenu();
            Grid.SetColumn(tbLanIp, 0);
            var ipHint = new TextBlock
            {
                Text = "留空不修改，如 192.168.8.1",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            ipHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            Grid.SetColumn(ipHint, 0);
            var clearIpBtn = new Button
            {
                Content = "清除",
                Height = 26,
                MinHeight = 26,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(4, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            clearIpBtn.SetResourceReference(FrameworkElement.StyleProperty, "SearchClearButton");
            Grid.SetColumn(clearIpBtn, 1);
            TextBlock err = null;
            Action validateLanIpLive = delegate
            {
                string raw = tbLanIp.Text;
                string trimmed = raw.Trim();
                bool hasText = !string.IsNullOrEmpty(raw);
                ipHint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
                clearIpBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
                if (string.IsNullOrEmpty(trimmed))
                {
                    if (hasText)
                    {
                        ipErrHint.Text = "不能只填空格";
                        ipErrHint.ToolTip = "不能只填空格";
                        ipErrHint.SetResourceReference(TextBlock.ForegroundProperty, "Error");
                        ipErrHint.Visibility = Visibility.Visible;
                        ipBorder.SetResourceReference(Border.BorderBrushProperty, "Error");
                    }
                    else
                    {
                        ipErrHint.Text = "";
                        ipErrHint.ToolTip = null;
                        ipErrHint.Visibility = Visibility.Collapsed;
                        ipBorder.BorderBrush = Brushes.Transparent;
                        if (err != null && err.Text.StartsWith("LAN IP")) { err.Text = ""; err.Visibility = Visibility.Collapsed; }
                    }
                    return;
                }
                if (IsStrictUnicastIpv4(trimmed) && raw.Length == trimmed.Length)
                {
                    ipErrHint.Text = "";
                    ipErrHint.ToolTip = null;
                    ipErrHint.Visibility = Visibility.Collapsed;
                    ipBorder.SetResourceReference(Border.BorderBrushProperty, "Success");
                    if (err != null && err.Text.StartsWith("LAN IP")) { err.Text = ""; err.Visibility = Visibility.Collapsed; }
                    return;
                }
                string reason = "格式无效";
                if (raw.Any(Char.IsWhiteSpace))
                    reason = "不能含空格或换行";
                else if (trimmed.Any(c => (c < '0' || c > '9') && c != '.'))
                    reason = "仅支持数字与英文 .";
                else
                {
                    string[] parts = trimmed.Split('.');
                    if (parts.Length != 4)
                        reason = "需为 x.x.x.x 四段格式";
                    else
                    {
                        bool badOctet = false;
                        bool leadingZero = false;
                        int[] vals = new int[4];
                        for (int i = 0; i < 4; i++)
                        {
                            int v;
                            if (parts[i].Length == 0 || !Int32.TryParse(parts[i], out v) || v < 0 || v > 255) { badOctet = true; break; }
                            if (parts[i].Length > 1 && parts[i][0] == '0') { leadingZero = true; break; }
                            vals[i] = v;
                        }
                        if (leadingZero) reason = "不能有前导 0";
                        else if (badOctet) reason = "每段需为 0–255";
                        else if (vals[0] == 0 || vals[0] == 127 || vals[0] >= 224 || (vals[0] == 169 && vals[1] == 254))
                            reason = "属于保留地址";
                        else if (vals[3] == 0 || vals[3] == 255)
                            reason = "不能为网段/广播地址";
                    }
                }
                ipErrHint.Text = reason;
                ipErrHint.ToolTip = reason;
                ipErrHint.SetResourceReference(TextBlock.ForegroundProperty, "Error");
                ipErrHint.Visibility = Visibility.Visible;
                ipBorder.SetResourceReference(Border.BorderBrushProperty, "Error");
            };
            tbLanIp.TextChanged += (s, a) => { validateLanIpLive(); };
            clearIpBtn.Click += (s, a) =>
            {
                tbLanIp.Text = "";
                tbLanIp.Focus();
            };
            ipGrid.Children.Add(tbLanIp);
            ipGrid.Children.Add(ipHint);
            ipGrid.Children.Add(clearIpBtn);
            ipBorder.Child = ipGrid;
            ipBorder.Margin = new Thickness(0);
            var ipRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            ipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(ipBorder, 0);
            var ipGwBtn = new Button { Content = "当前网关", Height = 34, MinHeight = 34, Padding = new Thickness(8, 0, 8, 0), FontSize = 12, Margin = new Thickness(6, 0, 0, 0), ToolTip = "填入当前活动网卡的 IPv4 默认网关" };
            ipGwBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            Grid.SetColumn(ipGwBtn, 1);
            ipGwBtn.Click += (s, a) =>
            {
                string gw = NetworkGatewayHelper.GetPrimaryIpv4Gateway();
                if (string.IsNullOrEmpty(gw))
                {
                    ipErrHint.Text = "未检测到活动网关";
                    ipErrHint.ToolTip = "未检测到活动网关";
                    ipErrHint.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                    ipErrHint.Visibility = Visibility.Visible;
                    return;
                }
                tbLanIp.Text = gw;
                tbLanIp.Focus();
                tbLanIp.CaretIndex = tbLanIp.Text.Length;
            };
            ipRow.Children.Add(ipBorder);
            ipRow.Children.Add(ipGwBtn);
            sp.Children.Add(ipRow);

            var chkEth0 = new CheckBox { Content = "默认 eth0 为 Wan 口（单网口自动跳过以防失联）", Margin = new Thickness(0, 0, 0, 6) };
            var chkHttps = new CheckBox { Content = "使用 https 访问后台（自动装证书并校验 443 后再开跳转）", Margin = new Thickness(0, 0, 0, 6) };
            var chkZh = new CheckBox { Content = "安装中文语言包（luci-i18n-base-zh-cn）", Margin = new Thickness(0, 0, 0, 6) };
            var chkTemp = new CheckBox { Content = "安装 CPU/GPU 温度监控（collectd-mod-thermal + statistics）", Margin = new Thickness(0, 0, 0, 6) };
            var chkExpand = new CheckBox { Content = "自动磁盘扩容（两阶段 + 写入重启续跑标记，预检仅检测）", Margin = new Thickness(0, 0, 0, 6) };
            var chkOpenBox = new CheckBox { Content = "安装 / 预检 Open-Box（正式执行补齐依赖并按配置拉取安装）", Margin = new Thickness(0, 0, 0, 6) };
            var portRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 0, 0, 6), Visibility = Visibility.Collapsed };
            var portLbl = new TextBlock { Text = "面板端口：", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
            portLbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var tbPort = new TextBox { Text = "3036", Width = 80, Height = 28, Padding = new Thickness(6, 2, 6, 2) };
            tbPort.SetResourceReference(FrameworkElement.StyleProperty, "TerminalEditorInput");
            portRow.Children.Add(portLbl);
            portRow.Children.Add(tbPort);
            var chkOpenClash = new CheckBox { Content = "安装 / 预检 OpenClash（正式执行装依赖 + dnsmasq-full 失败回滚）", Margin = new Thickness(0, 0, 0, 12) };

            chkOpenBox.Checked += (s, a) => { portRow.Visibility = Visibility.Visible; if (chkOpenClash.IsChecked == true) chkOpenClash.IsChecked = false; };
            chkOpenBox.Unchecked += (s, a) => { portRow.Visibility = Visibility.Collapsed; };
            chkOpenClash.Checked += (s, a) => { if (chkOpenBox.IsChecked == true) chkOpenBox.IsChecked = false; };

            sp.Children.Add(chkEth0);
            sp.Children.Add(chkHttps);
            sp.Children.Add(chkZh);
            sp.Children.Add(chkTemp);
            sp.Children.Add(chkExpand);
            sp.Children.Add(chkOpenBox);
            sp.Children.Add(portRow);
            sp.Children.Add(chkOpenClash);

            err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
            err.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            sp.Children.Add(err);

            var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "取消", MinWidth = 68, MinHeight = 32, Margin = new Thickness(0, 0, 6, 0) };
            cancelBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            var copyBtn = new Button { Content = "复制脚本", MinHeight = 32, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
            copyBtn.SetResourceReference(FrameworkElement.StyleProperty, "Quiet");
            var dryBtn = new Button { Content = "仅预检", MinHeight = 32, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
            var runBtn = new Button { Content = "一键执行", MinWidth = 88, MinHeight = 32, Padding = new Thickness(14, 4, 14, 4) };
            runBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");

            Action<bool, bool> trigger = delegate(bool dryRun, bool copyOnly)
            {
                string msg = RunSshInitWithOptions(
                    tbLanIp.Text.Trim(),
                    chkEth0.IsChecked == true,
                    chkHttps.IsChecked == true,
                    chkZh.IsChecked == true,
                    chkTemp.IsChecked == true,
                    chkExpand.IsChecked == true,
                    chkOpenBox.IsChecked == true,
                    tbPort.Text.Trim(),
                    chkOpenClash.IsChecked == true,
                    dryRun,
                    copyOnly);
                if (!string.IsNullOrEmpty(msg))
                {
                    err.Text = msg;
                    err.Visibility = Visibility.Visible;
                }
                else
                {
                    dlg.Close();
                }
            };

            cancelBtn.Click += (s, a) => { SetFeedback("SshFeedback", "", "Muted"); dlg.Close(); };
            copyBtn.Click += (s, a) => trigger(false, true);
            dryBtn.Click += (s, a) => trigger(true, false);
            runBtn.Click += (s, a) => trigger(false, false);

            row.Children.Add(cancelBtn);
            row.Children.Add(copyBtn);
            row.Children.Add(dryBtn);
            row.Children.Add(runBtn);
            sp.Children.Add(row);

            card.Child = sp;
            dlg.Content = card;
            dlg.ShowDialog();
        }

        private void ShowDownloads()
        {
            var dialog = Dialog("已下载镜像", 560);
            var panel = new StackPanel { Margin = new Thickness(20) };
            string dir = files.CacheDirectory;
            string[] cached = Directory.Exists(dir) ? Directory.GetFiles(dir) : new string[0];
            var heading = new TextBlock { Text = "当前会话缓存目录（" + cached.Length + " 个文件）：", Margin = new Thickness(0, 0, 0, 8) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(heading);
            var box = new ListBox { Height = 200, BorderThickness = new Thickness(1), ItemsSource = cached.Length == 0 ? new[] { "暂无已下载镜像" } : cached.Select(System.IO.Path.GetFileName).ToArray() };
            box.SetResourceReference(Control.BackgroundProperty, "Inset");
            box.SetResourceReference(Control.ForegroundProperty, "Ink");
            box.SetResourceReference(Control.BorderBrushProperty, "Stroke");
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
