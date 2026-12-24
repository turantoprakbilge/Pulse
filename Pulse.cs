using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using DeckIconSupport;
using DeckWebViewSupport;

namespace PulseApp
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
            public ulong ToUInt64() { return ((ulong)dwHighDateTime << 32) | dwLowDateTime; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX() { this.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern uint SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public const uint SHERB_NOCONFIRMATION = 0x00000001;
        public const uint SHERB_NOPROGRESSUI = 0x00000002;
        public const uint SHERB_NOSOUND = 0x00000004;
    }

    internal class ClipEntry
    {
        public string id { get; set; }
        public string text { get; set; }
        public string timestamp { get; set; }
        public bool pinned { get; set; }
        public int length { get; set; }
    }

    internal class ProcCpuSample
    {
        public double TotalMs;
        public DateTime Time;
    }

    internal class Program
    {
        private static HttpListener _listener;
        private static int _port;
        private static string _token;
        private static string _uiDir;
        private static volatile bool _running = true;
        public static bool IsRunning { get { return _running; } }
        private static NotifyIcon _trayIcon;
        private static EventWaitHandle _wakeEvent;
        private static Thread _serverThread;
        private static Thread _clipThread;
        private static JavaScriptSerializer _json = new JavaScriptSerializer() { MaxJsonLength = 32 * 1024 * 1024 };

        // Taskbar icon loop guard & handles (destroyed cleanly on shutdown)
        private static int _iconLoopStarted = 0;
        private static IntPtr _hIconBig = IntPtr.Zero;
        private static IntPtr _hIconSmall = IntPtr.Zero;
        private static IntPtr _hAuroraBig = IntPtr.Zero;
        private static IntPtr _hAuroraSmall = IntPtr.Zero;

        // Cached static UI bytes (raw + pre-compressed gzip)
        private static readonly object _uiCacheLock = new object();
        private static DateTime _uiCacheMtimeUtc = DateTime.MinValue;
        private static bool _uiCacheFromDisk = false;
        private static byte[] _uiHtmlBytes = null;
        private static byte[] _uiHtmlGzipBytes = null;

        // Cached local IP & process metadata
        private static string _cachedLocalIp = "Unavailable";
        private static DateTime _lastLocalIpUtc = DateTime.MinValue;
        private sealed class ProcMetaCacheEntry
        {
            public long StartTicks;
            public string ExePath;
            public string StartedStr;
        }
        private static readonly Dictionary<int, ProcMetaCacheEntry> _procMetaCache = new Dictionary<int, ProcMetaCacheEntry>();
        private static readonly object _iconCacheLock = new object();
        private static readonly Dictionary<string, byte[]> _procIconCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        // System metrics state
        private static readonly object _metricsLock = new object();
        private static ulong _prevIdle = 0, _prevKernel = 0, _prevUser = 0;
        private static bool _hasCpuPrev = false;
        private static long _prevBytesRecv = 0, _prevBytesSent = 0;
        private static DateTime _prevNetTime = DateTime.MinValue;
        private static Dictionary<int, ProcCpuSample> _prevProcSamples = new Dictionary<int, ProcCpuSample>();
        private static string _cpuName = "Unknown Processor";
        private static DateTime _lastHeartbeat = DateTime.UtcNow;
        private static bool _headless = false;

        // Clipboard vault state
        private static readonly object _clipLock = new object();
        private static List<ClipEntry> _clips = new List<ClipEntry>();
        private static volatile bool _clipPaused = false;
        private static string _lastClipText = "";

        // Protected processes
        private static readonly HashSet<string> _protectedProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "smss", "csrss", "wininit", "services", "lsass", "winlogon", "fontdrvhost", "dwm", "memory compression", "registry"
        };

        // Cached disk scan state
        private static readonly object _scanLock = new object();
        private static bool _scanRunning = false;
        private static Dictionary<string, object> _lastScanResult = null;
        private static string _scanProgress = "Idle";

        [STAThread]
        static void Main(string[] args)
        {
            TaskbarIconHelper.SetProcessAppId("com.deck.sysdeck");
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsePro");
            string logFile = Path.Combine(logDir, "pulse.log");
            string sessionFile = Path.Combine(logDir, "session.txt");
            try { Directory.CreateDirectory(logDir); } catch { }
            HardwareBridge.InstallResolver();
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { AiAssistant.Shutdown(); } catch { } try { HardwareBridge.Shutdown(); } catch { } };

            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                try { File.AppendAllText(logFile, DateTime.Now.ToString("s") + " FATAL: " + e.ExceptionObject + Environment.NewLine); } catch { }
            };
            Application.ThreadException += (s, e) =>
            {
                try { File.AppendAllText(logFile, DateTime.Now.ToString("s") + " UI_ERR: " + e.Exception + Environment.NewLine); } catch { }
            };

            bool createdNew;
            using (var mutex = new Mutex(true, "Global\\PulsePCCommandCenter_SingleInstance", out createdNew))
            {
                bool selfTest = args != null && args.Any(a => a == "--headless");
                _headless = selfTest;

                try { _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SysDeck_WakeEvent_v1"); } catch { }
                if (!createdNew && !selfTest)
                {
                    if (_wakeEvent != null)
                    {
                        try
                        {
                            _wakeEvent.Set();
                            return;
                        }
                        catch { }
                    }
                    MessageBox.Show("SysDeck is already running. Check your system tray.", "SysDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                _uiDir = Path.Combine(exeDir, "ui");
                _cpuName = ReadCpuName();
                _token = GenerateToken();

                // Prime CPU & Net deltas
                SampleCpuPercent();
                SampleNetBytesPerSec();
                Controls.SamplePerCoreCpu();

                _port = FindFreePort();
                if (args != null)
                {
                    for (int i = 0; i < args.Length - 1; i++)
                    {
                        if (args[i] == "--port")
                        {
                            int p;
                            if (int.TryParse(args[i + 1], out p)) _port = p;
                        }
                    }
                }

                StartServer();

                if (!_headless)
                {
                    try { File.WriteAllLines(sessionFile, new[] { _port.ToString(), _token }); } catch { }
                    try { File.AppendAllText(logFile, DateTime.Now.ToString("s") + " STARTED port=" + _port + Environment.NewLine); } catch { }
                }

                if (_headless)
                {
                    // Headless mode prints port/token for automated API verification
                    Console.WriteLine("PORT=" + _port);
                    Console.WriteLine("TOKEN=" + _token);
                    Console.Out.Flush();
                    while (_running) Thread.Sleep(200);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string sysIco = Path.Combine(exeDir, "sysdeck.ico");
                if (!File.Exists(sysIco)) sysIco = Path.Combine(exeDir, "pulse.ico");
                DeckWebViewHost.Configure(new DeckHostOptions
                {
                    AppId = "com.deck.sysdeck",
                    DisplayName = "SysDeck",
                    WindowTitle = "SysDeck — Hardware Instrument Deck",
                    DataSubFolder = "PulsePro",
                    IconPath = sysIco,
                    IconResourceName = "Pulse.pulse.ico",
                    ExePath = Application.ExecutablePath,
                    DefaultWidth = 1320,
                    DefaultHeight = 840,
                    MinWidth = 960,
                    MinHeight = 620,
                    AccentHex = "#38bdf8",
                    HideOnClose = true,
                    Log = msg => { try { File.AppendAllText(logFile, DateTime.Now.ToString("s") + " " + msg + Environment.NewLine); } catch { } }
                });
                StartWakeWatcher();

                StartClipboardWatcher();
                SetupTrayIcon();
                LaunchAppWindow();

                // Watchdog timer: exits cleanly only if user quits via tray or UI quit button
                Application.Run();
            }
        }

        private static string GenerateToken()
        {
            byte[] buf = new byte[24];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            var sb = new StringBuilder(buf.Length * 2);
            foreach (byte b in buf) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static int FindFreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private static string ReadCpuName()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("ProcessorNameString");
                        if (val != null) return val.ToString().Trim();
                    }
                }
            }
            catch { }
            return Environment.ProcessorCount + "-Core CPU";
        }

        private static Icon BuildTrayIcon()
        {
            try
            {
                int sz = TaskbarIconHelper.GetTrayIconSize();
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string icoPath = Path.Combine(exeDir, "sysdeck.ico");
                if (!File.Exists(icoPath)) icoPath = Path.Combine(exeDir, "pulse.ico");
                Icon fromFile = TaskbarIconHelper.LoadSizedIconFromFile(icoPath, sz);
                if (fromFile != null) return fromFile;
                using (var s = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Pulse.pulse.ico"))
                {
                    if (s != null)
                    {
                        using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            Icon fromBytes = TaskbarIconHelper.LoadSizedIconFromBytes(ms.ToArray(), sz);
                            if (fromBytes != null) return fromBytes;
                        }
                    }
                }
                Icon assoc = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (assoc != null) return assoc;
            }
            catch { }
            return SystemIcons.Application;
        }

        private static void SetupTrayIcon()
        {
            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Open SysDeck");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += (s, e) => LaunchAppWindow();

            var copyItem = new ToolStripMenuItem("Copy System Summary");
            copyItem.Click += (s, e) =>
            {
                try
                {
                    string summary = BuildSystemSummaryText();
                    Clipboard.SetText(summary);
                    _trayIcon.ShowBalloonTip(2000, "SysDeck", "System summary copied to clipboard.", ToolTipIcon.Info);
                }
                catch { }
            };

            var pauseItem = new ToolStripMenuItem("Pause Clipboard Vault");
            pauseItem.CheckOnClick = true;
            pauseItem.CheckedChanged += (s, e) => { _clipPaused = pauseItem.Checked; };

            var quitItem = new ToolStripMenuItem("Quit SysDeck");
            quitItem.Click += (s, e) => Shutdown();

            menu.Items.Add(openItem);
            menu.Items.Add(copyItem);
            menu.Items.Add(pauseItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quitItem);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = BuildTrayIcon();
            _trayIcon.Text = "SysDeck — PC Command Center";
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += (s, e) => LaunchAppWindow();
            _trayIcon.Click += (s, e) =>
            {
                MouseEventArgs me = e as MouseEventArgs;
                if (me != null && me.Button == MouseButtons.Left) LaunchAppWindow();
            };
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;

        private static void ApplyCrispTaskbarIconAsync()
        {
            if (Interlocked.CompareExchange(ref _iconLoopStarted, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string icoFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"PulsePro\sysdeck.ico");
                    byte[] icoBytes = GetEmbeddedOrDiskIco();
                    TaskbarIconHelper.EnsureFileSynced(icoFile, icoBytes);
                    if (!File.Exists(icoFile)) return;

                    string legacyPulseIco = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"PulsePro\pulse.ico");
                    TaskbarIconHelper.EnsureFileSynced(legacyPulseIco, icoBytes);

                    // Optional crisp HiDPI icon fix for Lively Wallpaper (WinUI 3 leaves ICON_BIG=0 and ICON_SMALL=16px at 192 DPI)
                    string auroraIco = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "aurora.ico");
                    _hAuroraBig = File.Exists(auroraIco) ? LoadImage(IntPtr.Zero, auroraIco, IMAGE_ICON, 64, 64, LR_LOADFROMFILE) : IntPtr.Zero;
                    _hAuroraSmall = File.Exists(auroraIco) ? LoadImage(IntPtr.Zero, auroraIco, IMAGE_ICON, 32, 32, LR_LOADFROMFILE) : IntPtr.Zero;

                    string exePath = Application.ExecutablePath;
                    string[] sysPrefixes = new string[] { "SysDeck", "Pulse SUITE" };
                    var sb = new StringBuilder(128);
                    while (_running)
                    {
                        TaskbarIconHelper.ApplyToMatchingWindows(sysPrefixes, icoFile, "com.deck.sysdeck", "SysDeck", exePath);
                        if (_hAuroraBig != IntPtr.Zero)
                        {
                            IntPtr hABig = _hAuroraBig, hASmall = _hAuroraSmall;
                            EnumWindows((hWnd, lParam) =>
                            {
                                sb.Clear();
                                GetWindowText(hWnd, sb, sb.Capacity);
                                string title = sb.ToString();
                                if (title.Equals("Lively Wallpaper", StringComparison.OrdinalIgnoreCase))
                                {
                                    SendMessage(hWnd, WM_SETICON, new IntPtr(ICON_BIG), hABig);
                                    if (hASmall != IntPtr.Zero) SendMessage(hWnd, WM_SETICON, new IntPtr(ICON_SMALL), hASmall);
                                }
                                return true;
                            }, IntPtr.Zero);
                        }
                        Thread.Sleep(1500);
                    }
                    TaskbarIconHelper.DisposeAll();
                }
                catch { }
            });
        }

        private static byte[] GetEmbeddedOrDiskIco()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string icoPath = Path.Combine(exeDir, "sysdeck.ico");
                if (!File.Exists(icoPath)) icoPath = Path.Combine(exeDir, "pulse.ico");
                if (File.Exists(icoPath)) return File.ReadAllBytes(icoPath);
                using (var rs = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Pulse.pulse.ico"))
                {
                    if (rs != null) { using (var ms = new MemoryStream()) { rs.CopyTo(ms); return ms.ToArray(); } }
                }
            }
            catch { }
            return null;
        }

        private static byte[] GetEmbeddedSvg()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string svgPath = Path.Combine(exeDir, "sysdeck.svg");
                if (File.Exists(svgPath)) return File.ReadAllBytes(svgPath);
                using (var rs = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Pulse.sysdeck.svg"))
                {
                    if (rs != null) { using (var ms = new MemoryStream()) { rs.CopyTo(ms); return ms.ToArray(); } }
                }
            }
            catch { }
            return null;
        }

        private static byte[] GetEmbeddedOrDiskPng()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string pngPath = Path.Combine(exeDir, "sysdeck-256.png");
                if (!File.Exists(pngPath)) pngPath = Path.Combine(exeDir, "pulse-256.png");
                if (File.Exists(pngPath)) return File.ReadAllBytes(pngPath);
                using (var rs = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Pulse.pulse-256.png"))
                {
                    if (rs != null) { using (var ms = new MemoryStream()) { rs.CopyTo(ms); return ms.ToArray(); } }
                }
            }
            catch { }
            return null;
        }

        private static void StartWakeWatcher()
        {
            if (_wakeEvent == null) return;
            Thread t = new Thread(() =>
            {
                while (_running)
                {
                    try
                    {
                        if (_wakeEvent.WaitOne())
                        {
                            if (!_running) break;
                            LaunchAppWindow();
                        }
                    }
                    catch { Thread.Sleep(250); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static void LaunchAppWindow()
        {
            string url = "http://127.0.0.1:" + _port + "/?t=" + _token;
            try
            {
                DeckWebViewHost.ShowUrl(url);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not launch SysDeck window: " + ex.Message, "SysDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void Shutdown()
        {
            _running = false;
            try { if (_wakeEvent != null) _wakeEvent.Set(); } catch { }
            DeckWebViewHost.DisposeHost();
            try
            {
                if (_hIconBig != IntPtr.Zero) { DestroyIcon(_hIconBig); _hIconBig = IntPtr.Zero; }
                if (_hIconSmall != IntPtr.Zero) { DestroyIcon(_hIconSmall); _hIconSmall = IntPtr.Zero; }
                if (_hAuroraBig != IntPtr.Zero) { DestroyIcon(_hAuroraBig); _hAuroraBig = IntPtr.Zero; }
                if (_hAuroraSmall != IntPtr.Zero) { DestroyIcon(_hAuroraSmall); _hAuroraSmall = IntPtr.Zero; }
            }
            catch { }
            try
            {
                string sf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"PulsePro\session.txt");
                if (File.Exists(sf)) File.Delete(sf);
            }
            catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); } } catch { }
            Application.Exit();
        }

        private static void StartClipboardWatcher()
        {
            _clipThread = new Thread(() =>
            {
                while (_running)
                {
                    try
                    {
                        if (!_clipPaused && Clipboard.ContainsText())
                        {
                            string txt = Clipboard.GetText();
                            if (!string.IsNullOrEmpty(txt) && txt != _lastClipText && txt.Length <= 50000)
                            {
                                string trimmed = txt.Trim();
                                if (trimmed.Length > 0)
                                {
                                    _lastClipText = txt;
                                    lock (_clipLock)
                                    {
                                        // Move existing duplicate to top (preserving pin)
                                        ClipEntry existing = _clips.FirstOrDefault(c => c.text == txt);
                                        if (existing != null)
                                        {
                                            _clips.Remove(existing);
                                            existing.timestamp = DateTime.Now.ToString("HH:mm:ss");
                                            _clips.Insert(0, existing);
                                        }
                                        else
                                        {
                                            _clips.Insert(0, new ClipEntry
                                            {
                                                id = Guid.NewGuid().ToString("N").Substring(0, 10),
                                                text = txt,
                                                timestamp = DateTime.Now.ToString("HH:mm:ss"),
                                                pinned = false,
                                                length = txt.Length
                                            });
                                        }
                                        // Keep pinned + newest 60
                                        if (_clips.Count > 60)
                                        {
                                            for (int i = _clips.Count - 1; i >= 0 && _clips.Count > 60; i--)
                                            {
                                                if (!_clips[i].pinned) _clips.RemoveAt(i);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                    Thread.Sleep(1200);
                }
            });
            _clipThread.SetApartmentState(ApartmentState.STA);
            _clipThread.IsBackground = true;
            _clipThread.Start();
        }

        private static void StartServer()
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add("http://127.0.0.1:" + _port + "/");
            _listener.Start();

            _serverThread = new Thread(() =>
            {
                while (_running)
                {
                    try
                    {
                        var ctx = _listener.GetContext();
                        ThreadPool.QueueUserWorkItem(o => HandleRequest((HttpListenerContext)o), ctx);
                    }
                    catch
                    {
                        if (!_running) break;
                    }
                }
            });
            _serverThread.IsBackground = true;
            _serverThread.Start();
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                res.Headers.Add("Cache-Control", "no-store, no-cache, must-revalidate");
                res.Headers.Add("X-Content-Type-Options", "nosniff");

                string path = req.Url.AbsolutePath;

                // Validate Host header against loopback
                string host = (req.UserHostName ?? "").ToLowerInvariant();
                if (!host.StartsWith("127.0.0.1:") && host != "127.0.0.1")
                {
                    SendJson(res, 403, new Dictionary<string, object> { { "error", "Forbidden host" } });
                    return;
                }

                if (path == "/favicon.ico")
                {
                    byte[] icoBytes = GetEmbeddedOrDiskIco();
                    if (icoBytes != null)
                    {
                        res.Headers["Cache-Control"] = "public, max-age=86400";
                        res.StatusCode = 200;
                        res.ContentType = "image/x-icon";
                        res.ContentLength64 = icoBytes.Length;
                        using (var os = res.OutputStream) os.Write(icoBytes, 0, icoBytes.Length);
                        return;
                    }
                }
                if (path == "/favicon.png" || path == "/icon-512.png" || path == "/icon-192.png" || path == "/icon-64.png" || path == "/icon-48.png" || path == "/favicon-32.png" || path == "/logo.svg")
                {
                    string exeDir2 = Path.GetDirectoryName(Application.ExecutablePath);
                    string diskFile = null;
                    string ctype = "image/png";
                    if (path == "/icon-512.png") diskFile = Path.Combine(exeDir2, "sysdeck-512.png");
                    else if (path == "/icon-192.png") diskFile = Path.Combine(exeDir2, "sysdeck-192.png");
                    else if (path == "/icon-64.png") diskFile = Path.Combine(exeDir2, "sysdeck-64.png");
                    else if (path == "/icon-48.png") diskFile = Path.Combine(exeDir2, "sysdeck-48.png");
                    else if (path == "/favicon-32.png") diskFile = Path.Combine(exeDir2, "sysdeck-32.png");
                    else if (path == "/logo.svg") { diskFile = Path.Combine(exeDir2, "sysdeck.svg"); ctype = "image/svg+xml"; }
                    byte[] assetBytes = (diskFile != null && File.Exists(diskFile)) ? File.ReadAllBytes(diskFile) : (path == "/logo.svg" ? GetEmbeddedSvg() : GetEmbeddedOrDiskPng());
                    if (assetBytes != null)
                    {
                        res.Headers["Cache-Control"] = "public, max-age=86400";
                        res.StatusCode = 200;
                        res.ContentType = ctype;
                        res.ContentLength64 = assetBytes.Length;
                        using (var os = res.OutputStream) os.Write(assetBytes, 0, assetBytes.Length);
                        return;
                    }
                }

                if (path == "/" || path == "/index.html")
                {
                    string qToken = req.QueryString["t"] ?? "";
                    if (qToken != _token)
                    {
                        SendText(req, res, 403, "text/plain", "Unauthorized. Open SysDeck from the app shortcut or system tray.");
                        return;
                    }
                    byte[] rawBytes;
                    byte[] gzBytes;
                    if (!TryGetCachedIndexBytes(out rawBytes, out gzBytes))
                    {
                        SendText(req, res, 404, "text/plain", "UI resource missing.");
                        return;
                    }
                    bool wantsGzip = ClientAcceptsGzip(req) && gzBytes != null && gzBytes.Length < rawBytes.Length;
                    byte[] outBytes = wantsGzip ? gzBytes : rawBytes;
                    res.StatusCode = 200;
                    res.ContentType = "text/html; charset=utf-8";
                    if (wantsGzip) res.Headers["Content-Encoding"] = "gzip";
                    res.ContentLength64 = outBytes.Length;
                    using (var os = res.OutputStream) os.Write(outBytes, 0, outBytes.Length);
                    return;
                }

                if (path.StartsWith("/api/"))
                {
                    string hToken = req.Headers["X-Pulse-Token"] ?? "";
                    if (hToken != _token && (path.StartsWith("/api/ai/media/") || path == "/api/process/icon") && req.HttpMethod == "GET")
                    {
                        hToken = req.QueryString["t"] ?? "";
                    }
                    if (hToken != _token)
                    {
                        SendJson(req, res, 403, new Dictionary<string, object> { { "error", "Invalid session token" } });
                        return;
                    }
                    _lastHeartbeat = DateTime.UtcNow;
                    RouteApi(req, res, path);
                    return;
                }

                SendText(req, res, 404, "text/plain", "Not found");
            }
            catch (Exception ex)
            {
                try { SendJson(res, 500, new Dictionary<string, object> { { "error", ex.Message } }); } catch { }
            }
        }

        private static Dictionary<string, object> ReadBody(HttpListenerRequest req)
        {
            if (!req.HasEntityBody) return new Dictionary<string, object>();
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                string s = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(s)) return new Dictionary<string, object>();
                return _json.Deserialize<Dictionary<string, object>>(s) ?? new Dictionary<string, object>();
            }
        }

        private static string GetStr(Dictionary<string, object> d, string k, string def = "")
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return v.ToString();
            return def;
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def = 0)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int i;
                if (int.TryParse(v.ToString(), out i)) return i;
            }
            return def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def = false)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                bool b;
                if (bool.TryParse(v.ToString(), out b)) return b;
            }
            return def;
        }

        private static void RouteApi(HttpListenerRequest req, HttpListenerResponse res, string path)
        {
            if (path == "/api/metrics" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, GetMetrics());
                return;
            }
            if (path == "/api/processes" && req.HttpMethod == "GET")
            {
                string sort = req.QueryString["sort"] ?? "ram";
                string q = (req.QueryString["q"] ?? "").Trim();
                bool grouped = req.QueryString["grouped"] == "1" || string.Equals(req.QueryString["grouped"], "true", StringComparison.OrdinalIgnoreCase);
                SendJson(req, res, 200, GetProcesses(sort, q, grouped));
                return;
            }
            if (path == "/api/process/kill" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                int pid = GetInt(body, "pid", -1);
                SendJson(req, res, 200, KillProcess(pid));
                return;
            }
            if (path == "/api/process/reveal" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string p = GetStr(body, "path", "");
                if (string.IsNullOrEmpty(p) || (!File.Exists(p) && !Directory.Exists(p)))
                {
                    SendJson(req, res, 400, new Dictionary<string, object> { { "ok", false }, { "message", "Path not found." } });
                    return;
                }
                if (File.Exists(p))
                    Process.Start("explorer.exe", "/select,\"" + p + "\"");
                else
                    Process.Start("explorer.exe", "\"" + p + "\"");
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/ports" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, GetNetworkPorts());
                return;
            }
            if (path == "/api/disk/targets" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, GetDiskTargets());
                return;
            }
            if (path == "/api/disk/scan" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string target = GetStr(body, "path", "");
                if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
                {
                    SendJson(req, res, 400, new Dictionary<string, object> { { "ok", false }, { "message", "Directory does not exist." } });
                    return;
                }
                StartDiskScan(target);
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true }, { "started", true } });
                return;
            }
            if (path == "/api/disk/status" && req.HttpMethod == "GET")
            {
                lock (_scanLock)
                {
                    SendJson(req, res, 200, new Dictionary<string, object>
                    {
                        { "running", _scanRunning },
                        { "progress", _scanProgress },
                        { "result", _lastScanResult }
                    });
                }
                return;
            }
            if (path == "/api/disk/recycle" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string filePath = GetStr(body, "path", "");
                SendJson(req, res, 200, MoveToRecycleBin(filePath));
                return;
            }
            if (path == "/api/cleanup/info" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, GetCleanupInfo());
                return;
            }
            if (path == "/api/cleanup/temp" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, CleanTempFolder());
                return;
            }
            if (path == "/api/cleanup/recyclebin" && req.HttpMethod == "POST")
            {
                try
                {
                    uint r = Native.SHEmptyRecycleBin(IntPtr.Zero, null, Native.SHERB_NOCONFIRMATION | Native.SHERB_NOPROGRESSUI | Native.SHERB_NOSOUND);
                    SendJson(req, res, 200, new Dictionary<string, object> { { "ok", r == 0 || r == 0x8000FFFF }, { "message", r == 0 ? "Recycle Bin emptied." : "Recycle Bin is already empty." } });
                }
                catch (Exception ex)
                {
                    SendJson(req, res, 500, new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } });
                }
                return;
            }
            if (path == "/api/actions/flushdns" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, FlushDns());
                return;
            }
            if (path == "/api/actions/summary" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, new Dictionary<string, object> { { "summary", BuildSystemSummaryText() } });
                return;
            }
            if (path == "/api/clipboard" && req.HttpMethod == "GET")
            {
                lock (_clipLock)
                {
                    SendJson(req, res, 200, new Dictionary<string, object>
                    {
                        { "paused", _clipPaused },
                        { "items", _clips.ToList() }
                    });
                }
                return;
            }
            if (path == "/api/clipboard/pause" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool p = false;
                object pv;
                if (body.TryGetValue("paused", out pv) && pv is bool) p = (bool)pv;
                else p = !_clipPaused;
                _clipPaused = p;
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true }, { "paused", _clipPaused } });
                return;
            }
            if (path == "/api/clipboard/copy" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string id = GetStr(body, "id", "");
                string text = null;
                lock (_clipLock)
                {
                    var item = _clips.FirstOrDefault(c => c.id == id);
                    if (item != null) text = item.text;
                }
                if (text == null)
                {
                    SendJson(req, res, 404, new Dictionary<string, object> { { "ok", false } });
                    return;
                }
                SetClipboardTextSta(text);
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/clipboard/pin" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string id = GetStr(body, "id", "");
                lock (_clipLock)
                {
                    var item = _clips.FirstOrDefault(c => c.id == id);
                    if (item != null) item.pinned = !item.pinned;
                }
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/clipboard/delete" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string id = GetStr(body, "id", "");
                lock (_clipLock)
                {
                    _clips.RemoveAll(c => c.id == id);
                }
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/clipboard/clear" && req.HttpMethod == "POST")
            {
                lock (_clipLock)
                {
                    _clips.RemoveAll(c => !c.pinned);
                }
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/quit" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(150); if (_headless) { _running = false; try { _listener.Stop(); } catch { } } else Shutdown(); });
                return;
            }

            // ---- Pulse 2.0 Advanced Controls ----
            if (path == "/api/controls/state" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, new Dictionary<string, object>
                {
                    { "isAdmin", Controls.IsElevated() },
                    { "audio", Controls.GetAudio() },
                    { "brightness", Controls.GetBrightness() },
                    { "caffeine", Controls.GetCaffeine() },
                    { "powerPlans", Controls.GetPowerPlans()["plans"] }
                });
                return;
            }
            if (path == "/api/controls/audio" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                int? vol = null;
                bool? muted = null;
                object v;
                if (body.TryGetValue("volume", out v) && v != null) { int vi; if (int.TryParse(v.ToString(), out vi)) vol = vi; }
                if (body.TryGetValue("muted", out v) && v is bool) muted = (bool)v;
                SendJson(req, res, 200, Controls.SetAudio(vol, muted));
                return;
            }
            if (path == "/api/controls/brightness" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                int lvl = GetInt(body, "brightness", 100);
                SendJson(req, res, 200, Controls.SetBrightness(lvl));
                return;
            }
            if (path == "/api/controls/caffeine" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool active = false;
                object av;
                if (body.TryGetValue("active", out av) && av is bool) active = (bool)av;
                int mins = GetInt(body, "minutes", 0);
                SendJson(req, res, 200, Controls.SetCaffeine(active, mins));
                return;
            }
            if (path == "/api/controls/powerplan" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Controls.SetPowerPlan(GetStr(body, "guid", "")));
                return;
            }
            if (path == "/api/controls/action" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Controls.SystemAction(GetStr(body, "action", "")));
                return;
            }
            if (path == "/api/controls/elevate" && req.HttpMethod == "POST")
            {
                var r = Controls.RelaunchElevated();
                SendJson(req, res, 200, r);
                if (r.ContainsKey("ok") && (bool)r["ok"])
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(400); Shutdown(); });
                return;
            }
            if (path == "/api/memory/optimize" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, Controls.OptimizeMemory());
                return;
            }
            if (path == "/api/network/pings" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, new Dictionary<string, object> { { "pings", Controls.GetPings() } });
                return;
            }
            if (path == "/api/process/details" && req.HttpMethod == "GET")
            {
                int pid = 0;
                int.TryParse(req.QueryString["pid"] ?? "0", out pid);
                SendJson(req, res, 200, Controls.GetProcessDetails(pid));
                return;
            }
            if (path == "/api/process/priority" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Controls.SetProcessPriority(GetInt(body, "pid", -1), GetStr(body, "priority", "normal")));
                return;
            }
            if (path == "/api/process/suspend" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool suspend = true;
                object sv;
                if (body.TryGetValue("suspend", out sv) && sv is bool) suspend = (bool)sv;
                SendJson(req, res, 200, Controls.SuspendResumeProcess(GetInt(body, "pid", -1), suspend));
                return;
            }
            if (path == "/api/process/killtree" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Controls.KillProcessTree(GetInt(body, "pid", -1)));
                return;
            }
            if (path == "/api/startup" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Controls.GetStartupApps());
                return;
            }
            if (path == "/api/startup/toggle" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool enable = true;
                object ev;
                if (body.TryGetValue("enable", out ev) && ev is bool) enable = (bool)ev;
                SendJson(req, res, 200, Controls.ToggleStartupApp(GetStr(body, "scope", "HKCU"), GetStr(body, "keyName", ""), enable));
                return;
            }
            if (path == "/api/services" && req.HttpMethod == "GET")
            {
                string q = (req.QueryString["q"] ?? "").Trim();
                string st = (req.QueryString["state"] ?? "ALL").Trim();
                SendJson(req, res, 200, Controls.GetServices(q, st));
                return;
            }
            if (path == "/api/services/control" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Controls.ControlService(GetStr(body, "name", ""), GetStr(body, "action", "")));
                return;
            }
            if (path == "/api/disk/dups/scan" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                string target = GetStr(body, "path", "");
                if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
                {
                    SendJson(req, res, 400, new Dictionary<string, object> { { "ok", false }, { "message", "Directory does not exist." } });
                    return;
                }
                Controls.StartDuplicateScan(target);
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/disk/dups/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Controls.GetDuplicateStatus());
                return;
            }

            // ---- Fun & Performance Lab ----
            if (path == "/api/perf/specs" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, FunAndPerf.GetHardwareSpecs());
                return;
            }
            if (path == "/api/perf/mode" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, FunAndPerf.SetMode(GetStr(body, "mode", "normal")));
                return;
            }
            if (path == "/api/cpu/state" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, CpuControl.GetState());
                return;
            }
            if (path == "/api/cpu/overlay" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, CpuControl.SetOverlay(GetStr(body, "overlay", "balanced")));
                return;
            }
            if (path == "/api/cpu/set" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, CpuControl.SetSetting(GetStr(body, "target", "ac"), GetStr(body, "key", ""), GetInt(body, "value", 0)));
                return;
            }
            if (path == "/api/cpu/preset" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, CpuControl.ApplyPreset(GetStr(body, "target", "ac"), GetStr(body, "preset", "balanced")));
                return;
            }
            if (path == "/api/cpu/restore" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, CpuControl.RestoreBackup());
                return;
            }
            if (path == "/api/cpu/open-oem" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, CpuControl.OpenOemApp());
                return;
            }
            if (path == "/api/perf/dnsrace" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, FunAndPerf.RunDnsRace());
                return;
            }
            if (path == "/api/perf/bench/start" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, FunAndPerf.StartBenchmark(GetStr(body, "kind", "all")));
                return;
            }
            if (path == "/api/perf/bench/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, FunAndPerf.GetBenchmarkStatus());
                return;
            }
            if (path == "/api/fun/voices" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, FunAndPerf.GetVoices());
                return;
            }
            if (path == "/api/fun/speak" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, FunAndPerf.SpeakText(GetStr(body, "text", ""), GetInt(body, "rate", 0), GetStr(body, "voice", "")));
                return;
            }
            if (path == "/api/fun/speak/stop" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, FunAndPerf.StopSpeech());
                return;
            }
            if (path == "/api/fun/beep" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, FunAndPerf.SystemBeep(GetStr(body, "kind", "chime")));
                return;
            }

            // ---- Pulse ULTRA (Process Lasso / System Informer / HWiNFO64 / File Locksmith) ----
            if (path == "/api/ultra/probalance" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Ultra.GetProBalanceState());
                return;
            }
            if (path == "/api/ultra/probalance" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool en = false;
                object ev;
                if (body.TryGetValue("enabled", out ev) && ev is bool) en = (bool)ev;
                double thr = 25.0;
                object tv;
                if (body.TryGetValue("thresholdPct", out tv) && tv != null)
                {
                    try { thr = Convert.ToDouble(tv, System.Globalization.CultureInfo.InvariantCulture); }
                    catch { double.TryParse(tv.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out thr); }
                }
                SendJson(req, res, 200, Ultra.SetProBalance(en, thr));
                return;
            }
            if (path == "/api/process/affinity" && req.HttpMethod == "GET")
            {
                int pid = 0; int.TryParse(req.QueryString["pid"] ?? "0", out pid);
                SendJson(req, res, 200, Ultra.GetProcessAffinity(pid));
                return;
            }
            if (path == "/api/process/affinity" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                long mask = 0;
                object mv;
                if (body.TryGetValue("mask", out mv) && mv != null) long.TryParse(mv.ToString(), out mask);
                SendJson(req, res, 200, Ultra.SetProcessAffinity(GetInt(body, "pid", -1), mask));
                return;
            }
            if (path == "/api/process/icon" && req.HttpMethod == "GET")
            {
                TryServeProcessIcon(req, res);
                return;
            }
            if (path == "/api/process/security" && req.HttpMethod == "GET")
            {
                int pid = 0; int.TryParse(req.QueryString["pid"] ?? "0", out pid);
                SendJson(req, res, 200, Ultra.GetProcessSecurity(pid));
                return;
            }
            if (path == "/api/ultra/filelocks" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Ultra.FindFileLocks(GetStr(body, "path", "")));
                return;
            }
            if (path == "/api/ultra/events" && req.HttpMethod == "GET")
            {
                string log = req.QueryString["log"] ?? "Application";
                SendJson(req, res, 200, Ultra.GetRecentEvents(log));
                return;
            }
            if (path == "/api/ultra/hosts" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Ultra.GetHostsFile());
                return;
            }
            if (path == "/api/ultra/winget/scan" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, Ultra.StartWingetScan());
                return;
            }
            if (path == "/api/ultra/winget/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Ultra.GetWingetStatus());
                return;
            }
            if (path == "/api/ultra/export/csv" && req.HttpMethod == "GET")
            {
                string csv = Ultra.BuildCsvReport();
                res.Headers.Add("Content-Disposition", "attachment; filename=\"sysdeck-telemetry.csv\"");
                SendText(req, res, 200, "text/csv; charset=utf-8", csv);
                return;
            }
            if (path == "/api/ultra/history" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Ultra.GetHistorySummary());
                return;
            }
            if (path == "/api/snapshot" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, new Dictionary<string, object>
                {
                    { "metrics", GetMetrics() },
                    { "kernel", Ultra.GetKernelPerf() },
                    { "proBalance", Ultra.GetProBalanceState() }
                });
                return;
            }

            // ---- Universal Laptop Suite (Portable.cs) ----
            if (path == "/api/laptop/health" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Portable.GetLaptopHealthAudit());
                return;
            }
            if (path == "/api/laptop/battery" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Portable.GetBatteryHealth());
                return;
            }
            if (path == "/api/laptop/gpu" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Portable.GetGpuTelemetry());
                return;
            }
            if (path == "/api/laptop/wifi" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Portable.GetWifiInfo());
                return;
            }
            if (path == "/api/laptop/report" && req.HttpMethod == "GET")
            {
                string rep = Portable.BuildHtmlReport();
                res.Headers.Add("Content-Disposition", "attachment; filename=\"sysdeck-laptop-report-" + Environment.MachineName + ".html\"");
                SendText(req, res, 200, "text/html; charset=utf-8", rep);
                return;
            }
            if (path == "/api/laptop/report/open" && req.HttpMethod == "POST")
            {
                string pth = Path.Combine(Path.GetTempPath(), "sysdeck-laptop-report-" + Environment.MachineName + ".html");
                File.WriteAllText(pth, Portable.BuildHtmlReport(), Encoding.UTF8);
                Process.Start(new ProcessStartInfo(pth) { UseShellExecute = true });
                SendJson(req, res, 200, new Dictionary<string, object> { { "ok", true }, { "path", pth }, { "message", "Report opened in browser!" } });
                return;
            }
            if (path == "/api/net/traceroute" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Portable.QuickTraceroute(GetStr(body, "host", "1.1.1.1")));
                return;
            }
            if (path == "/api/net/httpcheck" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, Portable.CheckHttpEndpoint(GetStr(body, "url", "")));
                return;
            }
            if (path == "/api/net/wifiprofiles" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Portable.GetSavedWifiProfiles());
                return;
            }
            if (path == "/api/portable/info" && req.HttpMethod == "GET")
            {
                bool hasEmbeddedUi = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("Pulse.index.html");
                SendJson(req, res, 200, new Dictionary<string, object>
                {
                    { "exePath", Application.ExecutablePath },
                    { "singleFileReady", hasEmbeddedUi },
                    { "arch", Environment.Is64BitProcess ? "64-bit" : "32-bit" },
                    { "os64", Environment.Is64BitOperatingSystem },
                    { "osVersion", GetRealOsVersion() },
                    { "machine", Environment.MachineName }
                });
                return;
            }
            if (path == "/api/sensors" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Sensors.GetLiveSensors());
                return;
            }
            if (path == "/api/power/srum" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, Sensors.GetSrumTopApps());
                return;
            }
            if (path == "/api/power/lab" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, PowerLab.GetLabSnapshot());
                return;
            }
            if (path == "/api/power/trip/reset" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, PowerLab.ResetTrip());
                return;
            }
            if (path == "/api/power/config" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, PowerLab.UpdateConfig(body));
                return;
            }
            if (path == "/api/power/throttle" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, PowerLab.ThrottleProcess(GetInt(body, "pid", -1)));
                return;
            }
            if (path == "/api/power/clear-alerts" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, PowerLab.ClearAlerts());
                return;
            }
            if (path == "/api/power/open-display" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, PowerLab.OpenDisplaySettings());
                return;
            }
            if (path == "/api/net/speedtest/start" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, SpeedTest.Start());
                return;
            }
            if (path == "/api/net/speedtest/cancel" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, SpeedTest.Cancel());
                return;
            }
            if (path == "/api/net/speedtest/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, SpeedTest.GetStatus());
                return;
            }
            if (path == "/api/drivers/scan" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, DriverHub.StartScan());
                return;
            }
            if (path == "/api/drivers/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, DriverHub.GetStatus());
                return;
            }
            if (path == "/api/drivers/catalog-link" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, DriverHub.ResolveCatalogDownload(GetStr(body, "updateId", "")));
                return;
            }
            if (path == "/api/drivers/open-url" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, DriverHub.OpenSafeUrl(GetStr(body, "url", "")));
                return;
            }
            if (path == "/api/drivers/open-oem" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, DriverHub.OpenOemApp());
                return;
            }
            if (path == "/api/drivers/wu-install" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, DriverHub.InstallWuUpdate(GetStr(body, "updateId", "")));
                return;
            }
            if (path == "/api/drivers/auto-update" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                bool incFw = GetBool(body, "includeFirmware", true);
                bool incCat = GetBool(body, "includeCatalog", true);
                bool incWu = GetBool(body, "includeWu", true);
                SendJson(req, res, 200, DriverHub.StartAutoUpdate(incFw, incCat, incWu));
                return;
            }
            if (path == "/api/drivers/catalog-install" && req.HttpMethod == "POST")
            {
                var body = ReadBody(req);
                SendJson(req, res, 200, DriverHub.StartCatalogInstall(GetStr(body, "updateId", "")));
                return;
            }
            if (path == "/api/drivers/reboot" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, DriverHub.RestartComputer());
                return;
            }
            if (path == "/api/drivers/report" && req.HttpMethod == "GET")
            {
                string md = DriverHub.BuildReportMarkdown();
                res.Headers.Add("Content-Disposition", "attachment; filename=\"sysdeck-driver-dock-report-" + Environment.MachineName + ".md\"");
                SendText(req, res, 200, "text/markdown; charset=utf-8", md);
                return;
            }
            if (path == "/api/drivers/report-text" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "filename", "sysdeck-driver-dock-report-" + Environment.MachineName + ".md" },
                    { "markdown", DriverHub.BuildReportMarkdown() }
                });
                return;
            }
            if (path == "/api/ai/status" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, AiAssistant.GetStatus());
                return;
            }
            if (path == "/api/ai/models" && req.HttpMethod == "GET")
            {
                SendJson(req, res, 200, AiAssistant.GetModels());
                return;
            }
            if (path == "/api/ai/warm" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, AiAssistant.Warm(ReadBody(req)));
                return;
            }
            if (path == "/api/ai/ask" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, AiAssistant.Ask(ReadBody(req), _token));
                return;
            }
            if (path == "/api/ai/ask-stream" && req.HttpMethod == "POST")
            {
                AiAssistant.AskStream(ReadBody(req), _token, res);
                return;
            }
            if (path == "/api/ai/upload" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, AiAssistant.SaveAttachment(ReadBody(req), _token));
                return;
            }
            if (path == "/api/ai/cancel" && req.HttpMethod == "POST")
            {
                SendJson(req, res, 200, AiAssistant.CancelActive());
                return;
            }
            if (path.StartsWith("/api/ai/media/") && req.HttpMethod == "GET")
            {
                string fn = Uri.UnescapeDataString(path.Substring("/api/ai/media/".Length));
                AiAssistant.TryServeMedia(res, fn);
                return;
            }

            SendJson(req, res, 404, new Dictionary<string, object> { { "error", "Unknown API route" } });
        }

        public static bool IsProtectedProcess(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            return _protectedProcs.Contains(name);
        }

        public static void NotifyTray(string title, string text, ToolTipIcon icon)
        {
            try
            {
                if (_trayIcon != null && _trayIcon.Visible)
                    _trayIcon.ShowBalloonTip(3500, title, text, icon);
            }
            catch { }
        }

        private static void SetClipboardTextSta(string text)
        {
            Exception err = null;
            var t = new Thread(() =>
            {
                try
                {
                    _lastClipText = text;
                    Clipboard.SetText(text);
                }
                catch (Exception ex) { err = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(2000);
            if (err != null) throw err;
        }

        private static double SampleCpuPercent()
        {
            Native.FILETIME idle, kernel, user;
            if (!Native.GetSystemTimes(out idle, out kernel, out user)) return 0;

            ulong i = idle.ToUInt64();
            ulong k = kernel.ToUInt64();
            ulong u = user.ToUInt64();

            lock (_metricsLock)
            {
                if (!_hasCpuPrev)
                {
                    _prevIdle = i; _prevKernel = k; _prevUser = u;
                    _hasCpuPrev = true;
                    return 0;
                }
                ulong idleD = i - _prevIdle;
                ulong sysD = (k - _prevKernel) + (u - _prevUser);
                _prevIdle = i; _prevKernel = k; _prevUser = u;
                if (sysD == 0) return 0;
                double pct = (double)(sysD - idleD) / sysD * 100.0;
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                return Math.Round(pct, 1);
            }
        }

        private static double[] SampleNetBytesPerSec()
        {
            long recv = 0, sent = 0;
            bool refreshIp = (DateTime.UtcNow - _lastLocalIpUtc).TotalSeconds >= 20.0;
            string foundIp = refreshIp ? "Unavailable" : _cachedLocalIp;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var stats = ni.GetIPv4Statistics();
                    recv += stats.BytesReceived;
                    sent += stats.BytesSent;
                    if (refreshIp && foundIp == "Unavailable")
                    {
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            {
                                foundIp = ua.Address.ToString();
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            lock (_metricsLock)
            {
                if (refreshIp)
                {
                    _cachedLocalIp = foundIp;
                    _lastLocalIpUtc = DateTime.UtcNow;
                }
                DateTime now = DateTime.UtcNow;
                if (_prevNetTime == DateTime.MinValue)
                {
                    _prevBytesRecv = recv; _prevBytesSent = sent; _prevNetTime = now;
                    return new double[] { 0, 0 };
                }
                double dt = (now - _prevNetTime).TotalSeconds;
                if (dt < 0.1) return new double[] { 0, 0 };
                double rRate = (recv >= _prevBytesRecv) ? (recv - _prevBytesRecv) / dt : 0;
                double sRate = (sent >= _prevBytesSent) ? (sent - _prevBytesSent) / dt : 0;
                _prevBytesRecv = recv; _prevBytesSent = sent; _prevNetTime = now;
                return new double[] { Math.Round(rRate, 0), Math.Round(sRate, 0) };
            }
        }

        private static string _osName = null;
        internal static string GetRealOsVersion()
        {
            if (_osName != null) return _osName;
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (key != null)
                    {
                        string prod = (key.GetValue("ProductName") ?? "Windows").ToString();
                        string disp = (key.GetValue("DisplayVersion") ?? "").ToString();
                        string buildStr = (key.GetValue("CurrentBuild") ?? key.GetValue("CurrentBuildNumber") ?? "").ToString();
                        object ubr = key.GetValue("UBR");
                        int buildNum = 0;
                        int.TryParse(buildStr, out buildNum);
                        if (buildNum >= 22000 && prod.Contains("Windows 10"))
                            prod = prod.Replace("Windows 10", "Windows 11");
                        string arch = Environment.Is64BitOperatingSystem
                            ? ((Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "x64").ToUpperInvariant().Contains("ARM") ? "ARM64" : "x64")
                            : "x86";
                        string bFull = ubr != null ? (buildStr + "." + ubr.ToString()) : buildStr;
                        _osName = string.Format("{0}{1} ({2}, build {3})", prod, string.IsNullOrEmpty(disp) ? "" : " " + disp, arch, bFull);
                        return _osName;
                    }
                }
            }
            catch { }
            _osName = Environment.OSVersion.VersionString;
            return _osName;
        }

        private static Dictionary<string, object> GetMetrics()
        {
            double cpu = SampleCpuPercent();
            var mem = new Native.MEMORYSTATUSEX();
            Native.GlobalMemoryStatusEx(mem);
            double memTotalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 2);
            double memUsedGb = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0), 2);
            double memPct = mem.dwMemoryLoad;

            double[] net = SampleNetBytesPerSec();

            var drives = new List<Dictionary<string, object>>();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                    double tot = Math.Round(d.TotalSize / (1024.0 * 1024.0 * 1024.0), 1);
                    double free = Math.Round(d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1);
                    double used = Math.Round(tot - free, 1);
                    double pct = tot > 0 ? Math.Round(used / tot * 100.0, 1) : 0;
                    drives.Add(new Dictionary<string, object>
                    {
                        { "name", d.Name.TrimEnd('\\') },
                        { "label", string.IsNullOrEmpty(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel },
                        { "totalGb", tot },
                        { "usedGb", used },
                        { "freeGb", free },
                        { "pct", pct }
                    });
                }
            }
            catch { }

            var ps = SystemInformation.PowerStatus;
            bool hasBattery = (ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown);
            int batteryPct = hasBattery ? (int)Math.Round(ps.BatteryLifePercent * 100) : -1;
            bool charging = ps.PowerLineStatus == PowerLineStatus.Online;

            ulong uptimeMs = Native.GetTickCount64();
            TimeSpan up = TimeSpan.FromMilliseconds(uptimeMs);
            string uptimeStr = string.Format("{0}d {1}h {2}m", (int)up.TotalDays, up.Hours, up.Minutes);
            if ((int)up.TotalDays == 0) uptimeStr = string.Format("{0}h {1}m", up.Hours, up.Minutes);

            var kernel = Ultra.GetKernelPerf();
            int procCount = 0;
            object kpObj;
            if (kernel != null && kernel.TryGetValue("processes", out kpObj) && kpObj != null)
            {
                try { procCount = Convert.ToInt32(kpObj); } catch { }
            }

            string localIp;
            lock (_metricsLock) localIp = _cachedLocalIp;

            var sensors = Sensors.GetLiveSensors(cpu, net[0] + net[1]);
            PowerLab.UpdateTick(sensors, batteryPct);
            Ultra.RecordSample(cpu, memPct, memUsedGb, net[0], net[1], procCount, batteryPct);

            return new Dictionary<string, object>
            {
                { "host", Environment.MachineName },
                { "user", Environment.UserName },
                { "cpuName", _cpuName },
                { "cores", Environment.ProcessorCount },
                { "coreLoads", Controls.SamplePerCoreCpu() },
                { "os", GetRealOsVersion() },
                { "uptime", uptimeStr },
                { "processCount", procCount },
                { "cpuPct", cpu },
                { "memPct", memPct },
                { "memUsedGb", memUsedGb },
                { "memTotalGb", memTotalGb },
                { "memAvailGb", Math.Round(memTotalGb - memUsedGb, 2) },
                { "netDownBps", net[0] },
                { "netUpBps", net[1] },
                { "localIp", localIp },
                { "hasBattery", hasBattery },
                { "batteryPct", batteryPct },
                { "charging", charging },
                { "drives", drives },
                { "clipCount", GetClipCount() },
                { "isAdmin", Controls.IsElevated() },
                { "caffeine", Controls.GetCaffeine() },
                { "perfMode", FunAndPerf.CurrentMode },
                { "kernel", kernel },
                { "sensors", sensors },
                { "proBalance", Ultra.GetProBalanceState() }
            };
        }

        private static int GetClipCount()
        {
            lock (_clipLock) return _clips.Count;
        }

        private static Dictionary<string, object> GetProcesses(string sort, string filter, bool grouped = false)
        {
            var list = new List<Dictionary<string, object>>();
            DateTime now = DateTime.UtcNow;
            var newSamples = new Dictionary<int, ProcCpuSample>();
            var procs = Process.GetProcesses();
            int cores = Math.Max(1, Environment.ProcessorCount);

            var newMetaCache = new Dictionary<int, ProcMetaCacheEntry>();
            Dictionary<int, ProcMetaCacheEntry> oldMetaCache;
            Dictionary<int, ProcCpuSample> oldSamples;
            lock (_metricsLock)
            {
                oldSamples = _prevProcSamples;
                oldMetaCache = _procMetaCache;
            }

            foreach (var p in procs)
            {
                try
                {
                    int pid = p.Id;
                    if (pid == 0) continue;
                    string name = p.ProcessName;
                    long memBytes = 0;
                    try { memBytes = p.WorkingSet64; } catch { }
                    double memMb = Math.Round(memBytes / (1024.0 * 1024.0), 1);

                    double cpuPct = 0;
                    double cpuSec = 0;
                    try
                    {
                        double totalMs = p.TotalProcessorTime.TotalMilliseconds;
                        cpuSec = totalMs / 1000.0;
                        newSamples[pid] = new ProcCpuSample { TotalMs = totalMs, Time = now };
                        ProcCpuSample prev;
                        if (oldSamples.TryGetValue(pid, out prev))
                        {
                            double dtMs = (now - prev.Time).TotalMilliseconds;
                            if (dtMs > 100 && totalMs >= prev.TotalMs)
                            {
                                cpuPct = (totalMs - prev.TotalMs) / (dtMs * cores) * 100.0;
                                if (cpuPct > 100) cpuPct = 100;
                            }
                        }
                    }
                    catch { }

                    if (!string.IsNullOrEmpty(filter))
                    {
                        if (name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 && pid.ToString().IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }

                    long startTicks = 0;
                    string started = "";
                    string exePath = "";
                    try
                    {
                        DateTime st = p.StartTime;
                        startTicks = st.Ticks;
                        ProcMetaCacheEntry cached;
                        if (oldMetaCache.TryGetValue(pid, out cached) && cached.StartTicks == startTicks)
                        {
                            exePath = cached.ExePath;
                            started = cached.StartedStr;
                        }
                        else
                        {
                            started = st.ToString("HH:mm");
                            try { exePath = p.MainModule.FileName; } catch { }
                        }
                        newMetaCache[pid] = new ProcMetaCacheEntry { StartTicks = startTicks, ExePath = exePath, StartedStr = started };
                    }
                    catch
                    {
                        try { exePath = p.MainModule.FileName; } catch { }
                    }

                    int threads = 0;
                    try { threads = p.Threads.Count; } catch { }

                    string title = "";
                    try { title = p.MainWindowTitle ?? ""; } catch { }

                    list.Add(new Dictionary<string, object>
                    {
                        { "pid", pid },
                        { "iconPid", pid },
                        { "name", name },
                        { "count", 1 },
                        { "title", title },
                        { "memMb", memMb },
                        { "cpuPct", Math.Round(cpuPct, 1) },
                        { "cpuSec", Math.Round(cpuSec, 1) },
                        { "threads", threads },
                        { "started", started },
                        { "path", exePath },
                        { "isProtected", _protectedProcs.Contains(name) },
                        { "suspended", Controls.IsSuspendedByPulse(pid) }
                    });
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            lock (_metricsLock)
            {
                _prevProcSamples = newSamples;
                _procMetaCache.Clear();
                foreach (var kv in newMetaCache) _procMetaCache[kv.Key] = kv.Value;
            }

            var workingList = list;
            if (grouped)
            {
                workingList = list
                    .GroupBy(d => d["name"].ToString(), StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var lead = g.OrderByDescending(d => (double)d["memMb"]).First();
                        int cnt = g.Count();
                        double sumMem = Math.Round(g.Sum(d => (double)d["memMb"]), 1);
                        double sumCpu = Math.Round(Math.Min(100.0, g.Sum(d => (double)d["cpuPct"])), 1);
                        double sumSec = Math.Round(g.Sum(d => (double)d["cpuSec"]), 1);
                        int sumThreads = g.Sum(d => (int)d["threads"]);
                        string winTitle = g.Select(d => d["title"].ToString()).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? "";
                        var iconLead = g.FirstOrDefault(d => !string.IsNullOrEmpty(d["path"].ToString())) ?? lead;
                        string exe = iconLead["path"].ToString();
                        string start = g.Select(d => d["started"].ToString()).Where(s => !string.IsNullOrEmpty(s)).OrderBy(s => s).FirstOrDefault() ?? "";
                        return new Dictionary<string, object>
                        {
                            { "pid", (int)lead["pid"] },
                            { "iconPid", (int)iconLead["pid"] },
                            { "name", lead["name"].ToString() },
                            { "count", cnt },
                            { "title", string.IsNullOrEmpty(winTitle) ? (cnt == 1 ? (string.IsNullOrEmpty(exe) ? "Background process" : exe) : (cnt + " processes")) : winTitle },
                            { "memMb", sumMem },
                            { "cpuPct", sumCpu },
                            { "cpuSec", sumSec },
                            { "threads", sumThreads },
                            { "started", start },
                            { "path", exe },
                            { "isProtected", g.Any(d => (bool)d["isProtected"]) },
                            { "suspended", g.Any(d => (bool)d["suspended"]) }
                        };
                    })
                    .ToList();
            }

            IEnumerable<Dictionary<string, object>> ordered;
            if (sort == "cpu")
                ordered = workingList.OrderByDescending(d => (double)d["cpuPct"]).ThenByDescending(d => (double)d["cpuSec"]).ThenByDescending(d => (double)d["memMb"]);
            else if (sort == "cputime")
                ordered = workingList.OrderByDescending(d => (double)d["cpuSec"]).ThenByDescending(d => (double)d["memMb"]);
            else if (sort == "name")
                ordered = workingList.OrderBy(d => d["name"].ToString(), StringComparer.OrdinalIgnoreCase);
            else if (sort == "pid")
                ordered = workingList.OrderBy(d => (int)d["pid"]);
            else
                ordered = workingList.OrderByDescending(d => (double)d["memMb"]).ThenByDescending(d => (double)d["cpuSec"]);

            var top = ordered.Take(80).ToList();
            return new Dictionary<string, object>
            {
                { "totalCount", procs.Length },
                { "shownCount", top.Count },
                { "grouped", grouped },
                { "groupCount", workingList.Count },
                { "items", top }
            };
        }

        private static void TryServeProcessIcon(HttpListenerRequest req, HttpListenerResponse res)
        {
            int pid = 0;
            int.TryParse(req.QueryString["pid"] ?? "0", out pid);
            string nameHint = (req.QueryString["name"] ?? "").Trim();
            string exePath = "";

            if (pid > 4)
            {
                lock (_metricsLock)
                {
                    ProcMetaCacheEntry cached;
                    if (_procMetaCache.TryGetValue(pid, out cached) && cached != null && !string.IsNullOrEmpty(cached.ExePath))
                    {
                        exePath = cached.ExePath;
                    }
                }
                if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(nameHint))
                {
                    try
                    {
                        using (var p = Process.GetProcessById(pid))
                        {
                            if (string.IsNullOrEmpty(nameHint)) nameHint = p.ProcessName;
                            if (string.IsNullOrEmpty(exePath))
                            {
                                try { exePath = p.MainModule.FileName; } catch { }
                            }
                        }
                    }
                    catch { }
                }
            }

            byte[] pngBytes = null;
            if (!string.IsNullOrEmpty(exePath))
            {
                bool foundInCache = false;
                lock (_iconCacheLock)
                {
                    if (_procIconCache.TryGetValue(exePath, out pngBytes))
                        foundInCache = true;
                }
                if (!foundInCache)
                {
                    try
                    {
                        if (File.Exists(exePath))
                        {
                            using (var ico = Icon.ExtractAssociatedIcon(exePath))
                            {
                                if (ico != null)
                                {
                                    using (var bmp = ico.ToBitmap())
                                    using (var ms = new MemoryStream())
                                    {
                                        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                                        pngBytes = ms.ToArray();
                                    }
                                }
                            }
                        }
                    }
                    catch { pngBytes = null; }

                    lock (_iconCacheLock)
                    {
                        if (_procIconCache.Count >= 256) _procIconCache.Clear();
                        _procIconCache[exePath] = pngBytes ?? new byte[0];
                    }
                }
            }

            res.Headers["Cache-Control"] = "private, max-age=3600";
            if (pngBytes != null && pngBytes.Length > 0)
            {
                res.StatusCode = 200;
                res.ContentType = "image/png";
                res.ContentLength64 = pngBytes.Length;
                using (var os = res.OutputStream) os.Write(pngBytes, 0, pngBytes.Length);
                return;
            }

            byte[] svgBytes = BuildProcessFallbackSvg(nameHint);
            res.StatusCode = 200;
            res.ContentType = "image/svg+xml; charset=utf-8";
            res.ContentLength64 = svgBytes.Length;
            using (var os = res.OutputStream) os.Write(svgBytes, 0, svgBytes.Length);
        }

        private static byte[] BuildProcessFallbackSvg(string rawName)
        {
            string name = string.IsNullOrWhiteSpace(rawName) ? "?" : rawName.Trim();
            string clean = new string(name.Where(c => char.IsLetterOrDigit(c)).ToArray());
            string mono = clean.Length >= 2 ? clean.Substring(0, 2).ToUpperInvariant() : (clean.Length == 1 ? clean.ToUpperInvariant() : "?");
            string[] palette = { "#334155", "#3f3f46", "#1e3a5f", "#3b2f2f", "#1f3a37", "#4338ca", "#0f766e", "#9a3412" };
            int hash = 0;
            foreach (char ch in name.ToLowerInvariant()) hash = unchecked(hash * 31 + ch);
            string bg = palette[Math.Abs(hash) % palette.Length];
            string safeMono = System.Security.SecurityElement.Escape(mono);
            string svg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'>"
                + "<rect width='32' height='32' rx='6' fill='" + bg + "'/>"
                + "<text x='16' y='20.5' text-anchor='middle' font-family='Consolas,monospace' font-size='12' font-weight='700' fill='#f4f1ea'>"
                + safeMono + "</text></svg>";
            return Encoding.UTF8.GetBytes(svg);
        }

        private static Dictionary<string, object> KillProcess(int pid)
        {
            if (pid <= 4)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Cannot terminate critical system process." } };
            if (pid == Process.GetCurrentProcess().Id)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Use Quit SysDeck in the menu to close SysDeck." } };

            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (_protectedProcs.Contains(p.ProcessName))
                        return new Dictionary<string, object> { { "ok", false }, { "message", p.ProcessName + " is a protected Windows process." } };
                    string name = p.ProcessName;
                    p.Kill();
                    return new Dictionary<string, object> { { "ok", true }, { "message", "Terminated " + name + " (PID " + pid + ")." } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Failed: " + ex.Message } };
            }
        }

        private static Dictionary<string, object> GetNetworkPorts()
        {
            var pidNames = new Dictionary<int, string>();
            foreach (var p in Process.GetProcesses())
            {
                try { pidNames[p.Id] = p.ProcessName; } catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            var items = new List<Dictionary<string, object>>();
            try
            {
                var psi = new ProcessStartInfo("netstat.exe", "-ano -p TCP")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(3000);
                    var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    var seen = new HashSet<string>();
                    foreach (var line in lines)
                    {
                        var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 5 || parts[0] != "TCP") continue;
                        string local = parts[1];
                        string remote = parts[2];
                        string state = parts[3];
                        int pid;
                        if (!int.TryParse(parts[4], out pid)) continue;
                        if (state != "LISTENING" && state != "ESTABLISHED") continue;

                        int colonIdx = local.LastIndexOf(':');
                        int port = 0;
                        string localAddr = local;
                        if (colonIdx > 0)
                        {
                            localAddr = local.Substring(0, colonIdx);
                            int.TryParse(local.Substring(colonIdx + 1), out port);
                        }

                        string key = state + "|" + local + "|" + pid;
                        if (state == "LISTENING" && !seen.Add(key)) continue;

                        string pname = pidNames.ContainsKey(pid) ? pidNames[pid] : "PID " + pid;
                        items.Add(new Dictionary<string, object>
                        {
                            { "proto", "TCP" },
                            { "localAddr", localAddr },
                            { "port", port },
                            { "remote", remote },
                            { "state", state },
                            { "pid", pid },
                            { "process", pname },
                            { "isProtected", _protectedProcs.Contains(pname) || pid == Process.GetCurrentProcess().Id }
                        });
                    }
                }
            }
            catch { }

            var ordered = items
                .OrderBy(i => i["state"].ToString() == "LISTENING" ? 0 : 1)
                .ThenBy(i => (int)i["port"])
                .Take(120)
                .ToList();

            var adapters = new List<Dictionary<string, object>>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string ip = "";
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) { ip = ua.Address.ToString(); break; }
                    adapters.Add(new Dictionary<string, object>
                    {
                        { "name", ni.Name },
                        { "desc", ni.Description },
                        { "speedMbps", Math.Round(ni.Speed / 1000000.0, 0) },
                        { "ip", ip }
                    });
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "adapters", adapters },
                { "connections", ordered }
            };
        }

        private static Dictionary<string, object> GetDiskTargets()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var targets = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { { "label", "Downloads" }, { "path", Path.Combine(home, "Downloads") } },
                new Dictionary<string, object> { { "label", "Desktop" }, { "path", Environment.GetFolderPath(Environment.SpecialFolder.Desktop) } },
                new Dictionary<string, object> { { "label", "Documents" }, { "path", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) } },
                new Dictionary<string, object> { { "label", "Videos" }, { "path", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) } },
                new Dictionary<string, object> { { "label", "Pictures" }, { "path", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) } },
                new Dictionary<string, object> { { "label", "Temp Folder" }, { "path", Path.GetTempPath().TrimEnd('\\') } },
                new Dictionary<string, object> { { "label", "Home Folder" }, { "path", home } }
            };
            targets = targets.Where(t => Directory.Exists(t["path"].ToString())).ToList();
            return new Dictionary<string, object> { { "targets", targets } };
        }

        private static string CategorizeExt(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            switch (ext)
            {
                case ".mp4": case ".mkv": case ".avi": case ".mov": case ".webm": case ".wmv": return "Video";
                case ".jpg": case ".jpeg": case ".png": case ".gif": case ".webp": case ".bmp": case ".svg": case ".psd": case ".heic": return "Images";
                case ".mp3": case ".wav": case ".flac": case ".m4a": case ".ogg": case ".aac": return "Audio";
                case ".zip": case ".rar": case ".7z": case ".tar": case ".gz": case ".iso": return "Archives";
                case ".exe": case ".msi": case ".msix": case ".appx": case ".dmg": return "Installers";
                case ".pdf": case ".doc": case ".docx": case ".xls": case ".xlsx": case ".ppt": case ".pptx": case ".txt": case ".csv": return "Documents";
                case ".cs": case ".js": case ".ts": case ".py": case ".json": case ".html": case ".css": case ".go": case ".rs": case ".cpp": case ".h": case ".java": case ".md": return "Code";
                default: return "Other";
            }
        }

        private static void StartDiskScan(string rootPath)
        {
            lock (_scanLock)
            {
                if (_scanRunning) return;
                _scanRunning = true;
                _scanProgress = "Scanning " + rootPath + "...";
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    long totalBytes = 0;
                    int fileCount = 0;
                    int dirCount = 0;
                    var catBytes = new Dictionary<string, long>();
                    var topSubBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    var allTopFiles = new List<Dictionary<string, object>>();
                    long minTrackSize = 0;

                    string normRoot = Path.GetFullPath(rootPath).TrimEnd('\\');
                    var stack = new Stack<string>();
                    stack.Push(normRoot);

                    while (stack.Count > 0 && sw.ElapsedMilliseconds < 25000)
                    {
                        string cur = stack.Pop();
                        dirCount++;
                        if (dirCount % 120 == 0)
                        {
                            lock (_scanLock) _scanProgress = string.Format("Scanned {0:n0} files ({1})...", fileCount, FormatBytes(totalBytes));
                        }

                        string bucketName = "(Root files)";
                        if (!cur.Equals(normRoot, StringComparison.OrdinalIgnoreCase) && cur.Length > normRoot.Length + 1)
                        {
                            string rel = cur.Substring(normRoot.Length + 1);
                            int sep = rel.IndexOf('\\');
                            bucketName = sep > 0 ? rel.Substring(0, sep) : rel;
                        }

                        try
                        {
                            foreach (var file in Directory.GetFiles(cur))
                            {
                                try
                                {
                                    var fi = new FileInfo(file);
                                    long sz = fi.Length;
                                    totalBytes += sz;
                                    fileCount++;

                                    string cat = CategorizeExt(fi.Extension);
                                    if (!catBytes.ContainsKey(cat)) catBytes[cat] = 0;
                                    catBytes[cat] += sz;

                                    if (!topSubBytes.ContainsKey(bucketName)) topSubBytes[bucketName] = 0;
                                    topSubBytes[bucketName] += sz;

                                    if (allTopFiles.Count < 60 || sz > minTrackSize)
                                    {
                                        allTopFiles.Add(new Dictionary<string, object>
                                        {
                                            { "name", fi.Name },
                                            { "path", fi.FullName },
                                            { "sizeBytes", sz },
                                            { "sizeText", FormatBytes(sz) },
                                            { "category", cat },
                                            { "modified", fi.LastWriteTime.ToString("yyyy-MM-dd") }
                                        });
                                        if (allTopFiles.Count > 80)
                                        {
                                            allTopFiles = allTopFiles.OrderByDescending(f => (long)f["sizeBytes"]).Take(40).ToList();
                                            minTrackSize = (long)allTopFiles[allTopFiles.Count - 1]["sizeBytes"];
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                        catch { }

                        try
                        {
                            foreach (var sub in Directory.GetDirectories(cur))
                            {
                                try
                                {
                                    var attr = File.GetAttributes(sub);
                                    if ((attr & FileAttributes.ReparsePoint) != 0) continue; // skip junctions/symlinks
                                    stack.Push(sub);
                                }
                                catch { }
                            }
                        }
                        catch { }
                    }

                    var categories = catBytes.OrderByDescending(kv => kv.Value).Select(kv => new Dictionary<string, object>
                    {
                        { "name", kv.Key },
                        { "bytes", kv.Value },
                        { "sizeText", FormatBytes(kv.Value) },
                        { "pct", totalBytes > 0 ? Math.Round(kv.Value * 100.0 / totalBytes, 1) : 0 }
                    }).ToList();

                    var folders = topSubBytes.OrderByDescending(kv => kv.Value).Take(12).Select(kv => new Dictionary<string, object>
                    {
                        { "name", kv.Key },
                        { "path", kv.Key == "(Root files)" ? normRoot : Path.Combine(normRoot, kv.Key) },
                        { "bytes", kv.Value },
                        { "sizeText", FormatBytes(kv.Value) },
                        { "pct", totalBytes > 0 ? Math.Round(kv.Value * 100.0 / totalBytes, 1) : 0 }
                    }).ToList();

                    var biggest = allTopFiles.OrderByDescending(f => (long)f["sizeBytes"]).Take(25).ToList();

                    var result = new Dictionary<string, object>
                    {
                        { "root", normRoot },
                        { "totalBytes", totalBytes },
                        { "totalText", FormatBytes(totalBytes) },
                        { "fileCount", fileCount },
                        { "dirCount", dirCount },
                        { "elapsedMs", sw.ElapsedMilliseconds },
                        { "truncated", stack.Count > 0 },
                        { "categories", categories },
                        { "folders", folders },
                        { "files", biggest }
                    };

                    lock (_scanLock)
                    {
                        _lastScanResult = result;
                        _scanRunning = false;
                        _scanProgress = "Done";
                    }
                }
                catch (Exception ex)
                {
                    lock (_scanLock)
                    {
                        _scanRunning = false;
                        _scanProgress = "Error: " + ex.Message;
                    }
                }
            });
        }

        private static Dictionary<string, object> MoveToRecycleBin(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "message", "File does not exist." } };
            try
            {
                string name = Path.GetFileName(path);
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                return new Dictionary<string, object> { { "ok", true }, { "message", "Moved \"" + name + "\" to Recycle Bin." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not recycle file: " + ex.Message } };
            }
        }

        private static Dictionary<string, object> GetCleanupInfo()
        {
            var rb = new Native.SHQUERYRBINFO();
            rb.cbSize = Marshal.SizeOf(typeof(Native.SHQUERYRBINFO));
            long rbSize = 0, rbItems = 0;
            try
            {
                if (Native.SHQueryRecycleBin(null, ref rb) == 0)
                {
                    rbSize = rb.i64Size;
                    rbItems = rb.i64NumItems;
                }
            }
            catch { }

            long tempSize = 0;
            int tempFiles = 0;
            string tempDir = Path.GetTempPath();
            try
            {
                DateTime cutoff = DateTime.Now.AddHours(-24);
                foreach (var f in Directory.GetFiles(tempDir, "*", System.IO.SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.LastWriteTime < cutoff) { tempSize += fi.Length; tempFiles++; }
                    }
                    catch { }
                }
                foreach (var d in Directory.GetDirectories(tempDir))
                {
                    try
                    {
                        foreach (var f in Directory.GetFiles(d, "*", System.IO.SearchOption.AllDirectories))
                        {
                            try
                            {
                                var fi = new FileInfo(f);
                                if (fi.LastWriteTime < cutoff) { tempSize += fi.Length; tempFiles++; }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "recycleBytes", rbSize },
                { "recycleText", FormatBytes(rbSize) },
                { "recycleItems", rbItems },
                { "tempBytes", tempSize },
                { "tempText", FormatBytes(tempSize) },
                { "tempFiles", tempFiles }
            };
        }

        private static Dictionary<string, object> CleanTempFolder()
        {
            long freed = 0;
            int deleted = 0, skipped = 0;
            string tempDir = Path.GetTempPath();
            DateTime cutoff = DateTime.Now.AddHours(-24);

            try
            {
                foreach (var f in Directory.GetFiles(tempDir, "*", System.IO.SearchOption.AllDirectories))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.LastWriteTime >= cutoff) continue;
                        long sz = fi.Length;
                        fi.Delete();
                        freed += sz;
                        deleted++;
                    }
                    catch { skipped++; }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "freedBytes", freed },
                { "freedText", FormatBytes(freed) },
                { "deleted", deleted },
                { "skipped", skipped },
                { "message", string.Format("Cleaned {0} old temp files ({1} freed, {2} in use skipped).", deleted, FormatBytes(freed), skipped) }
            };
        }

        private static Dictionary<string, object> FlushDns()
        {
            try
            {
                var psi = new ProcessStartInfo("ipconfig.exe", "/flushdns")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    return new Dictionary<string, object> { { "ok", p.ExitCode == 0 }, { "message", "DNS Resolver Cache flushed successfully." } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        private static string BuildSystemSummaryText()
        {
            var m = GetMetrics();
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("=== SysDeck System Summary ===");
            sb.AppendLine("Host: " + m["host"] + " (" + m["user"] + ")");
            sb.AppendLine("OS: " + m["os"]);
            sb.AppendLine("CPU: " + m["cpuName"] + " (" + m["cores"] + " logical cores) — " + Convert.ToDouble(m["cpuPct"]).ToString("0.0", ic) + "%");
            sb.AppendLine("RAM: " + Convert.ToDouble(m["memUsedGb"]).ToString("0.00", ic) + " / " + Convert.ToDouble(m["memTotalGb"]).ToString("0.00", ic) + " GB (" + Convert.ToDouble(m["memPct"]).ToString("0.#", ic) + "%)");
            sb.AppendLine("Uptime: " + m["uptime"] + " | Processes: " + m["processCount"]);
            sb.AppendLine("Local IP: " + m["localIp"]);
            foreach (var d in (List<Dictionary<string, object>>)m["drives"])
                sb.AppendLine("Disk " + d["name"] + ": " + Convert.ToDouble(d["usedGb"]).ToString("0.0", ic) + " / " + Convert.ToDouble(d["totalGb"]).ToString("0.0", ic) + " GB (" + Convert.ToDouble(d["pct"]).ToString("0.0", ic) + "%)");
            return sb.ToString();
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.0") + " MB";
            double gb = mb / 1024.0;
            return gb.ToString("0.00") + " GB";
        }

        private static bool ClientAcceptsGzip(HttpListenerRequest req)
        {
            if (req == null) return false;
            string ae = req.Headers["Accept-Encoding"];
            return !string.IsNullOrEmpty(ae) && ae.IndexOf("gzip", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static byte[] CompressGzip(byte[] data)
        {
            using (var ms = new MemoryStream())
            {
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
                {
                    gz.Write(data, 0, data.Length);
                }
                return ms.ToArray();
            }
        }

        private static bool TryGetCachedIndexBytes(out byte[] rawBytes, out byte[] gzBytes)
        {
            rawBytes = null;
            gzBytes = null;
            string indexPath = Path.Combine(_uiDir, "index.html");
            bool existsOnDisk = File.Exists(indexPath);
            DateTime mtime = existsOnDisk ? File.GetLastWriteTimeUtc(indexPath) : DateTime.MinValue;
            string exePath = Application.ExecutablePath;
            DateTime exeMtime = File.Exists(exePath) ? File.GetLastWriteTimeUtc(exePath) : DateTime.MinValue;
            bool hasEmbedded = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceInfo("Pulse.index.html") != null;
            bool useDisk = existsOnDisk && (!hasEmbedded || mtime > exeMtime.AddSeconds(2));

            lock (_uiCacheLock)
            {
                if (_uiHtmlBytes != null && _uiCacheFromDisk == useDisk && (!useDisk || _uiCacheMtimeUtc == mtime))
                {
                    rawBytes = _uiHtmlBytes;
                    gzBytes = _uiHtmlGzipBytes;
                    return true;
                }

                string html = null;
                if (useDisk)
                {
                    html = File.ReadAllText(indexPath, Encoding.UTF8);
                }
                else
                {
                    using (var rs = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Pulse.index.html"))
                    {
                        if (rs != null)
                        {
                            using (var sr = new StreamReader(rs, Encoding.UTF8)) html = sr.ReadToEnd();
                        }
                    }
                    if (html == null && existsOnDisk)
                        html = File.ReadAllText(indexPath, Encoding.UTF8);
                }
                if (html == null) return false;

                html = html.Replace("__PULSE_TOKEN__", _token);
                rawBytes = Encoding.UTF8.GetBytes(html);
                try { gzBytes = CompressGzip(rawBytes); } catch { gzBytes = null; }
                _uiHtmlBytes = rawBytes;
                _uiHtmlGzipBytes = gzBytes;
                _uiCacheFromDisk = useDisk;
                _uiCacheMtimeUtc = mtime;
                return true;
            }
        }

        private static void SendJson(HttpListenerResponse res, int status, object payload)
        {
            string s = _json.Serialize(payload);
            SendText(res, status, "application/json; charset=utf-8", s);
        }

        private static void SendJson(HttpListenerRequest req, HttpListenerResponse res, int status, object payload)
        {
            string s = _json.Serialize(payload);
            SendText(req, res, status, "application/json; charset=utf-8", s);
        }

        private static void SendText(HttpListenerResponse res, int status, string contentType, string content)
        {
            SendText(null, res, status, contentType, content);
        }

        private static void SendText(HttpListenerRequest req, HttpListenerResponse res, int status, string contentType, string content)
        {
            byte[] buf = Encoding.UTF8.GetBytes(content);
            if (req != null && buf.Length > 8192 && ClientAcceptsGzip(req))
            {
                try
                {
                    byte[] gz = CompressGzip(buf);
                    if (gz.Length < buf.Length)
                    {
                        res.Headers["Content-Encoding"] = "gzip";
                        buf = gz;
                    }
                }
                catch { }
            }
            res.StatusCode = status;
            res.ContentType = contentType;
            res.ContentLength64 = buf.Length;
            using (var os = res.OutputStream)
            {
                os.Write(buf, 0, buf.Length);
            }
        }
    }
}
