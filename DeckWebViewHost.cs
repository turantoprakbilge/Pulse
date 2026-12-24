using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DeckWebViewSupport
{
    internal sealed class DeckHostOptions
    {
        public string AppId;
        public string DisplayName;
        public string WindowTitle;
        public string DataSubFolder;
        public string IconPath;
        public string IconResourceName;
        public string ExePath;
        public int DefaultWidth = 1420;
        public int DefaultHeight = 900;
        public int MinWidth = 900;
        public int MinHeight = 600;
        public string AccentHex = "#d97706";
        public bool HideOnClose = true;
        public string[] ExtraAllowedHosts = new string[0];
        public Action<string> Log;
    }

    internal static class WebView2Bootstrap
    {
        private const string SdkVersion = "1.0.4402.50";
        private static readonly object _initLock = new object();
        private static bool _installed = false;
        private static string _extractDir = null;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        public static bool EnsureInstalled(string dataSubFolder, Action<string> log)
        {
            lock (_initLock)
            {
                if (_installed) return true;
                try
                {
                    string arch = IntPtr.Size == 8 ? "x64" : "x86";
                    string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string targetDir = Path.Combine(localApp, dataSubFolder, "webview2", SdkVersion, arch);
                    Directory.CreateDirectory(targetDir);

                    ExtractIfNeeded("DeckWV2.Microsoft.Web.WebView2.Core.dll", Path.Combine(targetDir, "Microsoft.Web.WebView2.Core.dll"));
                    ExtractIfNeeded("DeckWV2.Microsoft.Web.WebView2.WinForms.dll", Path.Combine(targetDir, "Microsoft.Web.WebView2.WinForms.dll"));
                    ExtractIfNeeded("DeckWV2." + arch + ".WebView2Loader.dll", Path.Combine(targetDir, "WebView2Loader.dll"));

                    _extractDir = targetDir;
                    try { SetDllDirectory(targetDir); } catch { }

                    AppDomain.CurrentDomain.AssemblyResolve += ResolveWebView2Assembly;
                    ConfigureLoaderFolderNoInline(targetDir);
                    _installed = true;
                    return true;
                }
                catch (Exception ex)
                {
                    if (log != null) log("WebView2Bootstrap failed: " + ex);
                    return false;
                }
            }
        }

        private static Assembly ResolveWebView2Assembly(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(_extractDir)) return null;
            try
            {
                string shortName = new AssemblyName(args.Name).Name;
                if (string.Equals(shortName, "Microsoft.Web.WebView2.Core", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(shortName, "Microsoft.Web.WebView2.WinForms", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(_extractDir, shortName + ".dll");
                    if (File.Exists(candidate))
                    {
                        return Assembly.LoadFrom(candidate);
                    }
                }
            }
            catch { }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ConfigureLoaderFolderNoInline(string folder)
        {
            try { CoreWebView2Environment.SetLoaderDllFolderPath(folder); } catch { }
        }

        private static void ExtractIfNeeded(string resourceName, string destPath)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(resourceName))
            {
                if (s == null)
                {
                    if (File.Exists(destPath)) return;
                    throw new FileNotFoundException("Embedded resource missing: " + resourceName);
                }
                if (File.Exists(destPath))
                {
                    try
                    {
                        FileInfo fi = new FileInfo(destPath);
                        if (fi.Length == s.Length) return;
                    }
                    catch { }
                }
                string tmp = destPath + "." + Process.GetCurrentProcess().Id + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buf = new byte[65536];
                    int read;
                    while ((read = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, read);
                    }
                }
                try
                {
                    if (File.Exists(destPath)) File.Delete(destPath);
                    File.Move(tmp, destPath);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    if (!File.Exists(destPath)) throw;
                }
            }
        }
    }

    internal static class DeckWebViewHost
    {
        private static readonly object _hostLock = new object();
        private static DeckHostOptions _options;
        private static Form _uiDispatcher;
        private static bool _configured = false;
        private static volatile bool _disposed = false;
        private static object _formObj = null;

        public static void Configure(DeckHostOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            lock (_hostLock)
            {
                _options = options;
                _disposed = false;
                if (_uiDispatcher == null || _uiDispatcher.IsDisposed)
                {
                    _uiDispatcher = new Form();
                    _uiDispatcher.ShowInTaskbar = false;
                    _uiDispatcher.FormBorderStyle = FormBorderStyle.None;
                    _uiDispatcher.Opacity = 0;
                    _uiDispatcher.Size = new Size(1, 1);
                    _uiDispatcher.Location = new Point(-32000, -32000);
                    IntPtr unused = _uiDispatcher.Handle;
                    GC.KeepAlive(unused);
                }
                _configured = true;
            }
        }

        public static void ShowLoading(string statusText)
        {
            RunOnUi(delegate
            {
                if (_disposed || !_configured) return;
                if (!WebView2Bootstrap.EnsureInstalled(_options.DataSubFolder, _options.Log))
                {
                    MessageBox.Show(
                        _options.DisplayName + " yerel pencere motoru (WebView2) hazırlanamadı.",
                        _options.DisplayName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error
                    );
                    return;
                }
                ShowLoadingNoInline(statusText);
            });
        }

        public static void ShowUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            RunOnUi(delegate
            {
                if (_disposed || !_configured) return;
                if (!WebView2Bootstrap.EnsureInstalled(_options.DataSubFolder, _options.Log))
                {
                    MessageBox.Show(
                        _options.DisplayName + " yerel pencere motoru (WebView2) hazırlanamadı.",
                        _options.DisplayName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error
                    );
                    return;
                }
                ShowUrlNoInline(url);
            });
        }

        public static void BringToFront()
        {
            RunOnUi(delegate
            {
                if (_disposed || !_configured || _formObj == null) return;
                BringToFrontNoInline();
            });
        }

        public static void DisposeHost()
        {
            _disposed = true;
            try
            {
                if (_uiDispatcher != null && !_uiDispatcher.IsDisposed && _uiDispatcher.IsHandleCreated)
                {
                    if (_uiDispatcher.InvokeRequired)
                    {
                        _uiDispatcher.Invoke((MethodInvoker)DisposeHostCore);
                    }
                    else
                    {
                        DisposeHostCore();
                    }
                }
                else
                {
                    DisposeHostCore();
                }
            }
            catch { }
        }

        private static void DisposeHostCore()
        {
            if (_formObj != null)
            {
                try { DisposeFormNoInline(); } catch { }
                _formObj = null;
            }
            if (_uiDispatcher != null)
            {
                try
                {
                    if (!_uiDispatcher.IsDisposed) _uiDispatcher.Dispose();
                }
                catch { }
                _uiDispatcher = null;
            }
        }

        private static void RunOnUi(Action action)
        {
            Form d;
            lock (_hostLock)
            {
                d = _uiDispatcher;
            }
            if (d == null || d.IsDisposed)
            {
                try { action(); } catch { }
                return;
            }
            if (d.InvokeRequired)
            {
                try { d.BeginInvoke((MethodInvoker)delegate { action(); }); } catch { }
            }
            else
            {
                try { action(); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static NativeWebViewForm EnsureFormNoInline()
        {
            NativeWebViewForm f = _formObj as NativeWebViewForm;
            if (f == null || f.IsDisposed)
            {
                f = new NativeWebViewForm(_options);
                _formObj = f;
            }
            return f;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ShowLoadingNoInline(string statusText)
        {
            NativeWebViewForm f = EnsureFormNoInline();
            f.ShowLoading(statusText);
            f.ActivateWindow();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ShowUrlNoInline(string url)
        {
            NativeWebViewForm f = EnsureFormNoInline();
            f.NavigateToAppUrl(url);
            f.ActivateWindow();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BringToFrontNoInline()
        {
            NativeWebViewForm f = _formObj as NativeWebViewForm;
            if (f != null && !f.IsDisposed)
            {
                f.ActivateWindow();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DisposeFormNoInline()
        {
            NativeWebViewForm f = _formObj as NativeWebViewForm;
            if (f != null && !f.IsDisposed)
            {
                f.ForceClose();
            }
        }
    }

    internal sealed class NativeWebViewForm : Form
    {
        private const int WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const int ICON_SMALL2 = 2;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const int SM_CXICON = 11;
        private const int SM_CXSMICON = 49;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore propertyStore);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            [PreserveSig] int Commit();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
            public PROPERTYKEY(Guid f, uint p) { fmtid = f; pid = p; }
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptr;
        }

        private static readonly Guid AppUserModelGuid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static readonly PROPERTYKEY PKEY_RelaunchCommand = new PROPERTYKEY(AppUserModelGuid, 2);
        private static readonly PROPERTYKEY PKEY_RelaunchIconResource = new PROPERTYKEY(AppUserModelGuid, 3);
        private static readonly PROPERTYKEY PKEY_RelaunchDisplayName = new PROPERTYKEY(AppUserModelGuid, 4);
        private static readonly PROPERTYKEY PKEY_AppUserModelID = new PROPERTYKEY(AppUserModelGuid, 5);

        private readonly DeckHostOptions _options;
        private readonly string _appDataDir;
        private readonly string _stateFile;
        private readonly string _effectiveIconPath;
        private WebView2 _webView;
        private bool _wvReady = false;
        private bool _wvInitializing = false;
        private bool _allowClose = false;
        private string _pendingUrl = null;
        private string _pendingSplashStatus = null;
        private string _currentAppOrigin = null;
        private string _lastNavigatedUrl = null;
        private IntPtr _hIconBig = IntPtr.Zero;
        private IntPtr _hIconSmall = IntPtr.Zero;
        private Timer _saveTimer;
        private bool _restoredMaximized = false;

        public NativeWebViewForm(DeckHostOptions options)
        {
            _options = options;
            _appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                options.DataSubFolder
            );
            try { Directory.CreateDirectory(_appDataDir); } catch { }
            _stateFile = Path.Combine(_appDataDir, "window-state.txt");
            _effectiveIconPath = EnsureIconFile(options);

            this.Text = !string.IsNullOrEmpty(options.WindowTitle) ? options.WindowTitle : options.DisplayName;
            this.Name = options.DisplayName;
            this.AutoScaleMode = AutoScaleMode.None;
            this.MinimumSize = new Size(options.MinWidth, options.MinHeight);
            this.StartPosition = FormStartPosition.Manual;
            this.KeyPreview = false;

            bool isDark = IsSystemDarkTheme();
            Color bg = isDark ? Color.FromArgb(15, 15, 14) : Color.FromArgb(242, 238, 228);
            this.BackColor = bg;

            try
            {
                if (!string.IsNullOrEmpty(_effectiveIconPath) && File.Exists(_effectiveIconPath))
                {
                    this.Icon = new Icon(_effectiveIconPath);
                }
                else if (!string.IsNullOrEmpty(options.ExePath) && File.Exists(options.ExePath))
                {
                    this.Icon = Icon.ExtractAssociatedIcon(options.ExePath);
                }
            }
            catch { }

            ApplyInitialBounds();

            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;
            _webView.DefaultBackgroundColor = bg;
            this.Controls.Add(_webView);

            _saveTimer = new Timer();
            _saveTimer.Interval = 500;
            _saveTimer.Tick += delegate
            {
                _saveTimer.Stop();
                SaveWindowState();
            };

            this.Resize += delegate { ScheduleSaveState(); };
            this.Move += delegate { ScheduleSaveState(); };
            this.FormClosing += HandleFormClosing;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            InitWebViewAsync();
        }

        private string EnsureIconFile(DeckHostOptions options)
        {
            if (!string.IsNullOrEmpty(options.IconPath) && File.Exists(options.IconPath))
            {
                return options.IconPath;
            }
            if (!string.IsNullOrEmpty(options.IconResourceName))
            {
                string fallback = Path.Combine(_appDataDir, "app-icon.ico");
                try
                {
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(options.IconResourceName))
                    {
                        if (s != null)
                        {
                            bool write = true;
                            if (File.Exists(fallback))
                            {
                                try { write = new FileInfo(fallback).Length != s.Length; } catch { }
                            }
                            if (write)
                            {
                                using (FileStream fs = new FileStream(fallback, FileMode.Create, FileAccess.Write, FileShare.Read))
                                {
                                    byte[] buf = new byte[16384];
                                    int r;
                                    while ((r = s.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, r);
                                }
                            }
                            return fallback;
                        }
                    }
                }
                catch { }
            }
            return options.IconPath;
        }

        private static bool IsSystemDarkTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("AppsUseLightTheme");
                        if (v != null)
                        {
                            return Convert.ToInt32(v) == 0;
                        }
                    }
                }
            }
            catch { }
            return true;
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
            {
                try
                {
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke((MethodInvoker)ApplyThemeChrome);
                    }
                }
                catch { }
            }
        }

        private void ApplyThemeChrome()
        {
            bool isDark = IsSystemDarkTheme();
            Color bg = isDark ? Color.FromArgb(15, 15, 14) : Color.FromArgb(242, 238, 228);
            this.BackColor = bg;
            if (_webView != null && !_webView.IsDisposed)
            {
                try { _webView.DefaultBackgroundColor = bg; } catch { }
            }
            if (this.IsHandleCreated)
            {
                int val = isDark ? 1 : 0;
                try
                {
                    if (DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, 4) != 0)
                    {
                        DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref val, 4);
                    }
                }
                catch { }
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyAppUserModelProperties();
            ApplyThemeChrome();
            ApplyNativeHiDpiIcons();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            ApplyNativeHiDpiIcons();
        }

        private void ApplyNativeHiDpiIcons()
        {
            if (!this.IsHandleCreated || string.IsNullOrEmpty(_effectiveIconPath) || !File.Exists(_effectiveIconPath)) return;
            try
            {
                uint dpi = 96;
                try { dpi = GetDpiForWindow(this.Handle); } catch { }
                if (dpi < 72 || dpi > 480) dpi = 96;

                int bigSz = SafeMetricForDpi(SM_CXICON, dpi);
                int smallSz = SafeMetricForDpi(SM_CXSMICON, dpi);

                IntPtr newBig = LoadImage(IntPtr.Zero, _effectiveIconPath, IMAGE_ICON, bigSz, bigSz, LR_LOADFROMFILE);
                IntPtr newSmall = LoadImage(IntPtr.Zero, _effectiveIconPath, IMAGE_ICON, smallSz, smallSz, LR_LOADFROMFILE);

                if (newBig != IntPtr.Zero)
                {
                    SendMessage(this.Handle, WM_SETICON, new IntPtr(ICON_BIG), newBig);
                    if (_hIconBig != IntPtr.Zero) DestroyIcon(_hIconBig);
                    _hIconBig = newBig;
                }
                if (newSmall != IntPtr.Zero)
                {
                    SendMessage(this.Handle, WM_SETICON, new IntPtr(ICON_SMALL), newSmall);
                    SendMessage(this.Handle, WM_SETICON, new IntPtr(ICON_SMALL2), newSmall);
                    if (_hIconSmall != IntPtr.Zero) DestroyIcon(_hIconSmall);
                    _hIconSmall = newSmall;
                }
            }
            catch { }
        }

        private static int SafeMetricForDpi(int idx, uint dpi)
        {
            try
            {
                int v = GetSystemMetricsForDpi(idx, dpi);
                if (v >= 16) return v;
            }
            catch { }
            try
            {
                int v = GetSystemMetrics(idx);
                if (v >= 16) return v;
            }
            catch { }
            return idx == SM_CXICON ? (int)Math.Round(32.0 * dpi / 96.0) : (int)Math.Round(16.0 * dpi / 96.0);
        }

        private void ApplyAppUserModelProperties()
        {
            if (!this.IsHandleCreated) return;
            IPropertyStore store = null;
            try
            {
                Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                if (SHGetPropertyStoreForWindow(this.Handle, ref iid, out store) == 0 && store != null)
                {
                    if (!string.IsNullOrEmpty(_options.AppId))
                        SetPropString(store, PKEY_AppUserModelID, _options.AppId);
                    if (!string.IsNullOrEmpty(_options.ExePath))
                        SetPropString(store, PKEY_RelaunchCommand, "\"" + _options.ExePath + "\"");
                    if (!string.IsNullOrEmpty(_options.DisplayName))
                        SetPropString(store, PKEY_RelaunchDisplayName, _options.DisplayName);
                    if (!string.IsNullOrEmpty(_effectiveIconPath) && File.Exists(_effectiveIconPath))
                        SetPropString(store, PKEY_RelaunchIconResource, _effectiveIconPath + ",0");
                    store.Commit();
                }
            }
            catch { }
            finally
            {
                if (store != null)
                {
                    try { Marshal.ReleaseComObject(store); } catch { }
                }
            }
        }

        private static void SetPropString(IPropertyStore store, PROPERTYKEY key, string value)
        {
            PROPVARIANT pv = new PROPVARIANT();
            pv.vt = 31; // VT_LPWSTR
            pv.ptr = Marshal.StringToCoTaskMemUni(value);
            try { store.SetValue(ref key, ref pv); }
            finally { PropVariantClear(ref pv); }
        }

        private static double GetSystemDpiScale()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi >= 72 && dpi <= 480) return dpi / 96.0;
            }
            catch { }
            return 1.0;
        }

        private void ApplyInitialBounds()
        {
            double scale = GetSystemDpiScale();
            int minW = (int)Math.Round(_options.MinWidth * scale);
            int minH = (int)Math.Round(_options.MinHeight * scale);
            int prefW = (int)Math.Round(_options.DefaultWidth * scale);
            int prefH = (int)Math.Round(_options.DefaultHeight * scale);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            minW = Math.Min(minW, (int)(wa.Width * 0.85));
            minH = Math.Min(minH, (int)(wa.Height * 0.85));
            this.MinimumSize = new Size(Math.Max(480, minW), Math.Max(360, minH));

            int w = Math.Min(prefW, (int)(wa.Width * 0.92));
            int h = Math.Min(prefH, (int)(wa.Height * 0.92));
            w = Math.Max(w, this.MinimumSize.Width);
            h = Math.Max(h, this.MinimumSize.Height);
            int x = wa.Left + (wa.Width - w) / 2;
            int y = wa.Top + (wa.Height - h) / 2;
            bool max = false;

            if (File.Exists(_stateFile))
            {
                try
                {
                    string[] lines = File.ReadAllLines(_stateFile);
                    if (lines.Length >= 5)
                    {
                        int sl, st, sw, sh;
                        bool sm;
                        if (int.TryParse(lines[0], out sl) &&
                            int.TryParse(lines[1], out st) &&
                            int.TryParse(lines[2], out sw) &&
                            int.TryParse(lines[3], out sh) &&
                            bool.TryParse(lines[4], out sm))
                        {
                            if (sw >= this.MinimumSize.Width && sh >= this.MinimumSize.Height)
                            {
                                Rectangle candidate = new Rectangle(sl, st, sw, sh);
                                bool visibleOnAny = false;
                                foreach (Screen s in Screen.AllScreens)
                                {
                                    Rectangle inter = Rectangle.Intersect(s.WorkingArea, candidate);
                                    if (inter.Width >= (int)(200 * scale) && inter.Height >= (int)(150 * scale))
                                    {
                                        visibleOnAny = true;
                                        break;
                                    }
                                }
                                if (visibleOnAny)
                                {
                                    x = sl; y = st; w = sw; h = sh; max = sm;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            this.Location = new Point(x, y);
            this.Size = new Size(w, h);
            _restoredMaximized = max;
        }

        private void ScheduleSaveState()
        {
            if (_allowClose || this.IsDisposed || !this.Visible) return;
            if (this.WindowState == FormWindowState.Minimized) return;
            try
            {
                _saveTimer.Stop();
                _saveTimer.Start();
            }
            catch { }
        }

        private void SaveWindowState()
        {
            try
            {
                bool isMax = this.WindowState == FormWindowState.Maximized;
                Rectangle b = isMax ? this.RestoreBounds : this.Bounds;
                if (b.Width < _options.MinWidth || b.Height < _options.MinHeight) return;
                string[] lines = new string[]
                {
                    b.Left.ToString(),
                    b.Top.ToString(),
                    b.Width.ToString(),
                    b.Height.ToString(),
                    isMax.ToString()
                };
                File.WriteAllLines(_stateFile, lines);
            }
            catch { }
        }

        private async void InitWebViewAsync()
        {
            if (_wvInitializing || _wvReady || this.IsDisposed) return;
            _wvInitializing = true;
            try
            {
                string userDataDir = Path.Combine(_appDataDir, "WebView2Data");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataDir, null);
                if (this.IsDisposed || _webView == null || _webView.IsDisposed) return;

                await _webView.EnsureCoreWebView2Async(env);
                if (this.IsDisposed || _webView == null || _webView.IsDisposed || _webView.CoreWebView2 == null) return;

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsSwipeNavigationEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.AreDevToolsEnabled = true;
                core.Settings.AreBrowserAcceleratorKeysEnabled = true;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.IsBuiltInErrorPageEnabled = true;

                core.NewWindowRequested += OnNewWindowRequested;
                core.NavigationStarting += OnNavigationStarting;
                core.PermissionRequested += OnPermissionRequested;
                core.ProcessFailed += OnProcessFailed;
                core.DocumentTitleChanged += OnDocumentTitleChanged;

                _wvReady = true;

                if (!string.IsNullOrEmpty(_pendingUrl))
                {
                    string target = _pendingUrl;
                    _pendingUrl = null;
                    _pendingSplashStatus = null;
                    NavigateInternal(target, true);
                }
                else if (!string.IsNullOrEmpty(_pendingSplashStatus))
                {
                    string status = _pendingSplashStatus;
                    _pendingSplashStatus = null;
                    core.NavigateToString(BuildSplashHtml(status));
                }
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                Log("WebView2 runtime missing: " + ex.Message);
                MessageBox.Show(
                    "Microsoft Edge WebView2 Runtime bulunamadı.\n\nLütfen Microsoft'tan Evergreen WebView2 Runtime yükleyin:\nhttps://developer.microsoft.com/microsoft-edge/webview2/",
                    _options.DisplayName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
            catch (Exception ex)
            {
                Log("InitWebViewAsync error: " + ex);
                MessageBox.Show(
                    _options.DisplayName + " penceresi başlatılamadı:\n" + ex.Message,
                    _options.DisplayName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
            finally
            {
                _wvInitializing = false;
            }
        }

        private void OnDocumentTitleChanged(object sender, object e)
        {
            try
            {
                if (_webView == null || _webView.CoreWebView2 == null) return;
                string docTitle = _webView.CoreWebView2.DocumentTitle;
                if (!string.IsNullOrWhiteSpace(docTitle))
                {
                    this.Text = docTitle;
                }
            }
            catch { }
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            try
            {
                string uri = e.Uri;
                if (string.IsNullOrEmpty(uri)) return;
                if (IsInternalUri(uri))
                {
                    e.Handled = true;
                    _webView.CoreWebView2.Navigate(uri);
                }
                else
                {
                    e.Handled = true;
                    OpenExternal(uri);
                }
            }
            catch { }
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            try
            {
                if (!e.IsUserInitiated) return;
                string uri = e.Uri;
                if (string.IsNullOrEmpty(uri)) return;
                if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (!IsInternalUri(uri))
                {
                    e.Cancel = true;
                    OpenExternal(uri);
                }
            }
            catch { }
        }

        private void OnPermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            try
            {
                if (!IsInternalUri(e.Uri)) return;
                if (e.PermissionKind == CoreWebView2PermissionKind.Microphone ||
                    e.PermissionKind == CoreWebView2PermissionKind.Camera ||
                    e.PermissionKind == CoreWebView2PermissionKind.Notifications ||
                    e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead)
                {
                    e.State = CoreWebView2PermissionState.Allow;
                    e.Handled = true;
                }
            }
            catch { }
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            try
            {
                Log("WebView2 ProcessFailed: " + e.ProcessFailedKind + " / " + e.Reason);
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                    e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                {
                    if (!string.IsNullOrEmpty(_lastNavigatedUrl) && _webView != null && _webView.CoreWebView2 != null)
                    {
                        _webView.CoreWebView2.Reload();
                    }
                }
            }
            catch { }
        }

        private bool IsInternalUri(string uriText)
        {
            Uri uri;
            if (!Uri.TryCreate(uriText, UriKind.Absolute, out uri)) return false;
            if (!string.IsNullOrEmpty(_currentAppOrigin))
            {
                Uri appUri;
                if (Uri.TryCreate(_currentAppOrigin, UriKind.Absolute, out appUri))
                {
                    if (string.Equals(uri.Scheme, appUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(uri.Host, appUri.Host, StringComparison.OrdinalIgnoreCase) &&
                        uri.Port == appUri.Port)
                    {
                        return true;
                    }
                }
            }
            if (_options.ExtraAllowedHosts != null)
            {
                for (int i = 0; i < _options.ExtraAllowedHosts.Length; i++)
                {
                    string h = _options.ExtraAllowedHosts[i];
                    if (!string.IsNullOrEmpty(h) &&
                        string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public void ShowLoading(string statusText)
        {
            if (_wvReady && _webView != null && _webView.CoreWebView2 != null)
            {
                if (string.IsNullOrEmpty(_lastNavigatedUrl))
                {
                    try { _webView.CoreWebView2.NavigateToString(BuildSplashHtml(statusText)); } catch { }
                }
            }
            else
            {
                _pendingSplashStatus = statusText;
            }
        }

        public void NavigateToAppUrl(string url)
        {
            Uri parsed;
            if (Uri.TryCreate(url, UriKind.Absolute, out parsed))
            {
                _currentAppOrigin = parsed.GetLeftPart(UriPartial.Authority);
            }
            if (_wvReady && _webView != null && _webView.CoreWebView2 != null)
            {
                NavigateInternal(url, false);
            }
            else
            {
                _pendingUrl = url;
            }
        }

        private void NavigateInternal(string url, bool force)
        {
            try
            {
                if (!force && string.Equals(_lastNavigatedUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _lastNavigatedUrl = url;
                _webView.CoreWebView2.Navigate(url);
            }
            catch (Exception ex)
            {
                Log("Navigate error: " + ex.Message);
            }
        }

        public void ActivateWindow()
        {
            if (this.IsDisposed) return;
            if (!this.Visible)
            {
                this.Show();
                if (_restoredMaximized)
                {
                    this.WindowState = FormWindowState.Maximized;
                    _restoredMaximized = false;
                }
            }
            else if (this.WindowState == FormWindowState.Minimized)
            {
                ShowWindow(this.Handle, 9 /* SW_RESTORE */);
                this.WindowState = FormWindowState.Normal;
            }

            try
            {
                bool wasTop = this.TopMost;
                this.TopMost = true;
                this.Activate();
                this.Focus();
                SetForegroundWindow(this.Handle);
                this.TopMost = wasTop;
            }
            catch { }
        }

        private void HandleFormClosing(object sender, FormClosingEventArgs e)
        {
            SaveWindowState();
            if (!_allowClose && _options.HideOnClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
            }
        }

        public void ForceClose()
        {
            _allowClose = true;
            SaveWindowState();
            try { this.Close(); } catch { }
            try { this.Dispose(); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
                try { if (_saveTimer != null) { _saveTimer.Stop(); _saveTimer.Dispose(); } } catch { }
                try { if (_webView != null && !_webView.IsDisposed) _webView.Dispose(); } catch { }
                _webView = null;
            }
            if (_hIconBig != IntPtr.Zero) { try { DestroyIcon(_hIconBig); } catch { } _hIconBig = IntPtr.Zero; }
            if (_hIconSmall != IntPtr.Zero) { try { DestroyIcon(_hIconSmall); } catch { } _hIconSmall = IntPtr.Zero; }
            base.Dispose(disposing);
        }

        private string BuildSplashHtml(string statusText)
        {
            bool dark = IsSystemDarkTheme();
            string bg = dark ? "#0f0f0e" : "#f2eee4";
            string fg = dark ? "#f4f1ea" : "#151412";
            string muted = dark ? "rgba(244,241,234,0.62)" : "rgba(21,20,18,0.62)";
            string accent = string.IsNullOrEmpty(_options.AccentHex) ? "#d97706" : _options.AccentHex;
            string safeName = System.Net.WebUtility.HtmlEncode(_options.DisplayName ?? "App");
            string safeStatus = System.Net.WebUtility.HtmlEncode(statusText ?? "Starting...");

            return "<!doctype html><html><head><meta charset='utf-8'><style>"
                + "html,body{margin:0;height:100%;display:flex;align-items:center;justify-content:center;"
                + "background:" + bg + ";color:" + fg + ";font-family:'Segoe UI',system-ui,sans-serif;user-select:none;}"
                + ".card{text-align:center;}"
                + ".dot{width:42px;height:42px;border-radius:12px;margin:0 auto 18px;border:3px solid " + accent + "33;"
                + "border-top-color:" + accent + ";animation:sp .85s linear infinite;}"
                + "h1{margin:0 0 8px;font-size:22px;font-weight:700;letter-spacing:-0.02em;}"
                + "p{margin:0;font-size:13px;color:" + muted + ";}"
                + "@keyframes sp{to{transform:rotate(360deg);}}"
                + "</style></head><body><div class='card'><div class='dot'></div><h1>"
                + safeName + "</h1><p>" + safeStatus + "</p></div></body></html>";
        }

        private static void OpenExternal(string target)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(target);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch { }
        }

        private void Log(string msg)
        {
            if (_options.Log != null)
            {
                try { _options.Log(msg); } catch { }
            }
        }
    }
}
