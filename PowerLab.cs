using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PulseApp
{
    internal static class PowerLab
    {
        // ---- Win32 Display Mode (real live resolution & refresh rate) ----
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public ushort dmSpecVersion;
            public ushort dmDriverVersion;
            public ushort dmSize;
            public ushort dmDriverExtra;
            public uint dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public uint dmDisplayOrientation;
            public uint dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel;
            public uint dmPelsWidth;
            public uint dmPelsHeight;
            public uint dmDisplayFlags;
            public uint dmDisplayFrequency;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        private const int ENUM_CURRENT_SETTINGS = -1;

        // ---- Persistence paths ----
        private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pulse");
        private static readonly string ConfigPath = Path.Combine(DataDir, "power-config.json");
        private static readonly string HistoryPath = Path.Combine(DataDir, "power-history.json");
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        // ---- Thread safety ----
        private static readonly object _lock = new object();
        private static bool _initialized = false;

        // ---- Config ----
        private static double _ratePerKwh = 0.30;
        private static string _currency = "\u20AC";
        private static bool _vampireAlerts = true;
        private static double _vampireThresholdW = 16.0;
        private static bool _autoGuardEnabled = false;
        private static int _autoGuardThresholdPct = 25;
        private static int _autoGuardBrightness = 35;
        private static bool _autoGuardEco = true;
        private static bool _oledModeHint = true;

        // ---- Auto-Guard runtime state ----
        private static bool _guardActive = false;
        private static int _guardSavedBrightness = -1;
        private static string _guardSavedOverlay = "";
        private static string _guardStatusText = "Disarmed";

        // ---- Trip Computer state ----
        private static DateTime _tripStartUtc = DateTime.UtcNow;
        private static DateTime _lastTickUtc = DateTime.MinValue;
        private static int _tripStartPct = -1;
        private static int _tripCurrentPct = -1;
        private static bool _tripOnBattery = false;
        private static double _tripWhUsed = 0.0;
        private static double _tripTotalSec = 0.0;
        private static double _tripSumW = 0.0;
        private static double _tripPeakW = 0.0;
        private static double _tripMinW = double.MaxValue;
        private static int _tripSamples = 0;

        // ---- Vampire spike detection state ----
        private static readonly Queue<double> _recentW = new Queue<double>();
        private static DateTime _lastVampAlertUtc = DateTime.MinValue;
        private static DateTime _lastBalloonUtc = DateTime.MinValue;
        private static readonly List<Dictionary<string, object>> _vampAlerts = new List<Dictionary<string, object>>();

        // ---- Daily history ----
        private class DayBucket
        {
            public string date { get; set; }
            public double wh { get; set; }
            public double peakW { get; set; }
            public double sumW { get; set; }
            public int samples { get; set; }
        }
        private static List<DayBucket> _history = new List<DayBucket>();
        private static DateTime _lastHistSaveUtc = DateTime.MinValue;

        // ---- Per-App Live Wattage sampling ----
        private class ProcSample { public double TotalMs; public DateTime Time; }
        private static Dictionary<int, ProcSample> _prevProc = new Dictionary<int, ProcSample>();
        private static DateTime _lastAppSampleUtc = DateTime.MinValue;
        private static List<Dictionary<string, object>> _topApps = new List<Dictionary<string, object>>();
        private static Dictionary<string, object> _displayInfo = null;
        private static DateTime _lastDisplayCheckUtc = DateTime.MinValue;

        // ---- Latest snapshot values ----
        private static double _lastTotalW = 0.0;
        private static bool _lastDischarging = false;
        private static bool _lastCharging = false;
        private static bool _lastPowerOnline = false;
        private static int _lastBatteryPct = -1;
        private static double _lastRemWh = 0.0;

        private static void EnsureInitialized()
        {
            lock (_lock)
            {
                if (_initialized) return;
                _initialized = true;
                LoadConfig();
                LoadHistory();
            }
        }

        private static void LoadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return;
                var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(ConfigPath));
                if (d == null) return;
                if (d.ContainsKey("ratePerKwh")) _ratePerKwh = Math.Max(0.0, Math.Min(10.0, Convert.ToDouble(d["ratePerKwh"], CultureInfo.InvariantCulture)));
                if (d.ContainsKey("currency") && d["currency"] != null) _currency = d["currency"].ToString();
                if (d.ContainsKey("vampireAlerts")) _vampireAlerts = Convert.ToBoolean(d["vampireAlerts"]);
                if (d.ContainsKey("vampireThresholdW")) _vampireThresholdW = Math.Max(6.0, Math.Min(120.0, Convert.ToDouble(d["vampireThresholdW"], CultureInfo.InvariantCulture)));
                if (d.ContainsKey("autoGuardEnabled")) _autoGuardEnabled = Convert.ToBoolean(d["autoGuardEnabled"]);
                if (d.ContainsKey("autoGuardThresholdPct")) _autoGuardThresholdPct = Math.Max(5, Math.Min(80, Convert.ToInt32(d["autoGuardThresholdPct"], CultureInfo.InvariantCulture)));
                if (d.ContainsKey("autoGuardBrightness")) _autoGuardBrightness = Math.Max(10, Math.Min(100, Convert.ToInt32(d["autoGuardBrightness"], CultureInfo.InvariantCulture)));
                if (d.ContainsKey("autoGuardEco")) _autoGuardEco = Convert.ToBoolean(d["autoGuardEco"]);
                if (d.ContainsKey("oledModeHint")) _oledModeHint = Convert.ToBoolean(d["oledModeHint"]);
            }
            catch { }
        }

        private static void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var d = GetConfigDictInternal();
                File.WriteAllText(ConfigPath, _json.Serialize(d));
            }
            catch { }
        }

        private static void LoadHistory()
        {
            try
            {
                if (!File.Exists(HistoryPath)) return;
                var list = _json.Deserialize<List<DayBucket>>(File.ReadAllText(HistoryPath));
                if (list != null) _history = list.OrderByDescending(x => x.date).Take(30).OrderBy(x => x.date).ToList();
            }
            catch { }
        }

        private static string PrepareHistorySaveJson(bool force)
        {
            if (!force && (DateTime.UtcNow - _lastHistSaveUtc).TotalSeconds < 45) return null;
            _lastHistSaveUtc = DateTime.UtcNow;
            try
            {
                return _json.Serialize(_history);
            }
            catch { return null; }
        }

        private static void WriteHistoryJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(HistoryPath, json);
            }
            catch { }
        }

        public static void UpdateTick(Dictionary<string, object> sensors, int batteryPct)
        {
            if (sensors == null) return;
            EnsureInitialized();

            bool hasPower = GetBool(sensors, "hasPower", false);
            bool discharging = GetBool(sensors, "discharging", false);
            bool charging = GetBool(sensors, "charging", false);
            bool powerOnline = GetBool(sensors, "powerOnline", false);
            double remWh = GetDouble(sensors, "remainingWh", 0.0);

            double totalW = GetDouble(sensors, "dischargeW", 0.0);
            double cpuW = 0.0, gpuW = 0.0;
            if (sensors.ContainsKey("powerBreakdown") && sensors["powerBreakdown"] is Dictionary<string, object>)
            {
                var bd = (Dictionary<string, object>)sensors["powerBreakdown"];
                double bdTot = GetDouble(bd, "totalW", 0.0);
                if (!discharging && bdTot > 0.0) totalW = bdTot;
                if (bd.ContainsKey("components") && bd["components"] is List<Dictionary<string, object>>)
                {
                    double pp1W = 0.0;
                    double pp0W = 0.0;
                    foreach (var c in (List<Dictionary<string, object>>)bd["components"])
                    {
                        string k = c.ContainsKey("key") && c["key"] != null ? c["key"].ToString() : "";
                        bool isSub = GetBool(c, "isSubRail", false);
                        double cw = GetDouble(c, "watts", 0.0);
                        if (isSub)
                        {
                            if (k == "gpu" && cw > pp1W) pp1W = cw;
                            else if (k == "cpu" && cw > pp0W) pp0W = cw;
                            continue;
                        }
                        if (k == "cpu") cpuW += cw;
                        else if (k == "gpu") gpuW += cw;
                    }
                    // Prevent double-counting nested iGPU (PP1) inside CPU Package (PKG)
                    if (gpuW <= 0.0 && pp1W > 0.0)
                    {
                        gpuW = pp1W;
                        if (cpuW > pp1W) cpuW -= pp1W;
                        else if (cpuW <= 0.0 && pp0W > 0.0) cpuW = pp0W;
                    }
                }
            }
            if (totalW <= 0.0 && hasPower && discharging) totalW = GetDouble(sensors, "watts", 0.0);

            bool shouldSampleApps;
            lock (_lock)
            {
                shouldSampleApps = (DateTime.UtcNow - _lastAppSampleUtc).TotalMilliseconds >= 2300;
            }
            List<Dictionary<string, object>> sampledApps = null;
            if (shouldSampleApps)
            {
                sampledApps = SamplePerAppPower(cpuW > 0 ? cpuW : totalW * 0.42, gpuW > 0 ? gpuW : totalW * 0.08);
            }

            string alertTitle = null;
            string alertMsg = null;
            string pendingHistoryJson = null;

            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                bool isBat = hasPower && discharging && !powerOnline;
                double dtSec = (_lastTickUtc != DateTime.MinValue) ? Math.Max(0.0, Math.Min(30.0, (now - _lastTickUtc).TotalSeconds)) : 0.0;

                // Reset trip automatically on AC <-> Battery transition
                if (_lastTickUtc == DateTime.MinValue || isBat != _tripOnBattery)
                {
                    ResetTripInternal(isBat, batteryPct);
                }

                if (dtSec > 0.0 && totalW > 0.05 && totalW < 250.0)
                {
                    double addWh = totalW * (dtSec / 3600.0);
                    _tripWhUsed += addWh;
                    _tripTotalSec += dtSec;
                    _tripSumW += totalW;
                    _tripSamples++;
                    if (totalW > _tripPeakW) _tripPeakW = totalW;
                    if (totalW < _tripMinW) _tripMinW = totalW;
                    _tripCurrentPct = batteryPct;

                    // Daily history bucket (local date)
                    string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var b = _history.FirstOrDefault(x => x.date == today);
                    if (b == null)
                    {
                        b = new DayBucket { date = today, wh = 0, peakW = 0, sumW = 0, samples = 0 };
                        _history.Add(b);
                        if (_history.Count > 30) _history = _history.OrderByDescending(x => x.date).Take(30).OrderBy(x => x.date).ToList();
                    }
                    if (isBat || !charging)
                    {
                        b.wh += addWh;
                        b.sumW += totalW;
                        b.samples++;
                        if (totalW > b.peakW) b.peakW = totalW;
                    }
                    pendingHistoryJson = PrepareHistorySaveJson(false);
                }

                if (sampledApps != null)
                {
                    _topApps = sampledApps;
                    _lastAppSampleUtc = now;
                }

                // Vampire spike detection (battery only, needs warm baseline)
                if (isBat && totalW > 0.5)
                {
                    double baseline = _recentW.Count >= 6 ? _recentW.Average() : 0.0;
                    _recentW.Enqueue(totalW);
                    while (_recentW.Count > 12) _recentW.Dequeue();

                    if (baseline > 1.0 && totalW >= _vampireThresholdW && totalW >= baseline * 1.75 && (totalW - baseline) >= 6.0)
                    {
                        if ((now - _lastVampAlertUtc).TotalSeconds >= 45)
                        {
                            _lastVampAlertUtc = now;
                            string culprit = "Unknown";
                            int culpritPid = -1;
                            double culpritW = 0.0;
                            if (_topApps.Count > 0)
                            {
                                var top = _topApps[0];
                                culprit = top["name"].ToString();
                                culpritPid = Convert.ToInt32(top["pid"]);
                                culpritW = GetDouble(top, "watts", 0.0);
                            }

                            _vampAlerts.Insert(0, new Dictionary<string, object>
                            {
                                { "time", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
                                { "watts", Math.Round(totalW, 1) },
                                { "baselineW", Math.Round(baseline, 1) },
                                { "culprit", culprit },
                                { "culpritPid", culpritPid },
                                { "culpritW", Math.Round(culpritW, 2) }
                            });
                            if (_vampAlerts.Count > 8) _vampAlerts.RemoveAt(_vampAlerts.Count - 1);

                            if (_vampireAlerts && (now - _lastBalloonUtc).TotalMinutes >= 5)
                            {
                                _lastBalloonUtc = now;
                                alertTitle = "SysDeck Energy Spike: " + totalW.ToString("0.0", CultureInfo.InvariantCulture) + " W";
                                alertMsg = "Up from " + baseline.ToString("0.0", CultureInfo.InvariantCulture) + " W baseline. Top culprit: " + culprit + ".";
                            }
                        }
                    }
                }
                else if (!isBat && _recentW.Count > 0)
                {
                    _recentW.Clear();
                }

                _lastTickUtc = now;
                _lastTotalW = totalW;
                _lastDischarging = discharging;
                _lastCharging = charging;
                _lastPowerOnline = powerOnline;
                _lastBatteryPct = batteryPct;
                _lastRemWh = remWh;
            }

            if (pendingHistoryJson != null)
            {
                WriteHistoryJson(pendingHistoryJson);
            }

            if (alertTitle != null)
            {
                try { Program.NotifyTray(alertTitle, alertMsg, ToolTipIcon.Warning); } catch { }
            }

            // Smart Unplug Auto-Profile (Battery Guard) — outside main lock (calls WMI/powrprof)
            EvaluateAutoGuard(hasPower, powerOnline, discharging, batteryPct);
        }

        private static void EvaluateAutoGuard(bool hasPower, bool powerOnline, bool discharging, int batteryPct)
        {
            if (!hasPower) return;
            bool enabled, eco;
            int thr, targetBri;
            bool active;
            lock (_lock)
            {
                enabled = _autoGuardEnabled;
                thr = _autoGuardThresholdPct;
                targetBri = _autoGuardBrightness;
                eco = _autoGuardEco;
                active = _guardActive;
                if (!enabled && !active)
                {
                    _guardStatusText = "Disarmed";
                    return;
                }
                if (enabled && !active && (!discharging || batteryPct > thr))
                {
                    _guardStatusText = "Armed (triggers at \u2264" + thr + "%)";
                    return;
                }
            }

            // Trigger when enabled, discharging, and battery <= threshold
            if (enabled && !active && discharging && !powerOnline && batteryPct >= 0 && batteryPct <= thr)
            {
                int savedBri = -1;
                string savedOv = "";
                try
                {
                    var b = Controls.GetBrightness();
                    if (b != null && b.ContainsKey("available") && (bool)b["available"])
                        savedBri = Convert.ToInt32(b["brightness"]);
                }
                catch { }
                try { savedOv = CpuControl.GetCurrentOverlayKey(); } catch { }

                try { Controls.SetBrightness(targetBri); } catch { }
                if (eco)
                {
                    try { CpuControl.SetOverlayKey("efficiency"); } catch { }
                }

                lock (_lock)
                {
                    _guardActive = true;
                    _guardSavedBrightness = savedBri;
                    _guardSavedOverlay = savedOv;
                    _guardStatusText = "ACTIVE (Battery " + batteryPct + "% \u2192 Bri " + targetBri + "%" + (eco ? " + Eco" : "") + ")";
                }
                try { Program.NotifyTray("SysDeck Battery Guard Active", "Battery hit " + batteryPct + "%. Applied brightness " + targetBri + "%" + (eco ? " & Efficiency mode." : "."), ToolTipIcon.Info); } catch { }
                return;
            }

            // Restore automatically when plugged back in (or guard disabled while active)
            if (active && (powerOnline || !enabled))
            {
                int briRestore;
                string ovRestore;
                lock (_lock)
                {
                    briRestore = _guardSavedBrightness;
                    ovRestore = _guardSavedOverlay;
                    _guardActive = false;
                    _guardSavedBrightness = -1;
                    _guardSavedOverlay = "";
                    _guardStatusText = enabled ? "Armed (restored on AC)" : "Disarmed (restored)";
                }
                if (briRestore > 0) { try { Controls.SetBrightness(briRestore); } catch { } }
                if (!string.IsNullOrEmpty(ovRestore)) { try { CpuControl.SetOverlayKey(ovRestore); } catch { } }
                try { Program.NotifyTray("SysDeck Battery Guard", "Restored your previous brightness & power mode.", ToolTipIcon.Info); } catch { }
            }
        }

        private static List<Dictionary<string, object>> SamplePerAppPower(double cpuBudgetW, double gpuBudgetW)
        {
            var result = new List<Dictionary<string, object>>();
            var now = DateTime.UtcNow;
            int cores = Math.Max(1, Environment.ProcessorCount);
            var gpuByPid = Sensors.GetGpuByPidSnapshot();
            bool camActive, micActive;
            string camApp, micApp;
            Sensors.GetActiveCameraMicApps(out camActive, out camApp, out micActive, out micApp);

            var nextPrev = new Dictionary<int, ProcSample>();
            var rawRows = new List<AppPowerRow>();

            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch { return result; }

            double totalCpuPct = 0.0;
            double totalGpuPct = 0.0;
            foreach (var p in procs)
            {
                try
                {
                    int pid = p.Id;
                    if (pid <= 4) continue;
                    string name = p.ProcessName;
                    double totalMs = p.TotalProcessorTime.TotalMilliseconds;
                    double cpuPct = 0.0;

                    ProcSample prev;
                    if (_prevProc.TryGetValue(pid, out prev))
                    {
                        double dtMs = (now - prev.Time).TotalMilliseconds;
                        if (dtMs > 200)
                        {
                            double dCpu = totalMs - prev.TotalMs;
                            if (dCpu > 0) cpuPct = Math.Min(100.0, (dCpu / (dtMs * cores)) * 100.0);
                        }
                    }
                    nextPrev[pid] = new ProcSample { TotalMs = totalMs, Time = now };

                    double gpuPct = 0.0;
                    gpuByPid.TryGetValue(pid, out gpuPct);
                    double memMb = p.WorkingSet64 / (1024.0 * 1024.0);

                    bool usesCam = camActive && !string.IsNullOrEmpty(camApp) && camApp.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool usesMic = micActive && !string.IsNullOrEmpty(micApp) && micApp.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;

                    totalCpuPct += cpuPct;
                    totalGpuPct += gpuPct;

                    if (cpuPct >= 0.05 || gpuPct >= 0.2 || usesCam || usesMic || memMb >= 180)
                    {
                        rawRows.Add(new AppPowerRow
                        {
                            Pid = pid,
                            Name = name,
                            CpuPct = cpuPct,
                            GpuPct = gpuPct,
                            MemMb = memMb,
                            UsesCam = usesCam,
                            UsesMic = usesMic
                        });
                    }
                }
                catch { }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            lock (_lock) { _prevProc = nextPrev; }

            // Aggregate by app name so multi-process browsers (Brave/Edge/Chrome) read cleanly
            var grouped = new Dictionary<string, AppPowerRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rawRows)
            {
                double estW = 0.0;
                if (totalCpuPct > 0.1) estW += (r.CpuPct / totalCpuPct) * Math.Max(0.2, cpuBudgetW);
                if (totalGpuPct > 0.1) estW += (r.GpuPct / totalGpuPct) * Math.Max(0.05, gpuBudgetW);
                if (r.UsesCam) estW += 0.95;
                if (r.UsesMic) estW += 0.15;

                AppPowerRow g;
                if (!grouped.TryGetValue(r.Name, out g))
                {
                    g = new AppPowerRow { Pid = r.Pid, Name = r.Name, TopPidCpu = r.CpuPct };
                    grouped[r.Name] = g;
                }
                g.CpuPct += r.CpuPct;
                g.GpuPct += r.GpuPct;
                g.MemMb += r.MemMb;
                g.Watts += estW;
                g.ProcCount++;
                g.UsesCam = g.UsesCam || r.UsesCam;
                g.UsesMic = g.UsesMic || r.UsesMic;
                if (r.CpuPct > g.TopPidCpu) { g.TopPidCpu = r.CpuPct; g.Pid = r.Pid; }
            }

            double sumW = grouped.Values.Sum(x => x.Watts);
            foreach (var g in grouped.Values.OrderByDescending(x => x.Watts).ThenByDescending(x => x.CpuPct).Take(10))
            {
                result.Add(new Dictionary<string, object>
                {
                    { "pid", g.Pid },
                    { "name", g.Name },
                    { "procs", g.ProcCount },
                    { "watts", Math.Round(g.Watts, 2) },
                    { "sharePct", sumW > 0.05 ? Math.Round((g.Watts / sumW) * 100.0, 1) : 0.0 },
                    { "cpuPct", Math.Round(g.CpuPct, 1) },
                    { "gpuPct", Math.Round(g.GpuPct, 1) },
                    { "memMb", Math.Round(g.MemMb, 0) },
                    { "usesCam", g.UsesCam },
                    { "usesMic", g.UsesMic },
                    { "protected", Program.IsProtectedProcess(g.Name) }
                });
            }
            return result;
        }

        private class AppPowerRow
        {
            public int Pid;
            public string Name;
            public double CpuPct;
            public double GpuPct;
            public double MemMb;
            public double Watts;
            public double TopPidCpu;
            public int ProcCount;
            public bool UsesCam;
            public bool UsesMic;
        }

        public static Dictionary<string, object> GetDisplayInfo()
        {
            return GetDisplayInfoInternal();
        }

        private static Dictionary<string, object> GetDisplayInfoInternal()
        {
            var cached = _displayInfo;
            if (cached != null && (DateTime.UtcNow - _lastDisplayCheckUtc).TotalSeconds < 10)
                return cached;

            _lastDisplayCheckUtc = DateTime.UtcNow;
            try
            {
                var dm = new DEVMODE();
                dm.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm))
                {
                    int hz = (int)dm.dmDisplayFrequency;
                    int w = (int)dm.dmPelsWidth;
                    int h = (int)dm.dmPelsHeight;
                    double estHzSavingsW = hz >= 90 ? 0.65 : 0.0;
                    _displayInfo = new Dictionary<string, object>
                    {
                        { "available", true },
                        { "width", w },
                        { "height", h },
                        { "refreshHz", hz },
                        { "isHighRefresh", hz >= 90 },
                        { "est60HzSavingsW", estHzSavingsW }
                    };
                    return _displayInfo;
                }
            }
            catch { }
            _displayInfo = new Dictionary<string, object>
            {
                { "available", false },
                { "width", 0 },
                { "height", 0 },
                { "refreshHz", 60 },
                { "isHighRefresh", false },
                { "est60HzSavingsW", 0.0 }
            };
            return _displayInfo;
        }

        private static void ResetTripInternal(bool isBattery, int batteryPct)
        {
            _tripStartUtc = DateTime.UtcNow;
            _tripOnBattery = isBattery;
            _tripStartPct = batteryPct;
            _tripCurrentPct = batteryPct;
            _tripWhUsed = 0.0;
            _tripTotalSec = 0.0;
            _tripSumW = 0.0;
            _tripPeakW = 0.0;
            _tripMinW = double.MaxValue;
            _tripSamples = 0;
        }

        public static Dictionary<string, object> ResetTrip()
        {
            EnsureInitialized();
            lock (_lock)
            {
                ResetTripInternal(_lastDischarging && !_lastPowerOnline, _lastBatteryPct);
            }
            return new Dictionary<string, object> { { "ok", true }, { "message", "Trip computer reset." } };
        }

        public static Dictionary<string, object> ClearAlerts()
        {
            lock (_lock) { _vampAlerts.Clear(); }
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> ThrottleProcess(int pid)
        {
            if (pid <= 4) return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid PID." } };
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (Program.IsProtectedProcess(p.ProcessName))
                        return new Dictionary<string, object> { { "ok", false }, { "message", p.ProcessName + " is a protected system process." } };
                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                    return new Dictionary<string, object> { { "ok", true }, { "message", "Lowered " + p.ProcessName + " (PID " + pid + ") to BelowNormal priority." } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not throttle process: " + ex.Message } };
            }
        }

        public static Dictionary<string, object> OpenDisplaySettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
                return new Dictionary<string, object> { { "ok", true } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        private static Dictionary<string, object> GetConfigDictInternal()
        {
            return new Dictionary<string, object>
            {
                { "ratePerKwh", Math.Round(_ratePerKwh, 3) },
                { "currency", _currency },
                { "vampireAlerts", _vampireAlerts },
                { "vampireThresholdW", Math.Round(_vampireThresholdW, 1) },
                { "autoGuardEnabled", _autoGuardEnabled },
                { "autoGuardThresholdPct", _autoGuardThresholdPct },
                { "autoGuardBrightness", _autoGuardBrightness },
                { "autoGuardEco", _autoGuardEco },
                { "oledModeHint", _oledModeHint }
            };
        }

        public static Dictionary<string, object> UpdateConfig(Dictionary<string, object> body)
        {
            EnsureInitialized();
            if (body != null)
            {
                lock (_lock)
                {
                    if (body.ContainsKey("ratePerKwh")) _ratePerKwh = Math.Max(0.0, Math.Min(10.0, GetDouble(body, "ratePerKwh", _ratePerKwh)));
                    if (body.ContainsKey("currency") && body["currency"] != null)
                    {
                        string c = body["currency"].ToString().Trim();
                        if (c.Length >= 1 && c.Length <= 4) _currency = c;
                    }
                    if (body.ContainsKey("vampireAlerts")) _vampireAlerts = GetBool(body, "vampireAlerts", _vampireAlerts);
                    if (body.ContainsKey("vampireThresholdW")) _vampireThresholdW = Math.Max(6.0, Math.Min(120.0, GetDouble(body, "vampireThresholdW", _vampireThresholdW)));
                    if (body.ContainsKey("autoGuardEnabled")) _autoGuardEnabled = GetBool(body, "autoGuardEnabled", _autoGuardEnabled);
                    if (body.ContainsKey("autoGuardThresholdPct")) _autoGuardThresholdPct = Math.Max(5, Math.Min(80, GetInt(body, "autoGuardThresholdPct", _autoGuardThresholdPct)));
                    if (body.ContainsKey("autoGuardBrightness")) _autoGuardBrightness = Math.Max(10, Math.Min(100, GetInt(body, "autoGuardBrightness", _autoGuardBrightness)));
                    if (body.ContainsKey("autoGuardEco")) _autoGuardEco = GetBool(body, "autoGuardEco", _autoGuardEco);
                    if (body.ContainsKey("oledModeHint")) _oledModeHint = GetBool(body, "oledModeHint", _oledModeHint);
                    SaveConfig();
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "config", GetConfigDictInternal() } };
        }

        public static Dictionary<string, object> GetLabSnapshot()
        {
            EnsureInitialized();
            var display = GetDisplayInfoInternal();

            lock (_lock)
            {
                double elapsedSec = Math.Max(0, (DateTime.UtcNow - _tripStartUtc).TotalSeconds);
                double avgW = (_tripTotalSec >= 1.0 && _tripWhUsed > 0.0)
                    ? (_tripWhUsed / (_tripTotalSec / 3600.0))
                    : (_tripSamples > 0 ? (_tripSumW / _tripSamples) : _lastTotalW);
                double minW = _tripMinW == double.MaxValue ? 0.0 : _tripMinW;
                int projMin = -1;
                if (_tripOnBattery && avgW > 0.3 && _lastRemWh > 0)
                    projMin = (int)Math.Round((_lastRemWh / avgW) * 60.0);

                string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var todayBucket = _history.FirstOrDefault(x => x.date == today);
                double todayWh = todayBucket != null ? todayBucket.wh : 0.0;
                double avgDailyWh = _history.Count > 0 ? _history.Average(x => x.wh) : todayWh;
                if (avgDailyWh < todayWh) avgDailyWh = todayWh;

                double todayCost = (todayWh / 1000.0) * _ratePerKwh;
                double monthCost = ((avgDailyWh * 30.0) / 1000.0) * _ratePerKwh;
                double yearCost = ((avgDailyWh * 365.0) / 1000.0) * _ratePerKwh;

                var histOut = _history.OrderBy(x => x.date).Select(x => new Dictionary<string, object>
                {
                    { "date", x.date },
                    { "wh", Math.Round(x.wh, 2) },
                    { "peakW", Math.Round(x.peakW, 1) },
                    { "avgW", x.samples > 0 ? Math.Round(x.sumW / x.samples, 1) : 0.0 }
                }).ToList();

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "liveWatts", Math.Round(_lastTotalW, 2) },
                    { "discharging", _lastDischarging },
                    { "charging", _lastCharging },
                    { "powerOnline", _lastPowerOnline },
                    { "batteryPct", _lastBatteryPct },
                    { "remainingWh", Math.Round(_lastRemWh, 1) },
                    { "display", display },
                    { "config", GetConfigDictInternal() },
                    { "guardActive", _guardActive },
                    { "guardStatus", _guardStatusText },
                    {
                        "trip", new Dictionary<string, object>
                        {
                            { "onBattery", _tripOnBattery },
                            { "elapsedSec", (int)Math.Round(elapsedSec) },
                            { "startPct", _tripStartPct },
                            { "currentPct", _tripCurrentPct },
                            { "whUsed", Math.Round(_tripWhUsed, 2) },
                            { "avgW", Math.Round(avgW, 2) },
                            { "peakW", Math.Round(_tripPeakW, 2) },
                            { "minW", Math.Round(minW, 2) },
                            { "samples", _tripSamples },
                            { "projectedLeftMin", projMin }
                        }
                    },
                    {
                        "cost", new Dictionary<string, object>
                        {
                            { "currency", _currency },
                            { "ratePerKwh", Math.Round(_ratePerKwh, 3) },
                            { "todayWh", Math.Round(todayWh, 2) },
                            { "todayCost", Math.Round(todayCost, 4) },
                            { "monthEstCost", Math.Round(monthCost, 2) },
                            { "yearEstCost", Math.Round(yearCost, 2) }
                        }
                    },
                    { "history", histOut },
                    { "vampAlerts", new List<Dictionary<string, object>>(_vampAlerts) },
                    { "topApps", new List<Dictionary<string, object>>(_topApps) }
                };
            }
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToBoolean(d[k]); } catch { return def; }
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToInt32(d[k]); } catch { return def; }
        }

        private static double GetDouble(Dictionary<string, object> d, string k, double def)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToDouble(d[k], CultureInfo.InvariantCulture); } catch { return def; }
        }
    }
}
