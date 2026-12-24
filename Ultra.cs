using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace PulseApp
{
    internal static class Ultra
    {
        // ---- Kernel Performance Info (Handles, Threads, Commit, Pools) ----
        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public UIntPtr CommitTotal;
            public UIntPtr CommitLimit;
            public UIntPtr CommitPeak;
            public UIntPtr PhysicalTotal;
            public UIntPtr PhysicalAvailable;
            public UIntPtr SystemCache;
            public UIntPtr KernelTotal;
            public UIntPtr KernelPaged;
            public UIntPtr KernelNonpaged;
            public UIntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        // ---- Windows Restart Manager (File Locksmith — built into Windows!) ----
        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint pSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFileNames, uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // ---- ProBalance Dynamic CPU Guardian state ----
        private static readonly object _pbLock = new object();
        private static bool _pbEnabled = false;
        private static double _pbThresholdPct = 25.0;
        private static Dictionary<int, ProcessPriorityClass> _pbRestoredMap = new Dictionary<int, ProcessPriorityClass>();
        private static Dictionary<int, int> _pbStreak = new Dictionary<int, int>();
        private static Dictionary<int, double> _pbPrevMs = new Dictionary<int, double>();
        private static DateTime _pbPrevTime = DateTime.MinValue;
        private static List<Dictionary<string, object>> _pbLog = new List<Dictionary<string, object>>();
        private static System.Threading.Timer _pbTimer = null;
        private static readonly HashSet<string> _pbIgnore = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "smss", "csrss", "wininit", "services", "lsass", "winlogon", "dwm", "explorer", "pulse", "sysdeck", "fontdrvhost", "memory compression"
        };

        // ---- Process Security Cache (exePath + length + mtime -> sha256 + signer) ----
        private class SecFileCacheEntry
        {
            public long Length;
            public DateTime LastWriteUtc;
            public string Sha256;
            public bool Signed;
            public string Signer;
        }
        private static readonly object _secCacheLock = new object();
        private static readonly Dictionary<string, SecFileCacheEntry> _secCache = new Dictionary<string, SecFileCacheEntry>(StringComparer.OrdinalIgnoreCase);

        // ---- Telemetry History Ring Buffer (CSV/JSON export) ----
        private static readonly object _histLock = new object();
        private static List<Dictionary<string, object>> _history = new List<Dictionary<string, object>>();
        private const int MAX_HISTORY = 300;

        // ---- Winget updates cache ----
        private static readonly object _wgLock = new object();
        private static bool _wgRunning = false;
        private static string _wgStatus = "Idle";
        private static List<Dictionary<string, object>> _wgUpdates = null;

        public static Dictionary<string, object> GetKernelPerf()
        {
            var pi = new PERFORMANCE_INFORMATION();
            pi.cb = (uint)Marshal.SizeOf(typeof(PERFORMANCE_INFORMATION));
            if (!GetPerformanceInfo(out pi, pi.cb))
                return new Dictionary<string, object> { { "ok", false } };

            double pageBytes = pi.PageSize.ToUInt64();
            double toGb = 1024.0 * 1024.0 * 1024.0;
            double toMb = 1024.0 * 1024.0;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "commitUsedGb", Math.Round(pi.CommitTotal.ToUInt64() * pageBytes / toGb, 2) },
                { "commitLimitGb", Math.Round(pi.CommitLimit.ToUInt64() * pageBytes / toGb, 2) },
                { "commitPeakGb", Math.Round(pi.CommitPeak.ToUInt64() * pageBytes / toGb, 2) },
                { "systemCacheGb", Math.Round(pi.SystemCache.ToUInt64() * pageBytes / toGb, 2) },
                { "pagedPoolMb", Math.Round(pi.KernelPaged.ToUInt64() * pageBytes / toMb, 0) },
                { "nonPagedPoolMb", Math.Round(pi.KernelNonpaged.ToUInt64() * pageBytes / toMb, 0) },
                { "handles", pi.HandleCount },
                { "processes", pi.ProcessCount },
                { "threads", pi.ThreadCount }
            };
        }

        // ---- Record live telemetry for CSV/JSON export ----
        public static void RecordSample(double cpuPct, double ramPct, double ramUsedGb, double downBps, double upBps, int procs, int battPct)
        {
            lock (_histLock)
            {
                _history.Add(new Dictionary<string, object>
                {
                    { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                    { "cpuPct", cpuPct },
                    { "ramPct", ramPct },
                    { "ramUsedGb", ramUsedGb },
                    { "netDownKbps", Math.Round(downBps / 1024.0, 1) },
                    { "netUpKbps", Math.Round(upBps / 1024.0, 1) },
                    { "processes", procs },
                    { "batteryPct", battPct }
                });
                if (_history.Count > MAX_HISTORY) _history.RemoveAt(0);
            }
        }

        public static string BuildCsvReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Timestamp,CPU_Pct,RAM_Pct,RAM_Used_GB,Net_Down_KBps,Net_Up_KBps,Processes,Battery_Pct");
            lock (_histLock)
            {
                foreach (var h in _history)
                {
                    sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0},{1},{2},{3},{4},{5},{6},{7}",
                        h["time"], h["cpuPct"], h["ramPct"], h["ramUsedGb"], h["netDownKbps"], h["netUpKbps"], h["processes"], h["batteryPct"]));
                }
            }
            return sb.ToString();
        }

        public static Dictionary<string, object> GetHistorySummary()
        {
            lock (_histLock)
            {
                return new Dictionary<string, object>
                {
                    { "count", _history.Count },
                    { "max", MAX_HISTORY },
                    { "samples", _history.Skip(Math.Max(0, _history.Count - 120)).ToList() }
                };
            }
        }

        // ---- ProBalance Dynamic CPU Guardian ----
        public static Dictionary<string, object> GetProBalanceState()
        {
            lock (_pbLock)
            {
                return new Dictionary<string, object>
                {
                    { "enabled", _pbEnabled },
                    { "thresholdPct", _pbThresholdPct },
                    { "throttledCount", _pbRestoredMap.Count },
                    { "events", _pbLog.ToList() }
                };
            }
        }

        public static Dictionary<string, object> SetProBalance(bool enabled, double thresholdPct)
        {
            lock (_pbLock)
            {
                bool wasEnabled = _pbEnabled;
                double newThr = Math.Max(10, Math.Min(80, thresholdPct));
                bool thrChanged = Math.Abs(newThr - _pbThresholdPct) >= 0.1;
                _pbThresholdPct = newThr;
                _pbEnabled = enabled;
                if (enabled)
                {
                    if (_pbTimer == null)
                    {
                        _pbTimer = new System.Threading.Timer(ProBalanceTick, null, 1500, 2500);
                    }
                    if (!wasEnabled)
                        AddPbLog("Guardian", 0, "ProBalance enabled (threshold " + _pbThresholdPct + "% CPU).");
                    else if (thrChanged)
                        AddPbLog("Guardian", 0, "ProBalance threshold set to " + _pbThresholdPct + "% CPU.");
                }
                else
                {
                    if (_pbTimer != null) { _pbTimer.Dispose(); _pbTimer = null; }
                    // Restore any lowered processes
                    foreach (var kv in _pbRestoredMap.ToList())
                    {
                        try
                        {
                            using (var p = Process.GetProcessById(kv.Key)) p.PriorityClass = kv.Value;
                        }
                        catch { }
                    }
                    _pbRestoredMap.Clear();
                    _pbStreak.Clear();
                    if (wasEnabled)
                        AddPbLog("Guardian", 0, "ProBalance disabled & priorities restored.");
                    else if (thrChanged)
                        AddPbLog("Guardian", 0, "Threshold updated to " + _pbThresholdPct + "% CPU (inactive).");
                }
            }
            var st = GetProBalanceState();
            st["ok"] = true;
            return st;
        }

        private static void AddPbLog(string procName, int pid, string msg)
        {
            _pbLog.Insert(0, new Dictionary<string, object>
            {
                { "time", DateTime.Now.ToString("HH:mm:ss") },
                { "process", procName },
                { "pid", pid },
                { "message", msg }
            });
            if (_pbLog.Count > 40) _pbLog.RemoveAt(_pbLog.Count - 1);
        }

        private static void ProBalanceTick(object state)
        {
            bool enabled;
            double threshold;
            Dictionary<int, double> oldPrev;
            Dictionary<int, ProcessPriorityClass> restoredSnap;
            Dictionary<int, int> streakSnap;
            DateTime prevTime;
            lock (_pbLock)
            {
                enabled = _pbEnabled;
                threshold = _pbThresholdPct;
                if (!enabled) return;
                prevTime = _pbPrevTime;
                oldPrev = new Dictionary<int, double>(_pbPrevMs);
                restoredSnap = new Dictionary<int, ProcessPriorityClass>(_pbRestoredMap);
                streakSnap = new Dictionary<int, int>(_pbStreak);
            }

            try
            {
                uint fgPid = 0;
                IntPtr fgHwnd = GetForegroundWindow();
                if (fgHwnd != IntPtr.Zero) GetWindowThreadProcessId(fgHwnd, out fgPid);

                DateTime now = DateTime.UtcNow;
                int cores = Math.Max(1, Environment.ProcessorCount);
                var newPrev = new Dictionary<int, double>();
                double dtMs = prevTime != DateTime.MinValue ? (now - prevTime).TotalMilliseconds : 0;
                var pendingLogs = new List<Tuple<string, int, string>>();

                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        int pid = p.Id;
                        if (pid <= 4) continue;
                        double totalMs = p.TotalProcessorTime.TotalMilliseconds;
                        newPrev[pid] = totalMs;

                        if (dtMs < 500) continue;
                        double oldMs;
                        if (!oldPrev.TryGetValue(pid, out oldMs)) continue;
                        double cpuPct = (totalMs - oldMs) / (dtMs * cores) * 100.0;
                        string name = p.ProcessName;

                        if (_pbIgnore.Contains(name) || pid == (int)fgPid)
                        {
                            ProcessPriorityClass orig;
                            if (restoredSnap.TryGetValue(pid, out orig))
                            {
                                try { p.PriorityClass = orig; } catch { }
                                restoredSnap.Remove(pid);
                                streakSnap.Remove(pid);
                                pendingLogs.Add(Tuple.Create(name, pid, "Restored priority (foreground/system)."));
                            }
                            continue;
                        }

                        if (cpuPct >= threshold)
                        {
                            int st = streakSnap.ContainsKey(pid) ? streakSnap[pid] + 1 : 1;
                            streakSnap[pid] = st;
                            if (st >= 2 && !restoredSnap.ContainsKey(pid))
                            {
                                var orig = p.PriorityClass;
                                if (orig == ProcessPriorityClass.Normal || orig == ProcessPriorityClass.AboveNormal)
                                {
                                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                                    restoredSnap[pid] = orig;
                                    pendingLogs.Add(Tuple.Create(name, pid, string.Format("Restrained ({0:0.0}% CPU) → BelowNormal", cpuPct)));
                                }
                            }
                        }
                        else if (cpuPct < threshold * 0.4 && restoredSnap.ContainsKey(pid))
                        {
                            try { p.PriorityClass = restoredSnap[pid]; } catch { }
                            restoredSnap.Remove(pid);
                            streakSnap.Remove(pid);
                            pendingLogs.Add(Tuple.Create(name, pid, string.Format("Restored ({0:0.0}% CPU calmed down)", cpuPct)));
                        }
                        else if (cpuPct < threshold * 0.5)
                        {
                            streakSnap.Remove(pid);
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                // Prune exited PIDs outside lock
                foreach (var dead in restoredSnap.Keys.Where(k => !newPrev.ContainsKey(k)).ToList())
                    restoredSnap.Remove(dead);
                foreach (var dead in streakSnap.Keys.Where(k => !newPrev.ContainsKey(k)).ToList())
                    streakSnap.Remove(dead);

                lock (_pbLock)
                {
                    if (!_pbEnabled) return;
                    _pbPrevMs = newPrev;
                    _pbPrevTime = now;
                    _pbRestoredMap = restoredSnap;
                    _pbStreak = streakSnap;
                    foreach (var log in pendingLogs)
                        AddPbLog(log.Item1, log.Item2, log.Item3);
                }
            }
            catch { }
        }

        // ---- CPU Core Affinity ----
        public static Dictionary<string, object> GetProcessAffinity(int pid)
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    long mask = p.ProcessorAffinity.ToInt64();
                    var enabled = new List<bool>();
                    for (int i = 0; i < cores; i++) enabled.Add((mask & (1L << i)) != 0);
                    return new Dictionary<string, object> { { "ok", true }, { "cores", cores }, { "mask", mask }, { "enabled", enabled } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "cores", cores }, { "message", ex.Message } };
            }
        }

        public static Dictionary<string, object> SetProcessAffinity(int pid, long mask)
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            long maxMask = cores >= 63 ? long.MaxValue : ((1L << cores) - 1L);
            mask &= maxMask;
            if (mask == 0) return new Dictionary<string, object> { { "ok", false }, { "message", "At least one CPU core must remain selected." } };
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    p.ProcessorAffinity = new IntPtr(mask);
                    return new Dictionary<string, object> { { "ok", true }, { "mask", mask }, { "message", "Updated CPU core affinity for " + p.ProcessName + "." } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Failed (may need Admin): " + ex.Message } };
            }
        }

        // ---- Security Inspector: SHA-256 + Digital Signature + Loaded Modules ----
        public static Dictionary<string, object> GetProcessSecurity(int pid)
        {
            string exePath = "";
            var modules = new List<Dictionary<string, object>>();
            int totalModules = 0;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    try { exePath = p.MainModule.FileName; } catch { }
                    try
                    {
                        var mc = p.Modules;
                        totalModules = mc.Count;
                        for (int i = 0; i < Math.Min(45, mc.Count); i++)
                        {
                            var m = mc[i];
                            modules.Add(new Dictionary<string, object>
                            {
                                { "name", m.ModuleName },
                                { "sizeKb", Math.Round(m.ModuleMemorySize / 1024.0, 0) },
                                { "path", m.FileName }
                            });
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }

            string sha256 = "";
            bool signed = false;
            string signer = "Unsigned / Unavailable";
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                long fiLen = -1;
                DateTime fiLwt = DateTime.MinValue;
                bool cacheHit = false;
                try
                {
                    var fi = new FileInfo(exePath);
                    fiLen = fi.Length;
                    fiLwt = fi.LastWriteTimeUtc;
                    lock (_secCacheLock)
                    {
                        SecFileCacheEntry cached;
                        if (_secCache.TryGetValue(exePath, out cached) && cached.Length == fiLen && cached.LastWriteUtc == fiLwt)
                        {
                            sha256 = cached.Sha256;
                            signed = cached.Signed;
                            signer = cached.Signer;
                            cacheHit = true;
                        }
                    }
                }
                catch { }

                if (!cacheHit)
                {
                    try
                    {
                        if (fiLen >= 0 && fiLen <= 200L * 1024L * 1024L)
                        {
                            using (var sha = SHA256.Create())
                            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            {
                                sha256 = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                            }
                        }
                    }
                    catch { }
                    try
                    {
                        using (var cert = X509Certificate.CreateFromSignedFile(exePath))
                        {
                            if (cert != null)
                            {
                                signed = true;
                                signer = cert.Subject;
                                int cn = signer.IndexOf("CN=");
                                if (cn >= 0)
                                {
                                    string rest = signer.Substring(cn + 3);
                                    if (rest.StartsWith("\""))
                                    {
                                        int endQ = rest.IndexOf('"', 1);
                                        signer = endQ > 1 ? rest.Substring(1, endQ - 1) : rest.Trim('"');
                                    }
                                    else
                                    {
                                        int comma = rest.IndexOf(',');
                                        signer = comma > 0 ? rest.Substring(0, comma) : rest;
                                    }
                                }
                            }
                        }
                    }
                    catch { signed = false; signer = "Unsigned"; }

                    if (fiLen >= 0)
                    {
                        lock (_secCacheLock)
                        {
                            if (_secCache.Count > 256) _secCache.Clear();
                            _secCache[exePath] = new SecFileCacheEntry
                            {
                                Length = fiLen,
                                LastWriteUtc = fiLwt,
                                Sha256 = sha256,
                                Signed = signed,
                                Signer = signer
                            };
                        }
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "path", exePath },
                { "sha256", sha256 },
                { "vtUrl", string.IsNullOrEmpty(sha256) ? "" : "https://www.virustotal.com/gui/file/" + sha256 },
                { "signed", signed },
                { "signer", signer },
                { "moduleCount", totalModules },
                { "modules", modules }
            };
        }

        // ---- File Locksmith (Windows Restart Manager API) ----
        public static Dictionary<string, object> FindFileLocks(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
                return new Dictionary<string, object> { { "ok", false }, { "message", "File or folder path does not exist." } };

            var files = new List<string>();
            if (File.Exists(targetPath)) files.Add(targetPath);
            else
            {
                try { files.AddRange(Directory.GetFiles(targetPath, "*", SearchOption.TopDirectoryOnly).Take(20)); } catch { }
            }
            if (files.Count == 0)
                return new Dictionary<string, object> { { "ok", true }, { "lockers", new List<Dictionary<string, object>>() }, { "message", "No files found inside folder to check." } };

            uint handle;
            string key = Guid.NewGuid().ToString();
            var lockers = new List<Dictionary<string, object>>();
            int res = RmStartSession(out handle, 0, key);
            if (res != 0)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Restart Manager failed (code " + res + ")." } };

            try
            {
                res = RmRegisterResources(handle, (uint)files.Count, files.ToArray(), 0, IntPtr.Zero, 0, null);
                if (res == 0)
                {
                    uint needed = 0, count = 0, reasons = 0;
                    res = RmGetList(handle, out needed, ref count, null, ref reasons);
                    if (res == 234 && needed > 0) // ERROR_MORE_DATA
                    {
                        var info = new RM_PROCESS_INFO[needed];
                        count = needed;
                        res = RmGetList(handle, out needed, ref count, info, ref reasons);
                        if (res == 0)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                lockers.Add(new Dictionary<string, object>
                                {
                                    { "pid", info[i].Process.dwProcessId },
                                    { "name", info[i].strAppName },
                                    { "service", info[i].strServiceShortName ?? "" }
                                });
                            }
                        }
                    }
                }
            }
            finally
            {
                RmEndSession(handle);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "checkedFiles", files.Count },
                { "lockers", lockers },
                { "message", lockers.Count == 0 ? "Unlocked — no active processes holding this resource." : lockers.Count + " process(es) locking this file." }
            };
        }

        // ---- Windows Event Log Viewer (Recent Errors & Warnings) ----
        public static Dictionary<string, object> GetRecentEvents(string logName)
        {
            if (logName != "System" && logName != "Application") logName = "Application";
            var items = new List<Dictionary<string, object>>();
            try
            {
                using (var el = new EventLog(logName))
                {
                    int total = el.Entries.Count;
                    for (int i = total - 1; i >= 0 && items.Count < 35; i--)
                    {
                        var e = el.Entries[i];
                        if (e.EntryType != EventLogEntryType.Error && e.EntryType != EventLogEntryType.Warning) continue;
                        string msg = (e.Message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                        if (msg.Length > 260) msg = msg.Substring(0, 260) + "...";
                        items.Add(new Dictionary<string, object>
                        {
                            { "time", e.TimeGenerated.ToString("MM-dd HH:mm:ss") },
                            { "level", e.EntryType.ToString() },
                            { "source", e.Source },
                            { "eventId", e.InstanceId & 0xFFFF },
                            { "message", msg }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message }, { "items", items } };
            }
            return new Dictionary<string, object> { { "ok", true }, { "log", logName }, { "items", items } };
        }

        // ---- Hosts File Viewer ----
        public static Dictionary<string, object> GetHostsFile()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
            try
            {
                if (!File.Exists(path)) return new Dictionary<string, object> { { "ok", false }, { "message", "Hosts file not found." } };
                string text = File.ReadAllText(path, Encoding.UTF8);
                var activeRules = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith("#"))
                    .ToList();
                return new Dictionary<string, object> { { "ok", true }, { "path", path }, { "activeRules", activeRules }, { "content", text } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        // ---- Winget Outdated Apps Inspector ----
        public static Dictionary<string, object> StartWingetScan()
        {
            lock (_wgLock)
            {
                if (_wgRunning) return new Dictionary<string, object> { { "ok", true }, { "running", true } };
                _wgRunning = true;
                _wgStatus = "Checking installed packages via winget...";
                _wgUpdates = null;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var found = new List<Dictionary<string, object>>();
                try
                {
                    var psi = new ProcessStartInfo("winget.exe", "upgrade --accept-source-agreements")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true,
                        UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
                    };
                    using (var p = Process.Start(psi))
                    {
                        var outSb = new StringBuilder();
                        p.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                        p.ErrorDataReceived += (s, e) => { };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        if (p.WaitForExit(25000)) p.WaitForExit();
                        else { try { p.Kill(); } catch { } }
                        string output = outSb.ToString();
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        bool tableStarted = false;
                        foreach (var raw in lines)
                        {
                            string line = raw.Trim();
                            if (line.StartsWith("---")) { tableStarted = true; continue; }
                            if (!tableStarted) continue;
                            if (line.Contains("upgrades available") || line.Contains("upgrade available") || line.StartsWith("The following")) break;
                            // Split by 2+ spaces for clean column extraction
                            var cols = System.Text.RegularExpressions.Regex.Split(line, @"\s{2,}");
                            if (cols.Length >= 4)
                            {
                                found.Add(new Dictionary<string, object>
                                {
                                    { "name", cols[0] },
                                    { "id", cols[1] },
                                    { "current", cols[2] },
                                    { "available", cols[3] }
                                });
                            }
                        }
                    }
                    lock (_wgLock)
                    {
                        _wgUpdates = found;
                        _wgStatus = found.Count == 0 ? "All apps up to date!" : found.Count + " update(s) available.";
                        _wgRunning = false;
                    }
                }
                catch (Exception ex)
                {
                    lock (_wgLock) { _wgStatus = "Winget error: " + ex.Message; _wgRunning = false; _wgUpdates = found; }
                }
            });
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> GetWingetStatus()
        {
            lock (_wgLock)
            {
                return new Dictionary<string, object>
                {
                    { "running", _wgRunning },
                    { "status", _wgStatus },
                    { "items", _wgUpdates ?? new List<Dictionary<string, object>>() }
                };
            }
        }
    }
}
