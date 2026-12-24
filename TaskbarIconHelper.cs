using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DeckIconSupport
{
    /// <summary>
    /// Per-monitor HiDPI Windows icon + AppUserModelID helper for Deck launchers.
    /// Ensures taskbar, Alt+Tab, titlebar, tray, and Jump Lists always receive
    /// exact native pixel frames from a multi-size ICO and match Start Menu AUMIDs.
    /// </summary>
    internal static class TaskbarIconHelper
    {
        private const uint WM_GETICON = 0x007F;
        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const int ICON_SMALL2 = 2;
        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x0010;
        private const int SM_CXICON = 11;
        private const int SM_CXSMICON = 49;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore propertyStore);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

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

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        private static readonly Guid AppUserModelGuid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static readonly PROPERTYKEY PKEY_RelaunchCommand = new PROPERTYKEY(AppUserModelGuid, 2);
        private static readonly PROPERTYKEY PKEY_RelaunchIconResource = new PROPERTYKEY(AppUserModelGuid, 3);
        private static readonly PROPERTYKEY PKEY_RelaunchDisplayName = new PROPERTYKEY(AppUserModelGuid, 4);
        private static readonly PROPERTYKEY PKEY_AppUserModelID = new PROPERTYKEY(AppUserModelGuid, 5);

        private static readonly object _cacheLock = new object();
        private static readonly Dictionary<string, IntPtr> _iconCache = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<IntPtr> _aumidApplied = new HashSet<IntPtr>();

        public static void SetProcessAppId(string appId)
        {
            try { SetCurrentProcessExplicitAppUserModelID(appId); } catch { }
        }

        public static int GetTrayIconSize()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi > 0)
                {
                    int sz = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
                    if (sz >= 16) return sz;
                }
            }
            catch { }
            try
            {
                int sz = GetSystemMetrics(SM_CXSMICON);
                if (sz >= 16) return sz;
            }
            catch { }
            return 32;
        }

        public static Icon LoadSizedIconFromFile(string icoPath, int size)
        {
            try
            {
                if (!File.Exists(icoPath)) return null;
                IntPtr h = LoadImage(IntPtr.Zero, icoPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
                if (h == IntPtr.Zero) return null;
                try
                {
                    using (Icon tmp = Icon.FromHandle(h))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(h);
                }
            }
            catch { return null; }
        }

        public static Icon LoadSizedIconFromBytes(byte[] icoBytes, int size)
        {
            try
            {
                if (icoBytes == null || icoBytes.Length == 0) return null;
                using (MemoryStream ms = new MemoryStream(icoBytes))
                using (Icon ico = new Icon(ms, size, size))
                {
                    return (Icon)ico.Clone();
                }
            }
            catch { return null; }
        }

        public static bool EnsureFileSynced(string destPath, byte[] desiredBytes)
        {
            if (desiredBytes == null || desiredBytes.Length == 0) return File.Exists(destPath);
            try
            {
                bool match = false;
                if (File.Exists(destPath))
                {
                    byte[] existing = File.ReadAllBytes(destPath);
                    if (existing.Length == desiredBytes.Length)
                    {
                        match = true;
                        for (int i = 0; i < existing.Length; i++)
                        {
                            if (existing[i] != desiredBytes[i]) { match = false; break; }
                        }
                    }
                }
                if (!match)
                {
                    string dir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(destPath, desiredBytes);
                    // Invalidate cached HICONs pointing at this path
                    lock (_cacheLock)
                    {
                        List<string> stale = new List<string>();
                        foreach (string k in _iconCache.Keys)
                        {
                            if (k.StartsWith(destPath + "|", StringComparison.OrdinalIgnoreCase)) stale.Add(k);
                        }
                        foreach (string k in stale)
                        {
                            DestroyIcon(_iconCache[k]);
                            _iconCache.Remove(k);
                        }
                    }
                }
                return true;
            }
            catch { return File.Exists(destPath); }
        }

        private static uint SafeGetDpi(IntPtr hWnd)
        {
            try
            {
                uint d = GetDpiForWindow(hWnd);
                if (d >= 72 && d <= 480) return d;
            }
            catch { }
            try
            {
                uint d = GetDpiForSystem();
                if (d >= 72 && d <= 480) return d;
            }
            catch { }
            return 96;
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

        private static IntPtr GetCachedIcon(string icoPath, int size)
        {
            string key = icoPath + "|" + size;
            lock (_cacheLock)
            {
                IntPtr existing;
                if (_iconCache.TryGetValue(key, out existing) && existing != IntPtr.Zero) return existing;
                IntPtr h = LoadImage(IntPtr.Zero, icoPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
                if (h != IntPtr.Zero) _iconCache[key] = h;
                return h;
            }
        }

        private static void SetPropString(IPropertyStore store, PROPERTYKEY key, string value)
        {
            PROPVARIANT pv = new PROPVARIANT();
            pv.vt = 31; // VT_LPWSTR
            pv.ptr = Marshal.StringToCoTaskMemUni(value);
            try
            {
                store.SetValue(ref key, ref pv);
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }

        private static void ApplyWindowAppId(IntPtr hWnd, string appId, string displayName, string exePath, string icoPath)
        {
            IPropertyStore store = null;
            try
            {
                Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                if (SHGetPropertyStoreForWindow(hWnd, ref iid, out store) == 0 && store != null)
                {
                    if (!string.IsNullOrEmpty(appId)) SetPropString(store, PKEY_AppUserModelID, appId);
                    if (!string.IsNullOrEmpty(exePath)) SetPropString(store, PKEY_RelaunchCommand, "\"" + exePath + "\"");
                    if (!string.IsNullOrEmpty(displayName)) SetPropString(store, PKEY_RelaunchDisplayName, displayName);
                    if (!string.IsNullOrEmpty(icoPath)) SetPropString(store, PKEY_RelaunchIconResource, icoPath + ",0");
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

        public static void ApplyToMatchingWindows(string[] titlePrefixes, string icoPath, string appId, string displayName, string exePath)
        {
            if (string.IsNullOrEmpty(icoPath) || !File.Exists(icoPath)) return;

            lock (_cacheLock)
            {
                List<IntPtr> dead = new List<IntPtr>();
                foreach (IntPtr h in _aumidApplied)
                {
                    if (!IsWindow(h)) dead.Add(h);
                }
                foreach (IntPtr h in dead) _aumidApplied.Remove(h);
            }

            StringBuilder titleBuf = new StringBuilder(256);
            StringBuilder clsBuf = new StringBuilder(128);

            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd)) return true;
                titleBuf.Length = 0;
                GetWindowText(hWnd, titleBuf, titleBuf.Capacity);
                if (titleBuf.Length == 0) return true;
                string title = titleBuf.ToString();

                bool matched = false;
                for (int i = 0; i < titlePrefixes.Length; i++)
                {
                    if (title.StartsWith(titlePrefixes[i], StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) return true;

                clsBuf.Length = 0;
                GetClassName(hWnd, clsBuf, clsBuf.Capacity);
                string cls = clsBuf.ToString();
                // Only apply to Chromium/Edge/Brave/Chrome app windows (not arbitrary explorer folders)
                if (!cls.Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase)) return true;

                uint dpi = SafeGetDpi(hWnd);
                int bigSz = SafeMetricForDpi(SM_CXICON, dpi);
                int smallSz = SafeMetricForDpi(SM_CXSMICON, dpi);

                IntPtr hBig = GetCachedIcon(icoPath, bigSz);
                IntPtr hSmall = GetCachedIcon(icoPath, smallSz);

                if (hBig != IntPtr.Zero)
                {
                    IntPtr curBig = SendMessage(hWnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero);
                    if (curBig != hBig) SendMessage(hWnd, WM_SETICON, new IntPtr(ICON_BIG), hBig);
                }
                if (hSmall != IntPtr.Zero)
                {
                    IntPtr curSmall = SendMessage(hWnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero);
                    if (curSmall != hSmall) SendMessage(hWnd, WM_SETICON, new IntPtr(ICON_SMALL), hSmall);
                    IntPtr curSmall2 = SendMessage(hWnd, WM_GETICON, new IntPtr(ICON_SMALL2), IntPtr.Zero);
                    if (curSmall2 != hSmall) SendMessage(hWnd, WM_SETICON, new IntPtr(ICON_SMALL2), hSmall);
                }

                bool needAumid = false;
                lock (_cacheLock)
                {
                    if (!_aumidApplied.Contains(hWnd))
                    {
                        _aumidApplied.Add(hWnd);
                        needAumid = true;
                    }
                }
                if (needAumid)
                {
                    ApplyWindowAppId(hWnd, appId, displayName, exePath, icoPath);
                }

                return true;
            }, IntPtr.Zero);
        }

        public static void DisposeAll()
        {
            lock (_cacheLock)
            {
                foreach (IntPtr h in _iconCache.Values)
                {
                    if (h != IntPtr.Zero)
                    {
                        try { DestroyIcon(h); } catch { }
                    }
                }
                _iconCache.Clear();
                _aumidApplied.Clear();
            }
        }
    }
}
