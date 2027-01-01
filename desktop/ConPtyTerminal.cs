using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal static class NetworkGatewayHelper
    {
        public static string GetPrimaryIpv4Gateway()
        {
            try
            {
                var candidates = new List<KeyValuePair<int, string>>();
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    var nic = nics[i];
                    if (nic == null || nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    IPInterfaceProperties props;
                    try { props = nic.GetIPProperties(); }
                    catch (Exception) { continue; }
                    if (props == null || props.GatewayAddresses == null) continue;

                    for (int g = 0; g < props.GatewayAddresses.Count; g++)
                    {
                        var gw = props.GatewayAddresses[g].Address;
                        if (gw == null || gw.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (gw.Equals(IPAddress.Any) || gw.Equals(IPAddress.None)) continue;

                        int score = 10;
                        if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                            nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) score = 1;
                        else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score = 2;

                        string desc = (nic.Description ?? "").ToLowerInvariant();
                        if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("hyper-v") ||
                            desc.Contains("tap") || desc.Contains("tun") || desc.Contains("wintun") || desc.Contains("vpn"))
                            score += 20;

                        candidates.Add(new KeyValuePair<int, string>(score, gw.ToString()));
                    }
                }
                if (candidates.Count == 0) return null;
                candidates.Sort(delegate(KeyValuePair<int, string> a, KeyValuePair<int, string> b)
                {
                    return a.Key.CompareTo(b.Key);
                });
                return candidates[0].Value;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    internal enum AnsiTokenKind
    {
        Text,
        NewLine,
        CarriageReturn,
        Backspace
    }

    internal sealed class AnsiToken
    {
        public AnsiTokenKind Kind { get; set; }
        public string Text { get; set; }
        public string ColorKey { get; set; }
        public bool Bold { get; set; }
    }

    internal sealed class AnsiStreamParser
    {
        private int state = 0; // 0=normal, 1=esc, 2=csi, 3=osc, 4=osc_esc
        private readonly StringBuilder seq = new StringBuilder();
        private readonly StringBuilder textBuf = new StringBuilder();
        private string currentColor = "Ink";
        private bool currentBold = false;
        private bool pendingCr = false;

        public List<AnsiToken> Feed(string input)
        {
            var tokens = new List<AnsiToken>();
            if (string.IsNullOrEmpty(input)) return tokens;

            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                if (state == 0)
                {
                    if (ch == '\x1b')
                    {
                        FlushText(tokens);
                        pendingCr = false;
                        state = 1;
                        seq.Length = 0;
                    }
                    else if (ch == '\r')
                    {
                        FlushText(tokens);
                        pendingCr = true;
                    }
                    else if (ch == '\n')
                    {
                        FlushText(tokens);
                        pendingCr = false;
                        tokens.Add(new AnsiToken { Kind = AnsiTokenKind.NewLine });
                    }
                    else if (ch == '\b')
                    {
                        FlushText(tokens);
                        pendingCr = false;
                        tokens.Add(new AnsiToken { Kind = AnsiTokenKind.Backspace });
                    }
                    else if (ch == '\x07')
                    {
                        // BEL - ignore
                    }
                    else if (ch >= ' ' || ch == '\t')
                    {
                        if (pendingCr)
                        {
                            tokens.Add(new AnsiToken { Kind = AnsiTokenKind.CarriageReturn });
                            pendingCr = false;
                        }
                        textBuf.Append(ch);
                    }
                }
                else if (state == 1)
                {
                    if (ch == '[')
                    {
                        state = 2;
                        seq.Length = 0;
                    }
                    else if (ch == ']')
                    {
                        state = 3;
                        seq.Length = 0;
                    }
                    else if (ch == '(' || ch == ')' || ch == '*' || ch == '+')
                    {
                        // Wait for one charset byte then return to normal; simplify by dropping sequence
                        state = 5;
                    }
                    else
                    {
                        state = 0;
                    }
                }
                else if (state == 2)
                {
                    if (ch >= 0x40 && ch <= 0x7E)
                    {
                        if (ch == 'm') ApplySgr(seq.ToString());
                        state = 0;
                        seq.Length = 0;
                    }
                    else if (seq.Length < 128)
                    {
                        seq.Append(ch);
                    }
                    else
                    {
                        state = 0;
                        seq.Length = 0;
                    }
                }
                else if (state == 3)
                {
                    if (ch == '\x07')
                    {
                        state = 0;
                        seq.Length = 0;
                    }
                    else if (ch == '\x1b')
                    {
                        state = 4;
                    }
                    else if (seq.Length > 512)
                    {
                        state = 0;
                        seq.Length = 0;
                    }
                    else
                    {
                        seq.Append(ch);
                    }
                }
                else if (state == 4)
                {
                    state = 0;
                    seq.Length = 0;
                }
                else if (state == 5)
                {
                    state = 0;
                }
            }
            FlushText(tokens);
            return tokens;
        }

        private void FlushText(List<AnsiToken> tokens)
        {
            if (textBuf.Length == 0) return;
            tokens.Add(new AnsiToken
            {
                Kind = AnsiTokenKind.Text,
                Text = textBuf.ToString(),
                ColorKey = currentColor,
                Bold = currentBold
            });
            textBuf.Length = 0;
        }

        private void ApplySgr(string paramsText)
        {
            if (string.IsNullOrEmpty(paramsText))
            {
                currentColor = "Ink";
                currentBold = false;
                return;
            }
            string[] parts = paramsText.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                int code = 0;
                if (parts[i].Length == 0) code = 0;
                else if (!int.TryParse(parts[i], out code)) continue;

                if (code == 0)
                {
                    currentColor = "Ink";
                    currentBold = false;
                }
                else if (code == 1)
                {
                    currentBold = true;
                }
                else if (code == 22)
                {
                    currentBold = false;
                }
                else if (code == 39)
                {
                    currentColor = "Ink";
                }
                else if (code == 31 || code == 91)
                {
                    currentColor = "Error";
                }
                else if (code == 32 || code == 92)
                {
                    currentColor = "Success";
                }
                else if (code == 33 || code == 93 || code == 34 || code == 94 || code == 36 || code == 96)
                {
                    currentColor = "Accent";
                }
                else if (code == 90 || code == 2)
                {
                    currentColor = "Muted";
                }
                else if (code == 37 || code == 97 || code == 30)
                {
                    currentColor = "Ink";
                }
                else if (code == 38 || code == 48)
                {
                    // Skip 256-color or truecolor parameters
                    if (i + 1 < parts.Length)
                    {
                        int mode;
                        if (int.TryParse(parts[i + 1], out mode))
                        {
                            if (mode == 5) i += 2;
                            else if (mode == 2) i += 4;
                        }
                    }
                }
            }
        }
    }

    internal sealed class ConPtySession : IDisposable
    {
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = new IntPtr(0x00020016);
        private const uint INFINITE = 0xFFFFFFFF;
        private const uint STILL_ACTIVE = 259;

        private IntPtr hPC = IntPtr.Zero;
        private IntPtr hProcess = IntPtr.Zero;
        private IntPtr hThread = IntPtr.Zero;
        private IntPtr attributeList = IntPtr.Zero;
        private bool attributeListInitialized;
        private FileStream inputStream;
        private FileStream outputStream;
        private Thread readThread;
        private Thread waitThread;
        private readonly object writeLock = new object();
        private volatile bool disposed;
        private volatile bool exitRaised;

        public event Action<string> OutputReceived;
        public event Action<int> Exited;

        public bool IsRunning
        {
            get
            {
                if (disposed || hProcess == IntPtr.Zero) return false;
                uint code;
                if (GetExitCodeProcess(hProcess, out code)) return code == STILL_ACTIVE;
                return false;
            }
        }

        public static bool IsSupported
        {
            get
            {
                try
                {
                    IntPtr mod = GetModuleHandle("kernel32.dll");
                    if (mod == IntPtr.Zero) return false;
                    return GetProcAddress(mod, "CreatePseudoConsole") != IntPtr.Zero;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static string FindSshExecutable()
        {
            try
            {
                string sysPath = Path.Combine(Environment.SystemDirectory, "OpenSSH\\ssh.exe");
                if (File.Exists(sysPath)) return sysPath;

                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(winDir))
                {
                    string sysNative = Path.Combine(winDir, "Sysnative\\OpenSSH\\ssh.exe");
                    if (File.Exists(sysNative)) return sysNative;
                    string sys32 = Path.Combine(winDir, "System32\\OpenSSH\\ssh.exe");
                    if (File.Exists(sys32)) return sys32;
                }

                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                string[] dirs = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < dirs.Length; i++)
                {
                    try
                    {
                        string candidate = Path.Combine(dirs[i].Trim(), "ssh.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return null;
        }

        public void Start(string commandLine, short cols, short rows)
        {
            if (cols < 20) cols = 80;
            if (rows < 5) rows = 24;

            SafeFileHandle ptyInputRead;
            SafeFileHandle ourInputWrite;
            SafeFileHandle ourOutputRead;
            SafeFileHandle ptyOutputWrite;

            var sa = new SECURITY_ATTRIBUTES();
            sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
            sa.bInheritHandle = false;

            if (!CreatePipe(out ptyInputRead, out ourInputWrite, ref sa, 0))
                throw new InvalidOperationException("无法创建终端输入管道（错误 " + Marshal.GetLastWin32Error() + "）。");

            if (!CreatePipe(out ourOutputRead, out ptyOutputWrite, ref sa, 0))
            {
                ptyInputRead.Dispose();
                ourInputWrite.Dispose();
                throw new InvalidOperationException("无法创建终端输出管道（错误 " + Marshal.GetLastWin32Error() + "）。");
            }

            try
            {
                var size = new COORD { X = cols, Y = rows };
                int hr = CreatePseudoConsole(size, ptyInputRead, ptyOutputWrite, 0, out hPC);
                if (hr != 0)
                    throw new InvalidOperationException("创建 ConPTY 伪终端失败（HRESULT 0x" + hr.ToString("X8") + "）。");

                // PseudoConsole now duplicates these handles internally; close our copies.
                ptyInputRead.Dispose();
                ptyInputRead = null;
                ptyOutputWrite.Dispose();
                ptyOutputWrite = null;

                IntPtr lpSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
                attributeList = Marshal.AllocHGlobal(lpSize);
                if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref lpSize))
                    throw new InvalidOperationException("初始化进程属性表失败（错误 " + Marshal.GetLastWin32Error() + "）。");
                attributeListInitialized = true;

                if (!UpdateProcThreadAttribute(attributeList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new InvalidOperationException("绑定伪终端属性失败（错误 " + Marshal.GetLastWin32Error() + "）。");

                var siEx = new STARTUPINFOEX();
                siEx.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                siEx.lpAttributeList = attributeList;

                var cmdBuf = new StringBuilder(commandLine);
                PROCESS_INFORMATION pi;
                bool ok = CreateProcessW(
                    null,
                    cmdBuf,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                    IntPtr.Zero,
                    null,
                    ref siEx,
                    out pi);

                if (!ok)
                    throw new InvalidOperationException("启动内置 SSH 进程失败（错误 " + Marshal.GetLastWin32Error() + "）。");

                hProcess = pi.hProcess;
                hThread = pi.hThread;

                inputStream = new FileStream(ourInputWrite, FileAccess.Write, 4096, false);
                outputStream = new FileStream(ourOutputRead, FileAccess.Read, 4096, false);

                readThread = new Thread(ReadLoop) { IsBackground = true, Name = "ConPtyReader" };
                readThread.Start();

                waitThread = new Thread(WaitLoop) { IsBackground = true, Name = "ConPtyWaiter" };
                waitThread.Start();
            }
            catch
            {
                if (ptyInputRead != null) ptyInputRead.Dispose();
                if (ptyOutputWrite != null) ptyOutputWrite.Dispose();
                if (inputStream == null && ourInputWrite != null) ourInputWrite.Dispose();
                if (outputStream == null && ourOutputRead != null) ourOutputRead.Dispose();
                Dispose();
                throw;
            }
        }

        private void ReadLoop()
        {
            byte[] buf = new byte[4096];
            char[] chars = new char[4096];
            Decoder decoder = Encoding.UTF8.GetDecoder();
            try
            {
                while (!disposed && outputStream != null)
                {
                    int read = outputStream.Read(buf, 0, buf.Length);
                    if (read <= 0) break;
                    int charCount = decoder.GetChars(buf, 0, read, chars, 0, false);
                    if (charCount > 0)
                    {
                        var handler = OutputReceived;
                        if (handler != null) handler(new string(chars, 0, charCount));
                    }
                }
            }
            catch (Exception) { }
        }

        private void WaitLoop()
        {
            int exitCode = -1;
            try
            {
                IntPtr proc = hProcess;
                if (proc != IntPtr.Zero)
                {
                    WaitForSingleObject(proc, INFINITE);
                    uint code;
                    if (GetExitCodeProcess(proc, out code)) exitCode = unchecked((int)code);
                }
                Thread reader = readThread;
                if (reader != null && reader.IsAlive)
                {
                    try { reader.Join(350); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            if (!exitRaised)
            {
                exitRaised = true;
                var handler = Exited;
                if (handler != null) handler(exitCode);
            }
        }

        public void WriteText(string text)
        {
            if (disposed || string.IsNullOrEmpty(text)) return;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            lock (writeLock)
            {
                if (disposed || inputStream == null) return;
                try
                {
                    inputStream.Write(bytes, 0, bytes.Length);
                    inputStream.Flush();
                }
                catch (Exception) { }
            }
        }

        public void Resize(short cols, short rows)
        {
            if (disposed || hPC == IntPtr.Zero) return;
            if (cols < 20) cols = 20;
            if (rows < 5) rows = 5;
            try { ResizePseudoConsole(hPC, new COORD { X = cols, Y = rows }); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            try
            {
                lock (writeLock)
                {
                    if (inputStream != null)
                    {
                        try { inputStream.Dispose(); } catch (Exception) { }
                        inputStream = null;
                    }
                }
                if (hPC != IntPtr.Zero)
                {
                    try { ClosePseudoConsole(hPC); } catch (Exception) { }
                    hPC = IntPtr.Zero;
                }
                if (outputStream != null)
                {
                    try { outputStream.Dispose(); } catch (Exception) { }
                    outputStream = null;
                }
                exitRaised = true;
                if (hProcess != IntPtr.Zero)
                {
                    uint code;
                    if (GetExitCodeProcess(hProcess, out code) && code == STILL_ACTIVE)
                    {
                        try { TerminateProcess(hProcess, 1); } catch (Exception) { }
                    }
                }
                Thread wt = waitThread;
                if (wt != null && wt.IsAlive && Thread.CurrentThread != wt)
                {
                    try { wt.Join(500); } catch (Exception) { }
                }
                if (attributeList != IntPtr.Zero)
                {
                    if (attributeListInitialized)
                    {
                        try { DeleteProcThreadAttributeList(attributeList); } catch (Exception) { }
                        attributeListInitialized = false;
                    }
                    try { Marshal.FreeHGlobal(attributeList); } catch (Exception) { }
                    attributeList = IntPtr.Zero;
                }
                if (hThread != IntPtr.Zero)
                {
                    try { CloseHandle(hThread); } catch (Exception) { }
                    hThread = IntPtr.Zero;
                }
                if (hProcess != IntPtr.Zero)
                {
                    try { CloseHandle(hProcess); } catch (Exception) { }
                    hProcess = IntPtr.Zero;
                }
            }
            catch (Exception) { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    internal sealed class SshSnippetItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Command { get; set; }
    }

    internal sealed class SshSnippetFolder
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public List<SshSnippetItem> Items { get; set; }

        public SshSnippetFolder()
        {
            Items = new List<SshSnippetItem>();
        }
    }

    internal sealed class SshSnippetStore
    {
        public int SchemaVersion { get; set; }
        public List<SshSnippetFolder> Folders { get; set; }

        public SshSnippetStore()
        {
            SchemaVersion = 1;
            Folders = new List<SshSnippetFolder>();
        }
    }

    internal static class SshSnippetService
    {
        private const long MaxImportBytes = 1024 * 1024;

        public static string StorePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuzhouInstaller");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "ssh-snippets.json");
            }
        }

        public static SshSnippetStore CreateDefault()
        {
            var store = new SshSnippetStore { SchemaVersion = 1 };
            var common = new SshSnippetFolder
            {
                Id = "default-common",
                Name = "常用检查",
                Items = new List<SshSnippetItem>
                {
                    new SshSnippetItem { Id = "cmd-ip", Title = "查看 IP", Command = "ip -br addr 2>/dev/null || ifconfig" },
                    new SshSnippetItem { Id = "cmd-df", Title = "磁盘空间", Command = "df -h" },
                    new SshSnippetItem { Id = "cmd-log", Title = "系统日志", Command = "logread | tail -n 50" }
                }
            };
            store.Folders.Add(common);
            return store;
        }

        public static SshSnippetStore Load()
        {
            try
            {
                string path = StorePath;
                if (!File.Exists(path)) return CreateDefault();
                string json = File.ReadAllText(path, Encoding.UTF8);
                var store = DeserializeAndNormalize(json);
                if (store.Folders.Count == 0) return CreateDefault();
                return store;
            }
            catch (Exception)
            {
                try
                {
                    string path = StorePath;
                    if (File.Exists(path)) File.Copy(path, path + ".corrupt." + DateTime.Now.ToString("yyyyMMddHHmmss") + ".bak", true);
                }
                catch (Exception) { }
                return CreateDefault();
            }
        }

        public static void Save(SshSnippetStore store)
        {
            if (store == null) return;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024 };
            string json = serializer.Serialize(store);
            string path = StorePath;
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        public static SshSnippetStore ImportFromFile(string filePath)
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) throw new FileNotFoundException("未找到导入文件");
            if (info.Length > MaxImportBytes) throw new InvalidOperationException("导入文件超过 1 MB 上限");
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            var store = DeserializeAndNormalize(json);
            if (store.Folders.Count == 0) throw new InvalidOperationException("导入文件中没有有效的收藏夹或命令");
            return store;
        }

        public static void ExportToFile(SshSnippetStore store, string filePath)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024 };
            File.WriteAllText(filePath, serializer.Serialize(store), Encoding.UTF8);
        }

        private static SshSnippetStore DeserializeAndNormalize(string json)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024 };
            var raw = serializer.Deserialize<SshSnippetStore>(json);
            var clean = new SshSnippetStore { SchemaVersion = 1 };
            if (raw == null || raw.Folders == null) return clean;
            var seenFolderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < raw.Folders.Count; i++)
            {
                var f = raw.Folders[i];
                if (f == null || string.IsNullOrEmpty(f.Name)) continue;
                string fid = string.IsNullOrEmpty(f.Id) ? Guid.NewGuid().ToString("N") : f.Id.Trim();
                if (!seenFolderIds.Add(fid)) fid = Guid.NewGuid().ToString("N");
                var cf = new SshSnippetFolder { Id = fid, Name = f.Name.Trim() };
                if (f.Items != null)
                {
                    for (int j = 0; j < f.Items.Count; j++)
                    {
                        var it = f.Items[j];
                        if (it == null || string.IsNullOrEmpty(it.Command)) continue;
                        string iid = string.IsNullOrEmpty(it.Id) ? Guid.NewGuid().ToString("N") : it.Id.Trim();
                        if (!seenItemIds.Add(iid)) iid = Guid.NewGuid().ToString("N");
                        string title = string.IsNullOrEmpty(it.Title) ? it.Command.Trim() : it.Title.Trim();
                        if (title.Length > 48) title = title.Substring(0, 48);
                        cf.Items.Add(new SshSnippetItem { Id = iid, Title = title, Command = it.Command.Trim() });
                    }
                }
                clean.Folders.Add(cf);
            }
            return clean;
        }
    }

    internal sealed class SshSysSnapshot
    {
        public bool Ok { get; set; }
        public bool NeedsAuth { get; set; }
        public string ErrorText { get; set; }
        public string UptimeText { get; set; }
        public string LoadText { get; set; }
        public int CpuPercent { get; set; }
        public long MemUsedMb { get; set; }
        public long MemTotalMb { get; set; }
        public long SwapUsedMb { get; set; }
        public long SwapTotalMb { get; set; }
    }

    internal static class SshSysProbeHelper
    {
        public const string ProbeShellCommand = "cat /proc/uptime; echo '---'; cat /proc/loadavg; echo '---'; awk '/^cpu /{print $2,$3,$4,$5,$6,$7,$8}' /proc/stat; echo '---'; grep -E '^(MemTotal|MemAvailable|MemFree|SwapTotal|SwapFree):' /proc/meminfo";

        public static SshSysSnapshot ProbeBatchMode(string host, int port, string user)
        {
            return ProbeBatchMode(host, port, user, null);
        }

        public static SshSysSnapshot ProbeBatchMode(string host, int port, string user, string privateKeyPath)
        {
            var snap = new SshSysSnapshot();
            if (string.IsNullOrEmpty(host) || host.StartsWith("-") || !Regex.IsMatch(host, @"\A[A-Za-z0-9.:\[\]-]+\z") ||
                string.IsNullOrEmpty(user) || user.StartsWith("-") || !Regex.IsMatch(user, @"\A[A-Za-z0-9._-]+\z") ||
                port < 1 || port > 65535)
            {
                snap.ErrorText = "SSH 目标参数不合法";
                return snap;
            }
            string sshExe = ConPtySession.FindSshExecutable();
            if (string.IsNullOrEmpty(sshExe))
            {
                snap.ErrorText = "未找到系统 ssh.exe";
                return snap;
            }
            try
            {
                string keyArg = "";
                if (!string.IsNullOrEmpty(privateKeyPath) && File.Exists(privateKeyPath))
                {
                    if (privateKeyPath.IndexOfAny(new char[] { '"', '\r', '\n' }) >= 0)
                    {
                        snap.ErrorText = "私钥路径包含非法字符";
                        return snap;
                    }
                    keyArg = "-i \"" + privateKeyPath + "\" ";
                }
                var psi = new ProcessStartInfo
                {
                    FileName = sshExe,
                    Arguments = keyArg + "-o BatchMode=yes -o ConnectTimeout=3 -o StrictHostKeyChecking=accept-new -p " + port + " -- " + user + "@" + host + " \"" + ProbeShellCommand + "\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) { snap.ErrorText = "无法启动 ssh.exe"; return snap; }
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    if (!System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdoutTask, stderrTask }, 6000) ||
                        !proc.WaitForExit(1000))
                    {
                        try { proc.Kill(); } catch { }
                        snap.ErrorText = "采集超时（6s）";
                        return snap;
                    }
                    string output = stdoutTask.Result;
                    string err = stderrTask.Result;
                    if (proc.ExitCode != 0)
                    {
                        string le = (err ?? "").ToLowerInvariant();
                        if (le.Contains("permission denied") || le.Contains("password") || le.Contains("authentication"))
                        {
                            snap.NeedsAuth = true;
                            snap.ErrorText = "未配置免密公钥（请先连接设备后再刷新）";
                        }
                        else
                        {
                            snap.ErrorText = string.IsNullOrEmpty(err) ? ("退出码 " + proc.ExitCode) : err.Trim();
                        }
                        return snap;
                    }
                    return ParseSnapshot(output);
                }
            }
            catch (Exception ex)
            {
                snap.ErrorText = ex.Message;
                return snap;
            }
        }

        internal static SshSysSnapshot ParseSnapshot(string output)
        {
            var snap = new SshSysSnapshot { UptimeText = "—", LoadText = "—" };
            if (string.IsNullOrEmpty(output)) { snap.ErrorText = "返回为空"; return snap; }
            string[] sections = output.Replace("\r", "").Split(new[] { "---" }, StringSplitOptions.None);
            if (sections.Length > 0)
            {
                string[] u = sections[0].Trim().Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                double secs;
                if (u.Length > 0 && double.TryParse(u[0], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out secs))
                {
                    var ts = TimeSpan.FromSeconds(secs);
                    snap.UptimeText = ts.Days > 0 ? (ts.Days + " 天 " + ts.Hours + " 时 " + ts.Minutes + " 分") : (ts.Hours + " 时 " + ts.Minutes + " 分");
                }
            }
            if (sections.Length > 1)
            {
                string[] l = sections[1].Trim().Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (l.Length >= 3) snap.LoadText = l[0] + " / " + l[1] + " / " + l[2];
            }
            if (sections.Length > 2)
            {
                string[] c = sections[2].Trim().Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (c.Length >= 4)
                {
                    long total = 0;
                    long idle = 0;
                    for (int i = 0; i < c.Length; i++)
                    {
                        long v;
                        if (long.TryParse(c[i], out v))
                        {
                            total += v;
                            if (i == 3 || i == 4) idle += v;
                        }
                    }
                    if (total > 0) snap.CpuPercent = (int)Math.Max(0, Math.Min(100, Math.Round((total - idle) * 100.0 / total)));
                }
            }
            if (sections.Length > 3)
            {
                long memTotalKb = 0, memAvailKb = 0, memFreeKb = 0, swapTotalKb = 0, swapFreeKb = 0;
                string[] lines = sections[3].Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("MemTotal:")) memTotalKb = ParseKb(line);
                    else if (line.StartsWith("MemAvailable:")) memAvailKb = ParseKb(line);
                    else if (line.StartsWith("MemFree:")) memFreeKb = ParseKb(line);
                    else if (line.StartsWith("SwapTotal:")) swapTotalKb = ParseKb(line);
                    else if (line.StartsWith("SwapFree:")) swapFreeKb = ParseKb(line);
                }
                long avail = memAvailKb > 0 ? memAvailKb : memFreeKb;
                snap.MemTotalMb = memTotalKb / 1024;
                snap.MemUsedMb = Math.Max(0, (memTotalKb - avail) / 1024);
                snap.SwapTotalMb = swapTotalKb / 1024;
                snap.SwapUsedMb = Math.Max(0, (swapTotalKb - swapFreeKb) / 1024);
            }
            snap.Ok = true;
            return snap;
        }

        private static long ParseKb(string line)
        {
            string[] p = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2)
            {
                long v;
                if (long.TryParse(p[1], out v)) return v;
            }
            return 0;
        }
    }

    internal sealed class SshDeviceItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Host { get; set; }
        public int Port { get; set; }
        public string User { get; set; }
        public bool RememberPassword { get; set; }
        public string EncryptedPassword { get; set; }
        public string PrivateKeyPath { get; set; }

        public SshDeviceItem()
        {
            Port = 22;
            User = "root";
        }

        [ScriptIgnore]
        public bool IsConnected { get; set; }

        [ScriptIgnore]
        public string ConnectButtonText
        {
            get { return IsConnected ? "断开" : "连接"; }
        }

        [ScriptIgnore]
        public System.Windows.Visibility ConnectedDotVisibility
        {
            get { return IsConnected ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed; }
        }

        [ScriptIgnore]
        public bool HasSavedPassword
        {
            get { return !string.IsNullOrEmpty(EncryptedPassword); }
        }

        [ScriptIgnore]
        public string DisplayEndpoint
        {
            get
            {
                string u = string.IsNullOrEmpty(User) ? "root" : User;
                string h = Host ?? "";
                return Port == 22 ? (u + "@" + h) : (u + "@" + h + ":" + Port);
            }
        }
    }

    internal sealed class SshDeviceStore
    {
        public int SchemaVersion { get; set; }
        public List<SshDeviceItem> Devices { get; set; }

        public SshDeviceStore()
        {
            SchemaVersion = 1;
            Devices = new List<SshDeviceItem>();
        }
    }

    internal static class SshDeviceService
    {
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("LuzhouInstaller.SshDevice.v1");

        public static string StorePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuzhouInstaller");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "ssh-devices.json");
            }
        }

        public static string ProtectPassword(string plainText)
        {
            if (string.IsNullOrEmpty(plainText)) return "";
            byte[] raw = Encoding.UTF8.GetBytes(plainText);
            byte[] enc = ProtectedData.Protect(raw, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string UnprotectPassword(string cipherBase64)
        {
            if (string.IsNullOrEmpty(cipherBase64)) return "";
            try
            {
                byte[] enc = Convert.FromBase64String(cipherBase64);
                byte[] raw = ProtectedData.Unprotect(enc, DpapiEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw);
            }
            catch (Exception)
            {
                return "";
            }
        }

        public static SshDeviceStore Load()
        {
            try
            {
                string path = StorePath;
                if (!File.Exists(path)) return new SshDeviceStore();
                string json = File.ReadAllText(path, Encoding.UTF8);
                var serializer = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024 };
                var store = serializer.Deserialize<SshDeviceStore>(json);
                if (store == null || store.Devices == null) return new SshDeviceStore();
                var clean = new SshDeviceStore { SchemaVersion = 1 };
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < store.Devices.Count; i++)
                {
                    var d = store.Devices[i];
                    if (d == null || string.IsNullOrEmpty(d.Host)) continue;
                    string id = string.IsNullOrEmpty(d.Id) ? Guid.NewGuid().ToString("N") : d.Id.Trim();
                    if (!seen.Add(id)) id = Guid.NewGuid().ToString("N");
                    clean.Devices.Add(new SshDeviceItem
                    {
                        Id = id,
                        Name = string.IsNullOrEmpty(d.Name) ? d.Host.Trim() : d.Name.Trim(),
                        Host = d.Host.Trim(),
                        Port = (d.Port >= 1 && d.Port <= 65535) ? d.Port : 22,
                        User = string.IsNullOrEmpty(d.User) ? "root" : d.User.Trim(),
                        RememberPassword = d.RememberPassword && !string.IsNullOrEmpty(d.EncryptedPassword),
                        EncryptedPassword = d.RememberPassword ? (d.EncryptedPassword ?? "") : "",
                        PrivateKeyPath = (d.PrivateKeyPath ?? "").Trim()
                    });
                }
                return clean;
            }
            catch (Exception)
            {
                try
                {
                    string path = StorePath;
                    if (File.Exists(path)) File.Copy(path, path + ".corrupt." + DateTime.Now.ToString("yyyyMMddHHmmss") + ".bak", true);
                }
                catch (Exception) { }
                return new SshDeviceStore();
            }
        }

        public static void Save(SshDeviceStore store)
        {
            if (store == null) return;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 2 * 1024 * 1024 };
            string json = serializer.Serialize(store);
            string path = StorePath;
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(json);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
