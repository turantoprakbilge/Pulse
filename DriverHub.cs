using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace PulseApp
{
    internal static class DriverHub
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

        private static readonly object _lock = new object();
        private static bool _scanning = false;
        private static string _statusText = "Idle";
        private static double _progressPct = 0.0;
        private static string _lastScanTime = "";
        private static string _error = "";

        private static bool _updating = false;
        private static string _updateStatusText = "";
        private static double _updateProgressPct = 0.0;
        private static bool _rebootRequired = false;
        private static List<Dictionary<string, object>> _updateLog = new List<Dictionary<string, object>>();
        private static Dictionary<string, object> _lastUpdateSummary = new Dictionary<string, object>();

        private static Dictionary<string, object> _bios = new Dictionary<string, object>();
        private static List<Dictionary<string, object>> _firmware = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _problems = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _drivers = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _catalogUpdates = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _wuUpdates = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _vendorLinks = new List<Dictionary<string, object>>();
        private static List<string> _oemApps = new List<string>();
        private static List<Dictionary<string, object>> _docks = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _peripherals = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _stagedOutranked = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _safetyFiltered = new List<Dictionary<string, object>>();
        private static List<string> _companionApps = new List<string>();
        private static string _dockStatus = "Not scanned yet";
        private static int _catalogQueriedCount = 0;
        private static string _wuStatus = "Not scanned yet";
        private static string _catalogStatus = "Not scanned yet";

        private static string _cachedArch = null;

        private const int MaxLogEntries = 140;

        public static Dictionary<string, object> StartScan()
        {
            lock (_lock)
            {
                if (_updating)
                    return new Dictionary<string, object> { { "ok", false }, { "busy", true }, { "message", "An update is currently running. Wait for it to finish before scanning." } };
                if (_scanning)
                    return new Dictionary<string, object> { { "ok", true }, { "alreadyScanning", true } };

                _scanning = true;
                _statusText = "Reading BIOS, firmware & signed driver inventory...";
                _progressPct = 8.0;
                _error = "";
                _wuStatus = "Pending...";
                _catalogStatus = "Pending...";
                _catalogQueriedCount = 0;
            }

            var t = new Thread(RunScanWorker);
            t.IsBackground = true;
            t.Name = "PulseDriverHubScan";
            t.Start();

            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> GetStatus()
        {
            lock (_lock)
            {
                int newerCatalog = _catalogUpdates.Count(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]));
                return new Dictionary<string, object>
                {
                    { "scanning", _scanning },
                    { "statusText", _statusText },
                    { "progressPct", Math.Round(_progressPct, 0) },
                    { "lastScanTime", _lastScanTime },
                    { "error", _error },
                    { "updating", _updating },
                    { "updateStatusText", _updateStatusText },
                    { "updateProgressPct", Math.Round(_updateProgressPct, 0) },
                    { "rebootRequired", _rebootRequired },
                    { "updateLog", new List<Dictionary<string, object>>(_updateLog) },
                    { "lastUpdateSummary", new Dictionary<string, object>(_lastUpdateSummary) },
                    { "bios", _bios },
                    { "firmware", new List<Dictionary<string, object>>(_firmware) },
                    { "problems", new List<Dictionary<string, object>>(_problems) },
                    { "drivers", new List<Dictionary<string, object>>(_drivers) },
                    { "catalogUpdates", new List<Dictionary<string, object>>(_catalogUpdates) },
                    { "catalogNewerCount", newerCatalog },
                    { "catalogQueriedCount", _catalogQueriedCount },
                    { "catalogStatus", _catalogStatus },
                    { "wuUpdates", new List<Dictionary<string, object>>(_wuUpdates) },
                    { "wuStatus", _wuStatus },
                    { "vendorLinks", new List<Dictionary<string, object>>(_vendorLinks) },
                    { "oemApps", new List<string>(_oemApps) },
                    { "docks", new List<Dictionary<string, object>>(_docks) },
                    { "peripherals", new List<Dictionary<string, object>>(_peripherals) },
                    { "dockStatus", _dockStatus },
                    { "stagedOutranked", new List<Dictionary<string, object>>(_stagedOutranked) },
                    { "safetyFiltered", new List<Dictionary<string, object>>(_safetyFiltered) },
                    { "companionApps", new List<string>(_companionApps) },
                    { "isAdmin", Controls.IsElevated() },
                    { "osArch", DetectSystemArch() },
                    { "powerOnline", SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online },
                    { "batteryPct", (int)Math.Round(SystemInformation.PowerStatus.BatteryLifePercent * 100.0) }
                };
            }
        }

        private static void AppendLog(string level, string message)
        {
            lock (_lock)
            {
                _updateLog.Add(new Dictionary<string, object>
                {
                    { "time", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
                    { "level", level },
                    { "message", message }
                });
                if (_updateLog.Count > MaxLogEntries)
                    _updateLog.RemoveRange(0, _updateLog.Count - MaxLogEntries);
            }
        }

        private static void SetUpdateProgress(string text, double pct)
        {
            lock (_lock)
            {
                _updateStatusText = text;
                _updateProgressPct = Math.Max(0.0, Math.Min(100.0, pct));
            }
        }

        private static string DetectSystemArch()
        {
            if (!string.IsNullOrEmpty(_cachedArch)) return _cachedArch;
            string result = "";
            try
            {
                ushort procMachine = 0;
                ushort nativeMachine = 0;
                if (IsWow64Process2(Process.GetCurrentProcess().Handle, out procMachine, out nativeMachine))
                {
                    if (nativeMachine == 0xAA64) result = "ARM64";
                    else if (nativeMachine == 0x8664) result = "AMD64";
                    else if (nativeMachine == 0x014C) result = "x86";
                }
            }
            catch { }

            if (string.IsNullOrEmpty(result))
            {
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT OSArchitecture FROM Win32_OperatingSystem"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string oa = (o["OSArchitecture"] ?? "").ToString().ToUpperInvariant();
                                if (oa.Contains("ARM")) result = "ARM64";
                                else if (oa.Contains("64")) result = "AMD64";
                                else if (oa.Contains("32")) result = "x86";
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(result))
            {
                string pa = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
                if (pa.Contains("ARM")) result = "ARM64";
                else if (pa.Contains("64") || Environment.Is64BitOperatingSystem) result = "AMD64";
                else result = "x86";
            }

            _cachedArch = result;
            return result;
        }

        private static bool CheckFirmwarePowerGate(out string blockReason)
        {
            var ps = SystemInformation.PowerStatus;
            int batPct = (int)Math.Round(ps.BatteryLifePercent * 100.0);
            bool noBattery = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == BatteryChargeStatus.NoSystemBattery;

            if (!noBattery && ps.PowerLineStatus != PowerLineStatus.Online)
            {
                blockReason = "SAFETY BLOCK: Plug in AC charger before installing BIOS/Firmware updates.";
                return false;
            }
            if (!noBattery && batPct < 40)
            {
                blockReason = "SAFETY BLOCK: Charge battery to at least 40% (currently " + batPct + "%) before installing firmware.";
                return false;
            }
            blockReason = "";
            return true;
        }

        private static string GetSystemToolPath(string exeName)
        {
            string sysDir = Environment.SystemDirectory;
            if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem)
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string sysNative = Path.Combine(winDir, "Sysnative", exeName);
                if (File.Exists(sysNative)) return sysNative;
            }
            return Path.Combine(sysDir, exeName);
        }

        private static void ConfigureTls()
        {
            try
            {
                // Enable TLS 1.2 (and TLS 1.3 if supported by OS/.NET runtime)
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288; } catch { }
            }
            catch { }
            if (ServicePointManager.DefaultConnectionLimit < 12)
                ServicePointManager.DefaultConnectionLimit = 12;
        }

        private sealed class TimeoutWebClient : WebClient
        {
            private readonly int _timeoutMs;
            public TimeoutWebClient(int timeoutMs) { _timeoutMs = timeoutMs; }
            protected override WebRequest GetWebRequest(Uri address)
            {
                WebRequest req = base.GetWebRequest(address);
                if (req != null) req.Timeout = _timeoutMs;
                return req;
            }
        }

        private class LocalDriver
        {
            public string DeviceClass;
            public string DeviceName;
            public string DeviceId;
            public string Manufacturer;
            public string Provider;
            public string InfName;
            public string DriverVersion;
            public DateTime DriverDate;
            public bool HasDate;
            public bool IsInbox;
            public string HardwareId;
            public List<string> AllHardwareIds;
            public string MatchingDeviceId;
            public string SubsysQuery;
            public string CatalogQuery;
            public int AgeDays;
        }

        private class CatalogCandidate
        {
            public string UpdateId;
            public string Title;
            public string Product;
            public string Category;
            public string DateStr;
            public DateTime Date;
            public bool HasDate;
            public string VersionStr;
            public Version VersionObj;
            public string Size;
            public string SearchUrl;
            public bool FromSubsysSearch;
            public int Score;
        }

        private class ScopedViewInfo
        {
            public string Architecture = "";
            public string Company = "";
            public string DriverManufacturer = "";
            public string DriverClass = "";
            public string DriverModel = "";
            public string DriverProvider = "";
            public string VersionStr = "";
            public Version VersionObj = null;
            public string VersionDateStr = "";
            public DateTime VersionDate = DateTime.MinValue;
            public bool HasVersionDate = false;
            public List<string> SupportedHardwareIds = new List<string>();
        }

        private static void RunScanWorker()
        {
            RunScanCore(true);
        }

        private static void RunScanCore(bool manageScanningFlag)
        {
            try
            {
                ConfigureTls();
                string osArch = DetectSystemArch();

                // 1. Local BIOS, System, Firmware & Signed Drivers
                string sysMfg = "", sysModel = "", cpuName = "";
                var biosDict = new Dictionary<string, object>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                sysMfg = (o["Manufacturer"] ?? "").ToString().Trim();
                                sysModel = (o["Model"] ?? "").ToString().Trim();
                            }
                        }
                    }
                    using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o) { cpuName = (o["Name"] ?? "").ToString().Trim(); break; }
                        }
                    }
                    using (var s = new ManagementObjectSearcher("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string dtStr = "Unknown";
                                if (o["ReleaseDate"] != null)
                                {
                                    try
                                    {
                                        DateTime bd = ManagementDateTimeConverter.ToDateTime(o["ReleaseDate"].ToString());
                                        dtStr = bd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                                    }
                                    catch { }
                                }
                                biosDict["manufacturer"] = (o["Manufacturer"] ?? sysMfg).ToString().Trim();
                                biosDict["version"] = (o["SMBIOSBIOSVersion"] ?? "Unknown").ToString().Trim();
                                biosDict["releaseDate"] = dtStr;
                                biosDict["system"] = (sysMfg + " " + sysModel).Trim();
                                biosDict["cpu"] = cpuName;
                                biosDict["arch"] = osArch;
                                break;
                            }
                        }
                    }
                }
                catch { }

                if (!biosDict.ContainsKey("arch") || string.IsNullOrEmpty(biosDict["arch"].ToString()))
                    biosDict["arch"] = osArch;

                var oemApps = DetectOemApps();
                var companionApps = DriverResearch.DetectCompanionApps();

                // Fetch Win32_PnPEntity & Win32_PnPSignedDriver ONCE and share with DriverResearch (no duplicate WMI scans!)
                var pnpSnapshots = new List<DriverResearch.PnpEntitySnapshot>();
                var problems = new List<Dictionary<string, object>>();
                var firmwareList = new List<Dictionary<string, object>>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Name, DeviceID, PNPClass, ConfigManagerErrorCode, Status, HardwareID FROM Win32_PnPEntity"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string name = (o["Name"] ?? "").ToString().Trim();
                                string devId = (o["DeviceID"] ?? "").ToString().Trim();
                                string cls = (o["PNPClass"] ?? "").ToString().Trim();
                                string status = (o["Status"] ?? "OK").ToString().Trim();
                                uint code = o["ConfigManagerErrorCode"] != null ? Convert.ToUInt32(o["ConfigManagerErrorCode"]) : 0;
                                pnpSnapshots.Add(new DriverResearch.PnpEntitySnapshot
                                {
                                    Name = name,
                                    DeviceId = devId,
                                    PnpClass = cls,
                                    ErrorCode = code,
                                    Status = status,
                                    HardwareIds = o["HardwareID"] as string[]
                                });

                                if (code != 0)
                                {
                                    problems.Add(new Dictionary<string, object>
                                    {
                                        { "name", name },
                                        { "class", cls },
                                        { "code", (int)code },
                                        { "meaning", ExplainPnpCode((int)code) },
                                        { "deviceId", devId }
                                    });
                                }
                                if (string.Equals(cls, "Firmware", StringComparison.OrdinalIgnoreCase))
                                {
                                    firmwareList.Add(new Dictionary<string, object>
                                    {
                                        { "name", name },
                                        { "status", status },
                                        { "deviceId", devId }
                                    });
                                }
                            }
                        }
                    }
                }
                catch { }

                var signedSnapshots = new List<DriverResearch.SignedDriverSnapshot>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT DeviceClass, DeviceName, DeviceID, Manufacturer, DriverProviderName, InfName, DriverVersion, DriverDate, HardWareID FROM Win32_PnPSignedDriver"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                signedSnapshots.Add(new DriverResearch.SignedDriverSnapshot
                                {
                                    DeviceClass = (o["DeviceClass"] ?? "").ToString().Trim(),
                                    DeviceName = (o["DeviceName"] ?? "").ToString().Trim(),
                                    DeviceId = (o["DeviceID"] ?? "").ToString().Trim(),
                                    Manufacturer = (o["Manufacturer"] ?? "").ToString().Trim(),
                                    Provider = (o["DriverProviderName"] ?? "").ToString().Trim(),
                                    InfName = (o["InfName"] ?? "").ToString().Trim(),
                                    DriverVersion = (o["DriverVersion"] ?? "").ToString().Trim(),
                                    DriverDateRaw = o["DriverDate"] != null ? o["DriverDate"].ToString() : null,
                                    HardwareId = (o["HardWareID"] ?? "").ToString().Trim()
                                });
                            }
                        }
                    }
                }
                catch { }

                List<Dictionary<string, object>> docks;
                List<Dictionary<string, object>> peripherals;
                string dockSummary;
                lock (_lock)
                {
                    _progressPct = 16.0;
                    _statusText = "Discovering connected docks, USB peripherals & firmware...";
                    _safetyFiltered = new List<Dictionary<string, object>>();
                }
                DriverResearch.ScanDocksAndPeripherals(companionApps, pnpSnapshots, signedSnapshots, out docks, out peripherals, out dockSummary);
                var vendorLinks = BuildVendorLinks(sysMfg, sysModel, cpuName, docks, peripherals);

                // Key Signed Drivers (enriched via Win32_PnPEntity.GetDeviceProperties to avoid WMI locale-swapped dates
                // and capture full HardwareIDs + MatchingDeviceId for OEM SUBSYS rank detection)
                var propMap = LoadPnpEntityPropertiesMap();
                var allLocal = new List<LocalDriver>();
                var keyClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "DISPLAY", "NET", "BLUETOOTH", "MEDIA", "FIRMWARE", "SCSIADAPTER", "CAMERA", "COMPUTE",
                    "COMPUTEACCELERATOR", "BIOMETRIC", "MONITOR", "SYSTEM", "SOFTWARECOMPONENT", "AUDIOPROCESSINGOBJECT"
                };
                foreach (var o in signedSnapshots)
                {
                    string name = o.DeviceName;
                    string cls = o.DeviceClass;
                    if (string.IsNullOrEmpty(name) || !keyClasses.Contains(cls)) continue;

                    string devId = o.DeviceId;
                    string hwid = o.HardwareId;
                    string ver = o.DriverVersion;
                    string mfg = o.Manufacturer;
                    string provider = o.Provider;
                    string infName = o.InfName;
                    string matchingId = "";
                    var allHwids = new List<string>();

                    DateTime dd = DateTime.MinValue;
                    bool hasDate = false;
                    if (o.DriverDateRaw != null)
                    {
                        try
                        {
                            dd = ManagementDateTimeConverter.ToDateTime(o.DriverDateRaw);
                            hasDate = dd.Year >= 1995;
                        }
                        catch { }
                    }

                    Dictionary<string, object> pnpProps;
                    if (!string.IsNullOrEmpty(devId) && propMap.TryGetValue(devId, out pnpProps))
                    {
                        object vObj;
                        if (pnpProps.TryGetValue("DriverDate", out vObj) && vObj is DateTime)
                        {
                            DateTime pd = (DateTime)vObj;
                            if (pd.Year >= 1995) { dd = pd; hasDate = true; }
                        }
                        if (pnpProps.TryGetValue("DriverVersion", out vObj) && vObj != null)
                        {
                            string pv = vObj.ToString().Trim();
                            if (!string.IsNullOrEmpty(pv)) ver = pv;
                        }
                        if (pnpProps.TryGetValue("DriverInfPath", out vObj) && vObj != null)
                        {
                            string pi = vObj.ToString().Trim();
                            if (!string.IsNullOrEmpty(pi)) infName = pi;
                        }
                        if (pnpProps.TryGetValue("DriverProvider", out vObj) && vObj != null)
                        {
                            string pp = vObj.ToString().Trim();
                            if (!string.IsNullOrEmpty(pp)) provider = pp;
                        }
                        if (pnpProps.TryGetValue("MatchingDeviceId", out vObj) && vObj != null)
                        {
                            matchingId = vObj.ToString().Trim();
                        }
                        if (pnpProps.TryGetValue("HardwareIds", out vObj) && vObj is string[])
                        {
                            foreach (string h in (string[])vObj)
                            {
                                string ht = (h ?? "").Trim();
                                if (!string.IsNullOrEmpty(ht) && !allHwids.Contains(ht, StringComparer.OrdinalIgnoreCase))
                                    allHwids.Add(ht);
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(hwid) && !allHwids.Contains(hwid, StringComparer.OrdinalIgnoreCase))
                        allHwids.Insert(0, hwid);
                    if (allHwids.Count > 0 && string.IsNullOrEmpty(hwid))
                        hwid = allHwids[0];

                    bool isInbox = hasDate && dd.Year <= 2007;
                    int ageDays = (hasDate && !isInbox) ? Math.Max(0, (int)(DateTime.Now - dd).TotalDays) : -1;

                    string subsysQ = ExtractSubsysQuery(allHwids);
                    string baseQ = ExtractCatalogQuery(hwid);
                    if (string.IsNullOrEmpty(baseQ))
                    {
                        foreach (string h in allHwids)
                        {
                            baseQ = ExtractCatalogQuery(h);
                            if (!string.IsNullOrEmpty(baseQ)) break;
                        }
                    }

                    allLocal.Add(new LocalDriver
                    {
                        DeviceClass = cls,
                        DeviceName = name,
                        DeviceId = devId,
                        Manufacturer = mfg,
                        Provider = provider,
                        InfName = infName,
                        DriverVersion = ver,
                        DriverDate = dd,
                        HasDate = hasDate,
                        IsInbox = isInbox,
                        HardwareId = hwid,
                        AllHardwareIds = allHwids,
                        MatchingDeviceId = matchingId,
                        SubsysQuery = subsysQ,
                        CatalogQuery = baseQ,
                        AgeDays = ageDays
                    });
                }

                var keyDrivers = allLocal
                    .Where(d => !d.IsInbox)
                    .GroupBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(x => x.DriverDate).First())
                    .OrderBy(d => d.DeviceClass)
                    .ThenBy(d => d.DeviceName)
                    .ToList();

                var driverOut = keyDrivers.Select(d => new Dictionary<string, object>
                {
                    { "class", d.DeviceClass },
                    { "name", d.DeviceName },
                    { "deviceId", d.DeviceId },
                    { "manufacturer", d.Manufacturer },
                    { "provider", d.Provider },
                    { "infName", d.InfName },
                    { "version", d.DriverVersion },
                    { "date", d.HasDate ? d.DriverDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "Unknown" },
                    { "ageDays", d.AgeDays },
                    { "aged", d.AgeDays >= 365 },
                    { "hardwareId", d.HardwareId },
                    { "hardwareIds", d.AllHardwareIds },
                    { "matchingDeviceId", d.MatchingDeviceId },
                    { "subsysQuery", d.SubsysQuery },
                    { "catalogQuery", d.CatalogQuery }
                }).ToList();

                var stagedOutranked = DriverResearch.DetectStagedOutrankedDrivers(driverOut);

                lock (_lock)
                {
                    _bios = biosDict;
                    _firmware = firmwareList;
                    _problems = problems;
                    _drivers = driverOut;
                    _vendorLinks = vendorLinks;
                    _oemApps = oemApps;
                    _companionApps = companionApps;
                    _docks = docks;
                    _peripherals = peripherals;
                    _dockStatus = dockSummary;
                    _stagedOutranked = stagedOutranked;
                    _progressPct = 32.0;
                    _statusText = "Querying Microsoft Update Catalog by hardware ID (official stable only)...";
                }

                // 2. Direct Microsoft Update Catalog HWID scan (skip noisy inbox-only system devices)
                var catalogCandidates = keyDrivers
                    .Where(d => !string.IsNullOrEmpty(d.CatalogQuery) &&
                                !string.IsNullOrEmpty(d.Provider) &&
                                !d.Provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(d => d.CatalogQuery, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderBy(d => PriorityRank(d.DeviceClass))
                    .Take(28)
                    .ToList();

                var catalogResults = new List<Dictionary<string, object>>();
                int queried = 0;
                int catOk = 0;
                int catErr = 0;
                int totalCand = Math.Max(1, catalogCandidates.Count);
                System.Threading.Tasks.Parallel.ForEach(
                    catalogCandidates,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 },
                    drv =>
                    {
                        Dictionary<string, object> found = null;
                        bool ok = false;
                        try
                        {
                            found = QueryCatalogForDriver(drv, osArch, sysMfg);
                            ok = true;
                        }
                        catch { }

                        int qNow = Interlocked.Increment(ref queried);
                        lock (_lock)
                        {
                            if (ok)
                            {
                                catOk++;
                                if (found != null) catalogResults.Add(found);
                            }
                            else
                            {
                                catErr++;
                            }
                            _catalogQueriedCount = qNow;
                            _progressPct = 32.0 + (qNow / (double)totalCand) * 40.0;
                            _statusText = "Catalog check (" + qNow + "/" + catalogCandidates.Count + "): " + drv.DeviceName;
                        }
                    });

                catalogResults = catalogResults
                    .OrderByDescending(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]))
                    .ThenByDescending(x => x.ContainsKey("firmwareAdvisory") && Convert.ToBoolean(x["firmwareAdvisory"]))
                    .ThenByDescending(x => x.ContainsKey("oemLocked") && Convert.ToBoolean(x["oemLocked"]))
                    .ThenBy(x => x["deviceName"].ToString())
                    .ToList();

                lock (_lock)
                {
                    _catalogUpdates = catalogResults;
                    int newer = catalogResults.Count(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]));
                    int oemPinned = catalogResults.Count(x => x.ContainsKey("oemLocked") && Convert.ToBoolean(x["oemLocked"]));
                    int fwAdv = catalogResults.Count(x => x.ContainsKey("firmwareAdvisory") && Convert.ToBoolean(x["firmwareAdvisory"]));
                    string extra = "";
                    if (oemPinned > 0) extra += " · " + oemPinned + " OEM-pinned";
                    if (fwAdv > 0) extra += " · " + fwAdv + " BIOS check";
                    if (catErr > 0) extra += " · " + catErr + " error(s)";
                    _catalogStatus = "Checked " + catOk + "/" + catalogCandidates.Count + " hardware IDs · " + newer + " auto-installable" + extra;
                    _progressPct = 76.0;
                    _statusText = "Checking Windows Update Agent queue (drivers & UEFI firmware)...";
                }

                // 3. Windows Update Agent COM (Type='Driver')
                var wuList = new List<Dictionary<string, object>>();
                string wuStat = "OK";
                try
                {
                    Type tSess = Type.GetTypeFromProgID("Microsoft.Update.Session");
                    if (tSess == null)
                    {
                        wuStat = "Windows Update COM unavailable";
                    }
                    else
                    {
                        dynamic sess = Activator.CreateInstance(tSess);
                        dynamic searcher = sess.CreateUpdateSearcher();
                        searcher.Online = true;
                        dynamic res = searcher.Search("IsInstalled=0 and Type='Driver'");
                        int count = (int)res.Updates.Count;
                        for (int i = 0; i < count; i++)
                        {
                            dynamic u = res.Updates.Item(i);
                            string title = "";
                            string drvClass = "";
                            string model = "";
                            string verDate = "";
                            string updateId = "";
                            bool isFirmware = false;
                            double sizeMb = 0;
                            try { title = Convert.ToString(u.Title); } catch { }
                            try { drvClass = Convert.ToString(u.DriverClass); } catch { }
                            try { model = Convert.ToString(u.DriverModel); } catch { }
                            try { verDate = Convert.ToDateTime(u.DriverVerDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } catch { }
                            try { updateId = Convert.ToString(u.Identity.UpdateID); } catch { }
                            try { sizeMb = Math.Round(Convert.ToDouble(u.MaxDownloadSize) / (1024.0 * 1024.0), 1); } catch { }
                            isFirmware = (drvClass.IndexOf("Firmware", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                         (title.IndexOf("Firmware", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                         (title.IndexOf("BIOS", StringComparison.OrdinalIgnoreCase) >= 0);

                            wuList.Add(new Dictionary<string, object>
                            {
                                { "updateId", updateId },
                                { "title", title },
                                { "driverClass", drvClass },
                                { "model", model },
                                { "date", verDate },
                                { "sizeMb", sizeMb },
                                { "isFirmware", isFirmware }
                            });
                        }
                        wuStat = count == 0 ? "0 queued in Windows Update" : (count + " update(s) ready in Windows Update");
                    }
                }
                catch (Exception ex)
                {
                    wuStat = "WU scan error: " + ex.Message;
                }

                lock (_lock)
                {
                    _wuUpdates = wuList;
                    _wuStatus = wuStat;
                    if (manageScanningFlag) _scanning = false;
                    _progressPct = 100.0;
                    _statusText = "Scan complete";
                    _lastScanTime = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (manageScanningFlag) _scanning = false;
                    _progressPct = 100.0;
                    _error = ex.Message;
                    _statusText = "Scan failed";
                }
            }
        }

        private static int PriorityRank(string cls)
        {
            if (string.Equals(cls, "FIRMWARE", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(cls, "DISPLAY", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(cls, "NET", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(cls, "BLUETOOTH", StringComparison.OrdinalIgnoreCase)) return 3;
            if (string.Equals(cls, "MEDIA", StringComparison.OrdinalIgnoreCase)) return 4;
            if (string.Equals(cls, "SCSIADAPTER", StringComparison.OrdinalIgnoreCase)) return 5;
            if (string.Equals(cls, "CAMERA", StringComparison.OrdinalIgnoreCase)) return 6;
            return 7;
        }

        private static Dictionary<string, Dictionary<string, object>> LoadPnpEntityPropertiesMap()
        {
            var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            string[] keys = new string[]
            {
                "DEVPKEY_Device_DriverDate",
                "DEVPKEY_Device_DriverVersion",
                "DEVPKEY_Device_DriverInfPath",
                "DEVPKEY_Device_DriverProvider",
                "DEVPKEY_Device_MatchingDeviceId",
                "DEVPKEY_Device_HardwareIds"
            };
            try
            {
                using (var s = new ManagementObjectSearcher(
                    "SELECT DeviceID, PNPClass FROM Win32_PnPEntity WHERE PNPClass='Display' OR PNPClass='Net' OR PNPClass='Bluetooth' OR PNPClass='MEDIA' OR PNPClass='Firmware' OR PNPClass='SCSIAdapter' OR PNPClass='Camera' OR PNPClass='Compute' OR PNPClass='ComputeAccelerator' OR PNPClass='Biometric' OR PNPClass='Monitor' OR PNPClass='System' OR PNPClass='SoftwareComponent' OR PNPClass='AudioProcessingObject'"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            try
                            {
                                string devId = (o["DeviceID"] ?? "").ToString().Trim();
                                if (string.IsNullOrEmpty(devId)) continue;
                                using (ManagementBaseObject inParams = o.GetMethodParameters("GetDeviceProperties"))
                                {
                                    inParams["devicePropertyKeys"] = keys;
                                    using (ManagementBaseObject outParams = o.InvokeMethod("GetDeviceProperties", inParams, null))
                                    {
                                        if (outParams == null) continue;
                                        var props = outParams["deviceProperties"] as ManagementBaseObject[];
                                        if (props == null) continue;

                                        var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                                        foreach (var p in props)
                                        {
                                            if (p == null) continue;
                                            using (p)
                                            {
                                                string kn = (p["KeyName"] ?? "").ToString();
                                                object data = p["Data"];
                                                if (string.IsNullOrEmpty(kn) || data == null) continue;
                                                if (kn == "DEVPKEY_Device_DriverDate")
                                                {
                                                    try
                                                    {
                                                        if (data is DateTime) dict["DriverDate"] = (DateTime)data;
                                                        else dict["DriverDate"] = ManagementDateTimeConverter.ToDateTime(data.ToString());
                                                    }
                                                    catch { }
                                                }
                                                else if (kn == "DEVPKEY_Device_DriverVersion") dict["DriverVersion"] = data.ToString().Trim();
                                                else if (kn == "DEVPKEY_Device_DriverInfPath") dict["DriverInfPath"] = data.ToString().Trim();
                                                else if (kn == "DEVPKEY_Device_DriverProvider") dict["DriverProvider"] = data.ToString().Trim();
                                                else if (kn == "DEVPKEY_Device_MatchingDeviceId") dict["MatchingDeviceId"] = data.ToString().Trim();
                                                else if (kn == "DEVPKEY_Device_HardwareIds")
                                                {
                                                    var arr = data as string[];
                                                    if (arr != null) dict["HardwareIds"] = arr;
                                                }
                                            }
                                        }
                                        if (dict.Count > 0) map[devId] = dict;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            return map;
        }

        private static Dictionary<string, object> QueryLiveDeviceDriverProps(string deviceId)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(deviceId)) return result;
            string[] keys = new string[]
            {
                "DEVPKEY_Device_DriverVersion",
                "DEVPKEY_Device_DriverInfPath",
                "DEVPKEY_Device_DriverDate",
                "DEVPKEY_Device_MatchingDeviceId"
            };
            try
            {
                string escaped = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
                using (var s = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID='" + escaped + "'"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        using (ManagementBaseObject inParams = o.GetMethodParameters("GetDeviceProperties"))
                        {
                            inParams["devicePropertyKeys"] = keys;
                            using (ManagementBaseObject outParams = o.InvokeMethod("GetDeviceProperties", inParams, null))
                            {
                                if (outParams == null) break;
                                var props = outParams["deviceProperties"] as ManagementBaseObject[];
                                if (props == null) break;
                                foreach (var p in props)
                                {
                                    if (p == null) continue;
                                    using (p)
                                    {
                                        string kn = (p["KeyName"] ?? "").ToString();
                                        object data = p["Data"];
                                        if (string.IsNullOrEmpty(kn) || data == null) continue;
                                        if (kn == "DEVPKEY_Device_DriverVersion") result["DriverVersion"] = data.ToString().Trim();
                                        else if (kn == "DEVPKEY_Device_DriverInfPath") result["DriverInfPath"] = data.ToString().Trim();
                                        else if (kn == "DEVPKEY_Device_MatchingDeviceId") result["MatchingDeviceId"] = data.ToString().Trim();
                                        else if (kn == "DEVPKEY_Device_DriverDate")
                                        {
                                            try
                                            {
                                                if (data is DateTime) result["DriverDate"] = (DateTime)data;
                                                else result["DriverDate"] = ManagementDateTimeConverter.ToDateTime(data.ToString());
                                            }
                                            catch { }
                                        }
                                    }
                                }
                            }
                        }
                        break;
                    }
                }
            }
            catch { }
            return result;
        }

        private static string ExtractSubsysQuery(List<string> hwids)
        {
            if (hwids == null) return "";
            foreach (string raw in hwids)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                var m = Regex.Match(raw, @"(VEN_[0-9A-Fa-f]{4}&DEV_[0-9A-Fa-f]{4}&SUBSYS_[0-9A-Fa-f]{8})", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
            }
            return "";
        }

        private static string ExtractCatalogQuery(string hwid)
        {
            if (string.IsNullOrEmpty(hwid)) return "";
            var mUefi = Regex.Match(hwid, @"\{([0-9a-fA-F\-]{36})\}");
            if (mUefi.Success) return mUefi.Groups[1].Value.ToLowerInvariant();
            var mPci = Regex.Match(hwid, @"(VEN_[0-9A-Fa-f]{4}&DEV_[0-9A-Fa-f]{4})");
            if (mPci.Success) return mPci.Groups[1].Value.ToUpperInvariant();
            var mUsb = Regex.Match(hwid, @"(VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4})");
            if (mUsb.Success) return mUsb.Groups[1].Value.ToUpperInvariant();
            var mAcpi = Regex.Match(hwid, @"(VEN_[0-9A-Za-z]+&DEV_[0-9A-Za-z]+)");
            if (mAcpi.Success) return mAcpi.Groups[1].Value.ToUpperInvariant();
            return "";
        }

        private static bool IsExtensionOrComponentTitle(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return Regex.IsMatch(text, @"(?:^|\s|-)Extension(?:\s|-|$)|\bSoftwareComponent\b|\bDriver Extension\b|\bComponent Driver\b", RegexOptions.IgnoreCase);
        }

        private static List<CatalogCandidate> FetchCatalogCandidates(string query, string osArch, bool fromSubsysSearch, string deviceClass)
        {
            var list = new List<CatalogCandidate>();
            if (string.IsNullOrEmpty(query)) return list;

            string url = "https://www.catalog.update.microsoft.com/Search.aspx?q=" + Uri.EscapeDataString(query);
            string html;
            using (var wc = new TimeoutWebClient(12000))
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                html = wc.DownloadString(url);
            }

            int idx = html.IndexOf("ctl00_catalogBody_updateMatches", StringComparison.Ordinal);
            if (idx < 0) return list;

            string sub = html.Substring(idx);
            var rows = Regex.Matches(sub, @"(?s)<tr[^>]*id=""([0-9a-f\-]{36})_R\d+""[^>]*>(.*?)</tr>");
            if (rows.Count == 0) return list;

            bool deviceIsExtension = string.Equals(deviceClass, "EXTENSION", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(deviceClass, "SOFTWARECOMPONENT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(deviceClass, "AUDIOPROCESSINGOBJECT", StringComparison.OrdinalIgnoreCase);

            foreach (Match m in rows)
            {
                string uid = m.Groups[1].Value;
                string rowHtml = m.Groups[2].Value;
                var tds = Regex.Matches(rowHtml, @"(?s)<td[^>]*>(.*?)</td>");
                var cols = new List<string>();
                foreach (Match td in tds)
                {
                    string clean = Regex.Replace(td.Groups[1].Value, "<[^>]+>", " ");
                    clean = WebUtility.HtmlDecode(Regex.Replace(clean, @"\s+", " ")).Trim();
                    if (!string.IsNullOrEmpty(clean) && !string.Equals(clean, "Download", StringComparison.OrdinalIgnoreCase))
                        cols.Add(clean);
                }
                if (cols.Count < 4) continue;

                string title = cols[0];
                string prod = cols.Count > 1 ? cols[1] : "";
                string cat = cols.Count > 2 ? cols[2] : "";
                string dateStr = cols.Count > 3 ? cols[3] : "";
                string verStr = cols.Count > 4 ? cols[4] : "";
                string sizeStr = cols.Count > 5 ? cols[5] : "";

                // Never match Extension or SoftwareComponent packages for base hardware drivers
                if (!deviceIsExtension && IsExtensionOrComponentTitle(title))
                    continue;
                if (DriverResearch.IsBetaOrPreview(title) || DriverResearch.IsBetaOrPreview(prod))
                {
                    lock (_lock)
                    {
                        _safetyFiltered.Add(new Dictionary<string, object>
                        {
                            { "deviceName", query },
                            { "title", title },
                            { "reason", "Beta / Preview / Pre-release driver blocked" }
                        });
                    }
                    continue;
                }
                if (prod.IndexOf("Server", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                int score = fromSubsysSearch ? 220 : 0;
                if (prod.IndexOf("Windows 11", StringComparison.OrdinalIgnoreCase) >= 0) score += 100;
                if (prod.IndexOf("25H2", StringComparison.OrdinalIgnoreCase) >= 0 || prod.IndexOf("24H2", StringComparison.OrdinalIgnoreCase) >= 0) score += 40;

                string combinedMeta = title + " " + prod;
                bool mentionsArm64 = Regex.IsMatch(combinedMeta, @"\b(ARM64|AARCH64|ARM)\b", RegexOptions.IgnoreCase);
                bool mentionsAmd64 = Regex.IsMatch(combinedMeta, @"\b(AMD64|x64|x86_64)\b", RegexOptions.IgnoreCase);
                bool mentionsX86 = Regex.IsMatch(combinedMeta, @"\bx86\b", RegexOptions.IgnoreCase);

                if (string.Equals(osArch, "ARM64", StringComparison.OrdinalIgnoreCase))
                {
                    if (mentionsArm64) score += 160;
                    else if (mentionsAmd64 || mentionsX86) continue;
                }
                else if (string.Equals(osArch, "AMD64", StringComparison.OrdinalIgnoreCase))
                {
                    if (mentionsAmd64) score += 120;
                    else if (mentionsArm64 || mentionsX86) continue;
                }

                DateTime parsedDate;
                bool hasCatDate = DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate);
                if (hasCatDate) score += (parsedDate.Year * 12 + parsedDate.Month) / 10;

                Version vObj = TryExtractVersion(verStr);
                if (vObj == null) vObj = TryExtractVersion(title);
                var sm = Regex.Match(sizeStr, @"([0-9\.]+\s*(?:KB|MB|GB))", RegexOptions.IgnoreCase);
                string cleanSize = sm.Success ? sm.Groups[1].Value : sizeStr;

                list.Add(new CatalogCandidate
                {
                    UpdateId = uid,
                    Title = title,
                    Product = prod,
                    Category = cat,
                    DateStr = hasCatDate ? parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dateStr,
                    Date = hasCatDate ? parsedDate : DateTime.MinValue,
                    HasDate = hasCatDate,
                    VersionStr = vObj != null ? vObj.ToString() : (string.Equals(verStr, "n/a", StringComparison.OrdinalIgnoreCase) ? "" : verStr),
                    VersionObj = vObj,
                    Size = cleanSize,
                    SearchUrl = url,
                    FromSubsysSearch = fromSubsysSearch,
                    Score = score
                });
            }

            return list;
        }

        private static ScopedViewInfo FetchScopedViewInfo(string updateId)
        {
            if (string.IsNullOrEmpty(updateId) || !Regex.IsMatch(updateId, @"^[0-9a-fA-F\-]{36}$"))
                return null;

            string html;
            using (var wc = new TimeoutWebClient(12000))
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                html = wc.DownloadString("https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid=" + updateId);
            }

            string clean = Regex.Replace(html, @"(?is)<script.*?</script>|<style.*?</style>", " ");
            clean = Regex.Replace(clean, @"<[^>]+>", " ");
            clean = WebUtility.HtmlDecode(Regex.Replace(clean, @"\s+", " ")).Trim();

            var info = new ScopedViewInfo();
            info.Architecture = ExtractScopedField(clean, "Architecture:", "Classification:");
            info.Company = ExtractScopedField(clean, "Company:", "Driver Manufacturer:");
            info.DriverManufacturer = ExtractScopedField(clean, "Driver Manufacturer:", "Driver Class:");
            info.DriverClass = ExtractScopedField(clean, "Driver Class:", "Driver Model:");
            info.DriverModel = ExtractScopedField(clean, "Driver Model:", "Driver Provider:");
            info.DriverProvider = ExtractScopedField(clean, "Driver Provider:", "Version:");
            info.VersionStr = ExtractScopedField(clean, "Version:", "Version Date:");
            info.VersionObj = TryExtractVersion(info.VersionStr);
            info.VersionDateStr = ExtractScopedField(clean, "Version Date:", "More information:");

            DateTime dt;
            if (DateTime.TryParse(info.VersionDateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            {
                info.VersionDate = dt;
                info.HasVersionDate = true;
            }

            int hIdx = clean.IndexOf("Supported Hardware IDs", StringComparison.OrdinalIgnoreCase);
            if (hIdx >= 0)
            {
                int start = hIdx + "Supported Hardware IDs".Length;
                int end = clean.IndexOf("Supported Update IDs", start, StringComparison.OrdinalIgnoreCase);
                if (end < 0) end = Math.Min(clean.Length, start + 6000);
                string block = clean.Substring(start, end - start);
                foreach (Match hm in Regex.Matches(block, @"(?i)(?:pci|usb|hdaudio|intelaudio|acpi|uefi|hid|swc|bth|bthle|root|indirectdsp)\\[^\s,;<>]+"))
                {
                    string h = hm.Value.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(h) && !info.SupportedHardwareIds.Contains(h))
                        info.SupportedHardwareIds.Add(h);
                }
            }

            return info;
        }

        private static string ExtractScopedField(string text, string startLabel, string endLabel)
        {
            int s = text.IndexOf(startLabel, StringComparison.OrdinalIgnoreCase);
            if (s < 0) return "";
            s += startLabel.Length;
            int e = text.IndexOf(endLabel, s, StringComparison.OrdinalIgnoreCase);
            if (e < 0) e = Math.Min(text.Length, s + 160);
            return text.Substring(s, e - s).Trim();
        }

        private static bool IsScopedArchCompatible(string pkgArch, string osArch)
        {
            if (string.IsNullOrEmpty(pkgArch)) return true;
            string a = pkgArch.ToUpperInvariant();
            bool hasArm64 = a.Contains("ARM64") || a.Contains("AARCH64");
            bool hasAmd64 = a.Contains("AMD64") || a.Contains("X64");
            bool hasX86 = Regex.IsMatch(a, @"\bX86\b");

            if (string.Equals(osArch, "ARM64", StringComparison.OrdinalIgnoreCase))
                return hasArm64 || (!hasAmd64 && !hasX86);
            if (string.Equals(osArch, "AMD64", StringComparison.OrdinalIgnoreCase))
                return hasAmd64 || (!hasArm64 && !hasX86);
            return true;
        }

        private static string FindBestMatchingHardwareId(List<string> pkgHwids, List<string> devHwids)
        {
            if (pkgHwids == null || pkgHwids.Count == 0 || devHwids == null || devHwids.Count == 0)
                return "";
            var pkgSet = new HashSet<string>(pkgHwids.Select(h => (h ?? "").Trim().ToLowerInvariant()));
            // devHwids are typically ordered most-specific -> least-specific
            foreach (string dh in devHwids)
            {
                string norm = (dh ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(norm)) continue;
                if (norm.IndexOf("&CC_", StringComparison.OrdinalIgnoreCase) >= 0) continue; // skip generic PCI class compatible IDs
                if (pkgSet.Contains(norm)) return norm;
            }
            return "";
        }

        private static bool IsNewerThanInstalled(CatalogCandidate cand, ScopedViewInfo sv, LocalDriver drv)
        {
            DateTime catDate = (sv != null && sv.HasVersionDate) ? sv.VersionDate : cand.Date;
            bool hasCatDate = (sv != null && sv.HasVersionDate) || cand.HasDate;
            Version catVer = (sv != null && sv.VersionObj != null) ? sv.VersionObj : cand.VersionObj;
            Version instVer = TryExtractVersion(drv.DriverVersion);

            // Reject packages with an older release date than the currently installed driver (prevents
            // wrong-branch/extension/wrong-model packages whose version digits happen to be larger).
            if (hasCatDate && drv.HasDate && catDate < drv.DriverDate.AddDays(-3))
                return false;

            if (catVer != null && instVer != null)
            {
                int cmp = catVer.CompareTo(instVer);
                if (cmp > 0) return true;
                if (cmp < 0) return false;
                return false;
            }

            if (hasCatDate && drv.HasDate)
                return catDate > drv.DriverDate.AddDays(3);

            return false;
        }

        private static int CompareCandidateRank(CatalogCandidate a, CatalogCandidate b)
        {
            if (a.FromSubsysSearch != b.FromSubsysSearch) return a.FromSubsysSearch ? -1 : 1;
            if (a.VersionObj != null && b.VersionObj != null)
            {
                int vc = b.VersionObj.CompareTo(a.VersionObj);
                if (vc != 0) return vc;
            }
            if (a.HasDate && b.HasDate)
            {
                int dc = b.Date.CompareTo(a.Date);
                if (dc != 0) return dc;
            }
            return b.Score.CompareTo(a.Score);
        }

        private static Dictionary<string, object> BuildCatalogResult(
            LocalDriver drv,
            CatalogCandidate cand,
            ScopedViewInfo sv,
            string matchedHwid,
            bool isNewer,
            bool oemLocked,
            bool firmwareAdvisory,
            string matchNote)
        {
            string catVer = (sv != null && sv.VersionObj != null) ? sv.VersionObj.ToString() : (string.IsNullOrEmpty(cand.VersionStr) ? "see title" : cand.VersionStr);
            string catDate = (sv != null && sv.HasVersionDate) ? sv.VersionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : cand.DateStr;
            bool isFw = string.Equals(drv.DeviceClass, "FIRMWARE", StringComparison.OrdinalIgnoreCase);
            bool autoInstallSafe = isNewer && !oemLocked && !firmwareAdvisory && !isFw;

            return new Dictionary<string, object>
            {
                { "deviceName", drv.DeviceName },
                { "deviceClass", drv.DeviceClass },
                { "deviceId", drv.DeviceId },
                { "infName", drv.InfName },
                { "query", drv.CatalogQuery },
                { "hardwareIds", drv.AllHardwareIds },
                { "matchingDeviceId", drv.MatchingDeviceId },
                { "matchedHwid", matchedHwid },
                { "company", sv != null ? sv.Company : "" },
                { "pkgArch", sv != null ? sv.Architecture : "" },
                { "pkgClass", sv != null ? sv.DriverClass : "" },
                { "installedVersion", drv.DriverVersion },
                { "installedDate", drv.HasDate ? drv.DriverDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "Unknown" },
                { "updateId", cand.UpdateId },
                { "title", cand.Title },
                { "product", cand.Product },
                { "category", cand.Category },
                { "catalogVersion", catVer },
                { "catalogDate", catDate },
                { "size", cand.Size },
                { "isNewer", isNewer && autoInstallSafe },
                { "autoInstallSafe", autoInstallSafe },
                { "oemLocked", oemLocked },
                { "firmwareAdvisory", firmwareAdvisory },
                { "matchNote", matchNote },
                { "isFirmware", isFw },
                { "detailsUrl", "https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid=" + cand.UpdateId },
                { "searchUrl", cand.SearchUrl }
            };
        }

        private static Dictionary<string, object> QueryCatalogForDriver(LocalDriver drv, string osArch, string sysMfg)
        {
            bool isFw = string.Equals(drv.DeviceClass, "FIRMWARE", StringComparison.OrdinalIgnoreCase);
            bool deviceIsExt = string.Equals(drv.DeviceClass, "EXTENSION", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(drv.DeviceClass, "SOFTWARECOMPONENT", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(drv.DeviceClass, "AUDIOPROCESSINGOBJECT", StringComparison.OrdinalIgnoreCase);
            var allCandidates = new List<CatalogCandidate>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Prefer OEM SUBSYS-specific search first (matches exact laptop hardware instead of generic chip IDs)
            if (!isFw && !string.IsNullOrEmpty(drv.SubsysQuery))
            {
                try
                {
                    foreach (var c in FetchCatalogCandidates(drv.SubsysQuery, osArch, true, drv.DeviceClass))
                    {
                        if (seenIds.Add(c.UpdateId)) allCandidates.Add(c);
                    }
                }
                catch { }
            }

            // 2. Fallback to base chip / UEFI GUID search
            foreach (var c in FetchCatalogCandidates(drv.CatalogQuery, osArch, false, drv.DeviceClass))
            {
                if (seenIds.Add(c.UpdateId)) allCandidates.Add(c);
            }

            if (allCandidates.Count == 0) return null;
            allCandidates.Sort(CompareCandidateRank);

            // Pre-filter plausible newer upgrades before hitting ScopedViewInline.aspx
            var newerCandidates = new List<CatalogCandidate>();
            var seenVerSize = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Version instVer = TryExtractVersion(drv.DriverVersion);
            foreach (var c in allCandidates)
            {
                if (c.HasDate && drv.HasDate && c.Date < drv.DriverDate.AddDays(-3)) continue;
                bool looksNewer = false;
                if (c.VersionObj != null && instVer != null) looksNewer = c.VersionObj.CompareTo(instVer) > 0;
                else if (c.HasDate && drv.HasDate) looksNewer = c.Date > drv.DriverDate.AddDays(3);
                if (!looksNewer) continue;

                string dedupeKey = (c.FromSubsysSearch ? "S|" : "G|") + c.VersionStr + "|" + c.DateStr + "|" + c.Size;
                if (seenVerSize.Add(dedupeKey))
                    newerCandidates.Add(c);
                if (newerCandidates.Count >= 8) break;
            }

            bool installedIsSubsysPinned = !string.IsNullOrEmpty(drv.MatchingDeviceId) &&
                drv.MatchingDeviceId.IndexOf("SUBSYS_", StringComparison.OrdinalIgnoreCase) >= 0;
            bool installedIsRevPinned = !string.IsNullOrEmpty(drv.MatchingDeviceId) &&
                drv.MatchingDeviceId.IndexOf("&REV_", StringComparison.OrdinalIgnoreCase) >= 0;

            CatalogCandidate oemLockedCand = null;
            ScopedViewInfo oemLockedSv = null;
            string oemLockedHwid = "";

            foreach (var c in newerCandidates)
            {
                ScopedViewInfo sv = null;
                try { sv = FetchScopedViewInfo(c.UpdateId); } catch { continue; }
                if (sv == null) continue;

                // Strictly verify architecture from ScopedViewInline (catches ARM64 packages with generic titles)
                if (!IsScopedArchCompatible(sv.Architecture, osArch))
                    continue;

                // Reject Extension / Component INF packages disguised under generic hardware ID searches
                if (!deviceIsExt && (IsExtensionOrComponentTitle(sv.DriverClass) || IsExtensionOrComponentTitle(sv.DriverModel)))
                    continue;

                // Reject Beta / Preview / Engineering releases
                if (DriverResearch.IsBetaOrPreview(c.Title) || DriverResearch.IsBetaOrPreview(sv.DriverModel))
                {
                    lock (_lock)
                    {
                        _safetyFiltered.Add(new Dictionary<string, object>
                        {
                            { "deviceName", drv.DeviceName },
                            { "title", c.Title },
                            { "reason", "Beta / Preview / Engineering release blocked" }
                        });
                    }
                    continue;
                }

                // Reject Cross-OEM conflicting packages (e.g., Xiaomi monitor driver on an Honor laptop)
                string oemBlockReason;
                if (DriverResearch.IsCrossOemConflict(sysMfg, drv.DeviceClass, sv.Company, sv.DriverProvider, out oemBlockReason))
                {
                    lock (_lock)
                    {
                        _safetyFiltered.Add(new Dictionary<string, object>
                        {
                            { "deviceName", drv.DeviceName },
                            { "title", c.Title },
                            { "reason", oemBlockReason }
                        });
                    }
                    continue;
                }

                // Re-check true date & version from ScopedView metadata
                if (!IsNewerThanInstalled(c, sv, drv))
                    continue;

                // Require an actual Hardware ID match (blocks wrong-OEM SUBSYS or wrong-REV packages)
                string matchedHwid = FindBestMatchingHardwareId(sv.SupportedHardwareIds, drv.AllHardwareIds);
                if (sv.SupportedHardwareIds.Count > 0 && string.IsNullOrEmpty(matchedHwid))
                    continue;

                // BIOS/UEFI firmware from Catalog GUID search is NEVER safe to auto-flash blindly because
                // OEMs sometimes share the same ESRT GUID across multiple laptop platforms (e.g. MTL vs ARL).
                if (isFw)
                {
                    return BuildCatalogResult(drv, c, sv, matchedHwid, false, false, true,
                        "Catalog GUID match is advisory only (verify exact laptop model via Windows Update or OEM app before flashing BIOS).");
                }

                bool pkgMatchesSubsys = matchedHwid.IndexOf("subsys_", StringComparison.OrdinalIgnoreCase) >= 0;
                bool pkgMatchesRev = matchedHwid.IndexOf("&rev_", StringComparison.OrdinalIgnoreCase) >= 0;
                if ((installedIsSubsysPinned && !pkgMatchesSubsys) || (installedIsRevPinned && !pkgMatchesRev && !pkgMatchesSubsys))
                {
                    if (oemLockedCand == null)
                    {
                        oemLockedCand = c;
                        oemLockedSv = sv;
                        oemLockedHwid = matchedHwid;
                    }
                    continue;
                }

                return BuildCatalogResult(drv, c, sv, matchedHwid, true, false, false,
                    "Verified exact HWID & " + osArch + " match.");
            }

            if (oemLockedCand != null)
            {
                string comp = (oemLockedSv != null && !string.IsNullOrEmpty(oemLockedSv.Company)) ? (" (" + oemLockedSv.Company + ")") : "";
                string note = installedIsSubsysPinned
                    ? "Installed OEM driver is SUBSYS-pinned; Windows keeps it over this generic Catalog package" + comp + ". Update via vendor tool/OEM app."
                    : "Installed driver is REV-specific; Windows keeps it over this generic Catalog package" + comp + ".";
                return BuildCatalogResult(drv, oemLockedCand, oemLockedSv, oemLockedHwid, false, true, false, note);
            }

            // No newer verified package found — prefer an exact/current/older reference row (never display
            // a rejected newer-version mismatch such as wrong-model BIOS or ARM64 next to a CURRENT badge).
            CatalogCandidate fallback = allCandidates.FirstOrDefault(x =>
                x.FromSubsysSearch && (x.VersionObj == null || instVer == null || x.VersionObj.CompareTo(instVer) <= 0));
            if (fallback == null)
            {
                fallback = allCandidates
                    .Where(x => x.VersionObj != null && instVer != null && x.VersionObj.CompareTo(instVer) <= 0 &&
                                (!x.HasDate || !drv.HasDate || x.Date >= drv.DriverDate.AddDays(-365)))
                    .OrderByDescending(x => x.VersionObj)
                    .ThenByDescending(x => x.Date)
                    .FirstOrDefault();
            }
            if (fallback != null)
                return BuildCatalogResult(drv, fallback, null, "", false, false, false, "No newer compatible Catalog package found.");

            return new Dictionary<string, object>
            {
                { "deviceName", drv.DeviceName },
                { "deviceClass", drv.DeviceClass },
                { "deviceId", drv.DeviceId },
                { "infName", drv.InfName },
                { "query", drv.CatalogQuery },
                { "hardwareIds", drv.AllHardwareIds },
                { "matchingDeviceId", drv.MatchingDeviceId },
                { "matchedHwid", "" },
                { "company", "" },
                { "pkgArch", osArch },
                { "pkgClass", "" },
                { "installedVersion", drv.DriverVersion },
                { "installedDate", drv.HasDate ? drv.DriverDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "Unknown" },
                { "updateId", "" },
                { "title", "No newer verified match for this exact HWID & " + osArch },
                { "product", "" },
                { "category", "" },
                { "catalogVersion", "Up to date" },
                { "catalogDate", "" },
                { "size", "" },
                { "isNewer", false },
                { "autoInstallSafe", false },
                { "oemLocked", false },
                { "firmwareAdvisory", false },
                { "matchNote", "No newer compatible Catalog package found." },
                { "isFirmware", isFw },
                { "detailsUrl", allCandidates[0].SearchUrl },
                { "searchUrl", allCandidates[0].SearchUrl }
            };
        }

        private static Version TryExtractVersion(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = Regex.Match(text, @"\b(\d+\.\d+\.\d+(?:\.\d+)?)\b");
            if (!m.Success) return null;
            try { return new Version(m.Groups[1].Value); }
            catch { return null; }
        }

        private static bool IsTrustedMicrosoftDownloadUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return false;

            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "microsoft.com" || host.EndsWith(".microsoft.com") ||
                   host == "windowsupdate.com" || host.EndsWith(".windowsupdate.com") ||
                   host == "msecnd.net" || host.EndsWith(".msecnd.net");
        }

        private static List<string> ResolveCatalogDownloadUrls(string updateId, out string errorMsg)
        {
            errorMsg = "";
            var urls = new List<string>();
            if (string.IsNullOrEmpty(updateId) || !Regex.IsMatch(updateId, @"^[0-9a-fA-F\-]{36}$"))
            {
                errorMsg = "Invalid Catalog Update ID.";
                return urls;
            }

            try
            {
                ConfigureTls();
                using (var wc = new TimeoutWebClient(12000))
                {
                    wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    wc.Headers.Add("Content-Type", "application/x-www-form-urlencoded");
                    string jsonArr = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
                    string body = "updateIDs=" + Uri.EscapeDataString(jsonArr);
                    string dlg = wc.UploadString("https://www.catalog.update.microsoft.com/DownloadDialog.aspx", "POST", body);

                    foreach (Match m in Regex.Matches(dlg, @"https?://[^'""\s<>]+\.(?:cab|msu|exe)", RegexOptions.IgnoreCase))
                    {
                        string u = m.Value;
                        if (IsTrustedMicrosoftDownloadUrl(u) && !urls.Contains(u))
                            urls.Add(u);
                    }
                }
                if (urls.Count == 0)
                    errorMsg = "No direct Microsoft download link found. Open the Details link instead.";
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
            }
            return urls;
        }

        public static Dictionary<string, object> ResolveCatalogDownload(string updateId)
        {
            string err;
            var urls = ResolveCatalogDownloadUrls(updateId, out err);
            if (urls.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "message", err } };
            return new Dictionary<string, object> { { "ok", true }, { "urls", urls } };
        }

        public static Dictionary<string, object> StartAutoUpdate(bool includeFirmware, bool includeCatalog, bool includeWu)
        {
            if (!Controls.IsElevated())
                return new Dictionary<string, object> { { "ok", false }, { "needsAdmin", true }, { "message", "Automatic driver & BIOS updates require Administrator privileges. Restart SysDeck as Administrator." } };

            lock (_lock)
            {
                if (_updating)
                    return new Dictionary<string, object> { { "ok", true }, { "alreadyUpdating", true }, { "message", "An update is already in progress." } };
                _updating = true;
                _updateLog.Clear();
                _lastUpdateSummary = new Dictionary<string, object>();
                _updateStatusText = "Preparing automatic driver & BIOS update...";
                _updateProgressPct = 2.0;
            }

            AppendLog("info", "Starting automatic update (WU=" + includeWu + ", Catalog=" + includeCatalog + ", BIOS/Firmware=" + includeFirmware + ")...");

            var t = new Thread(delegate () { RunAutoUpdateWorker(includeFirmware, includeCatalog, includeWu); });
            t.IsBackground = true;
            t.Name = "PulseDriverHubAutoUpdate";
            t.Start();

            return new Dictionary<string, object> { { "ok", true }, { "started", true } };
        }

        public static Dictionary<string, object> StartCatalogInstall(string updateId)
        {
            if (string.IsNullOrEmpty(updateId) || !Regex.IsMatch(updateId, @"^[0-9a-fA-F\-]{36}$"))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid Catalog Update ID." } };
            if (!Controls.IsElevated())
                return new Dictionary<string, object> { { "ok", false }, { "needsAdmin", true }, { "message", "Installing drivers/firmware requires Administrator privileges." } };

            Dictionary<string, object> entry = null;
            lock (_lock)
            {
                if (_updating)
                    return new Dictionary<string, object> { { "ok", false }, { "busy", true }, { "message", "Another driver update is already running." } };
                entry = _catalogUpdates.FirstOrDefault(x => string.Equals(Convert.ToString(x["updateId"]), updateId, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Catalog entry not found in last scan. Click Scan Drivers & BIOS first." } };

                _updating = true;
                _updateLog.Clear();
                _lastUpdateSummary = new Dictionary<string, object>();
                _updateStatusText = "Installing " + Convert.ToString(entry["deviceName"]) + "...";
                _updateProgressPct = 5.0;
            }

            var t = new Thread(delegate () { RunSingleCatalogInstallWorker(entry); });
            t.IsBackground = true;
            t.Name = "PulseDriverHubCatalogInstall";
            t.Start();

            return new Dictionary<string, object> { { "ok", true }, { "started", true } };
        }

        public static Dictionary<string, object> InstallWuUpdate(string updateId)
        {
            if (string.IsNullOrEmpty(updateId))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Missing update ID." } };
            if (!Controls.IsElevated())
                return new Dictionary<string, object> { { "ok", false }, { "needsAdmin", true }, { "message", "Installing drivers/firmware requires Administrator privileges." } };

            lock (_lock)
            {
                if (_updating)
                    return new Dictionary<string, object> { { "ok", false }, { "busy", true }, { "message", "Another driver update is already running." } };
                _updating = true;
                _updateLog.Clear();
                _lastUpdateSummary = new Dictionary<string, object>();
                _updateStatusText = "Preparing Windows Update installation...";
                _updateProgressPct = 5.0;
            }

            var t = new Thread(delegate () { RunSingleWuInstallWorker(updateId); });
            t.IsBackground = true;
            t.Name = "PulseDriverHubWuInstall";
            t.Start();

            return new Dictionary<string, object> { { "ok", true }, { "started", true }, { "message", "Started installing update in background." } };
        }

        private static void RunSingleWuInstallWorker(string updateId)
        {
            int installed = 0, skipped = 0, failed = 0;
            bool reboot = false;
            try
            {
                ConfigureTls();
                SetUpdateProgress("Searching Windows Update queue...", 15);
                string outcome, msg;
                bool reqReboot;
                InstallSingleWuUpdateCore(updateId, true, out outcome, out msg, out reqReboot);
                if (reqReboot) reboot = true;
                if (outcome == "installed") { installed = 1; AppendLog("ok", msg); }
                else if (outcome == "skipped") { skipped = 1; AppendLog("warn", msg); }
                else { failed = 1; AppendLog("err", msg); }

                if (installed > 0)
                {
                    SetUpdateProgress("Refreshing driver inventory...", 90);
                    RunScanCore(false);
                }
            }
            catch (Exception ex)
            {
                failed = 1;
                AppendLog("err", "WU install failed: " + ex.Message);
            }
            finally
            {
                FinishUpdateJob(installed, skipped, failed, reboot);
            }
        }

        private static void RunSingleCatalogInstallWorker(Dictionary<string, object> entry)
        {
            int installed = 0, skipped = 0, failed = 0;
            bool reboot = false;
            try
            {
                ConfigureTls();
                string outcome, msg;
                bool reqReboot;
                InstallCatalogEntryCore(entry, 10, 82, true, out outcome, out msg, out reqReboot);
                if (reqReboot) reboot = true;
                if (outcome == "installed") { installed = 1; AppendLog("ok", msg); }
                else if (outcome == "skipped") { skipped = 1; AppendLog("warn", msg); }
                else { failed = 1; AppendLog("err", msg); }

                if (installed > 0)
                {
                    SetUpdateProgress("Refreshing driver inventory...", 92);
                    RunScanCore(false);
                }
            }
            catch (Exception ex)
            {
                failed = 1;
                AppendLog("err", "Catalog install failed: " + ex.Message);
            }
            finally
            {
                FinishUpdateJob(installed, skipped, failed, reboot);
            }
        }

        private static void RunAutoUpdateWorker(bool includeFirmware, bool includeCatalog, bool includeWu)
        {
            int installed = 0;
            int skipped = 0;
            int failed = 0;
            bool anyReboot = false;

            try
            {
                ConfigureTls();

                // Wait briefly if a manual scan is already mid-flight
                int waitLoops = 0;
                while (waitLoops < 90)
                {
                    bool isScanningNow;
                    lock (_lock) { isScanningNow = _scanning; }
                    if (!isScanningNow) break;
                    SetUpdateProgress("Waiting for current scan to complete...", 5);
                    Thread.Sleep(500);
                    waitLoops++;
                }

                // Always refresh scan when starting Auto-Update if no prior scan exists
                bool needScan;
                lock (_lock) { needScan = string.IsNullOrEmpty(_lastScanTime); }
                if (needScan)
                {
                    SetUpdateProgress("Scanning BIOS, Windows Update & Microsoft Catalog...", 8);
                    AppendLog("info", "No recent scan found — scanning hardware, BIOS, WU & Catalog first...");
                    lock (_lock) { _scanning = true; }
                    RunScanCore(false);
                    lock (_lock) { _scanning = false; }
                }

                List<Dictionary<string, object>> wuSnapshot;
                List<Dictionary<string, object>> catSnapshot;
                List<Dictionary<string, object>> oemLockedSnapshot;
                List<Dictionary<string, object>> fwAdvisorySnapshot;
                lock (_lock)
                {
                    wuSnapshot = new List<Dictionary<string, object>>(_wuUpdates);
                    catSnapshot = _catalogUpdates
                        .Where(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]) &&
                                    (!x.ContainsKey("autoInstallSafe") || Convert.ToBoolean(x["autoInstallSafe"])))
                        .ToList();
                    oemLockedSnapshot = _catalogUpdates
                        .Where(x => x.ContainsKey("oemLocked") && Convert.ToBoolean(x["oemLocked"]))
                        .ToList();
                    fwAdvisorySnapshot = _catalogUpdates
                        .Where(x => x.ContainsKey("firmwareAdvisory") && Convert.ToBoolean(x["firmwareAdvisory"]))
                        .ToList();
                }

                foreach (var o in oemLockedSnapshot)
                {
                    string note = o.ContainsKey("matchNote") ? Convert.ToString(o["matchNote"]) : "OEM SUBSYS-pinned";
                    AppendLog("warn", Convert.ToString(o["deviceName"]) + ": " + note);
                }
                foreach (var f in fwAdvisorySnapshot)
                {
                    string note = f.ContainsKey("matchNote") ? Convert.ToString(f["matchNote"]) : "Verify BIOS/UEFI model via Windows Update or OEM app.";
                    AppendLog("warn", Convert.ToString(f["deviceName"]) + ": " + note);
                }

                int totalSteps = (includeWu ? wuSnapshot.Count : 0) + (includeCatalog ? catSnapshot.Count : 0);
                if (totalSteps == 0)
                {
                    if (oemLockedSnapshot.Count > 0 || fwAdvisorySnapshot.Count > 0)
                    {
                        AppendLog("ok", "No auto-installable updates queued (" + oemLockedSnapshot.Count + " OEM-pinned, " + fwAdvisorySnapshot.Count + " BIOS advisory — see notes above).");
                        SetUpdateProgress("No safe auto-installs queued (see OEM/BIOS notes).", 100);
                    }
                    else
                    {
                        AppendLog("ok", "No newer verified drivers or BIOS/firmware updates were found in Windows Update or Microsoft Update Catalog.");
                        SetUpdateProgress("Everything scanned is already up to date.", 100);
                    }
                    return;
                }

                AppendLog("info", "Found " + wuSnapshot.Count + " Windows Update item(s) and " + catSnapshot.Count + " newer Microsoft Catalog package(s).");

                int doneSteps = 0;
                var updatedDeviceHints = new List<string>();

                // Phase 1: Windows Update Agent queue (includes official OEM UEFI/BIOS firmware capsules)
                if (includeWu && wuSnapshot.Count > 0)
                {
                    foreach (var wuItem in wuSnapshot)
                    {
                        string uid = Convert.ToString(wuItem["updateId"]);
                        string title = Convert.ToString(wuItem["title"]);
                        bool isFw = wuItem.ContainsKey("isFirmware") && Convert.ToBoolean(wuItem["isFirmware"]);

                        double pctStart = 12.0 + (doneSteps / (double)Math.Max(1, totalSteps)) * 70.0;
                        doneSteps++;

                        if (isFw && !includeFirmware)
                        {
                            skipped++;
                            AppendLog("warn", "Skipped firmware (disabled): " + title);
                            continue;
                        }

                        SetUpdateProgress("Windows Update (" + doneSteps + "/" + totalSteps + "): " + title, pctStart);
                        AppendLog("info", "Installing from Windows Update: " + title + (isFw ? " [BIOS/FW]" : ""));

                        string outcome, msg;
                        bool reqReboot;
                        InstallSingleWuUpdateCore(uid, includeFirmware, out outcome, out msg, out reqReboot);
                        if (reqReboot) anyReboot = true;

                        if (outcome == "installed")
                        {
                            installed++;
                            AppendLog("ok", msg);
                            if (wuItem.ContainsKey("model"))
                            {
                                string mdl = Convert.ToString(wuItem["model"]);
                                if (!string.IsNullOrEmpty(mdl)) updatedDeviceHints.Add(mdl);
                            }
                            updatedDeviceHints.Add(title);
                        }
                        else if (outcome == "skipped")
                        {
                            skipped++;
                            AppendLog("warn", msg);
                        }
                        else
                        {
                            failed++;
                            AppendLog("err", msg);
                        }
                    }
                }

                // Phase 2: Newer Microsoft Update Catalog packages (direct .cab / .msu download + INF verification + pnputil)
                if (includeCatalog && catSnapshot.Count > 0)
                {
                    foreach (var catItem in catSnapshot)
                    {
                        string devName = Convert.ToString(catItem["deviceName"]);
                        bool isFw = catItem.ContainsKey("isFirmware") && Convert.ToBoolean(catItem["isFirmware"]);

                        double pctStart = 12.0 + (doneSteps / (double)Math.Max(1, totalSteps)) * 70.0;
                        double pctEnd = 12.0 + ((doneSteps + 1) / (double)Math.Max(1, totalSteps)) * 70.0;
                        doneSteps++;

                        // Avoid double-installing a device already updated via Windows Update in Phase 1
                        bool alreadyHandledByWu = updatedDeviceHints.Any(h =>
                            !string.IsNullOrEmpty(h) &&
                            (h.IndexOf(devName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                             devName.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0));
                        if (alreadyHandledByWu)
                        {
                            skipped++;
                            AppendLog("info", "Skipped Catalog package for " + devName + " (already updated via Windows Update).");
                            continue;
                        }

                        if (isFw && !includeFirmware)
                        {
                            skipped++;
                            AppendLog("warn", "Skipped firmware (disabled): " + devName);
                            continue;
                        }

                        string outcome, msg;
                        bool reqReboot;
                        InstallCatalogEntryCore(catItem, pctStart, pctEnd, includeFirmware, out outcome, out msg, out reqReboot);
                        if (reqReboot) anyReboot = true;

                        if (outcome == "installed") { installed++; AppendLog("ok", msg); }
                        else if (outcome == "skipped") { skipped++; AppendLog("warn", msg); }
                        else { failed++; AppendLog("err", msg); }
                    }
                }

                // Phase 3: Refresh scan after installations so versions reflect reality
                if (installed > 0)
                {
                    SetUpdateProgress("Refreshing BIOS & driver scan to verify updates...", 88);
                    AppendLog("info", "Re-scanning drivers & BIOS to verify updated versions...");
                    lock (_lock) { _scanning = true; }
                    RunScanCore(false);
                    lock (_lock) { _scanning = false; }
                }
            }
            catch (Exception ex)
            {
                failed++;
                AppendLog("err", "Auto-update encountered an error: " + ex.Message);
            }
            finally
            {
                lock (_lock) { _scanning = false; }
                FinishUpdateJob(installed, skipped, failed, anyReboot);
            }
        }

        private static void FinishUpdateJob(int installed, int skipped, int failed, bool rebootRequired)
        {
            string summaryText = "Done: " + installed + " installed · " + skipped + " skipped · " + failed + " failed" +
                (rebootRequired ? " · Restart required" : "");

            lock (_lock)
            {
                _updating = false;
                _updateProgressPct = 100.0;
                _updateStatusText = summaryText;
                if (rebootRequired) _rebootRequired = true;
                _lastUpdateSummary = new Dictionary<string, object>
                {
                    { "installed", installed },
                    { "skipped", skipped },
                    { "failed", failed },
                    { "rebootRequired", _rebootRequired },
                    { "completedAt", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) }
                };
            }
            AppendLog(failed > 0 && installed == 0 ? "err" : "ok", summaryText);
        }

        private static void InstallSingleWuUpdateCore(string updateId, bool allowFirmware, out string outcome, out string message, out bool rebootRequired)
        {
            outcome = "failed";
            message = "";
            rebootRequired = false;

            try
            {
                Type tSess = Type.GetTypeFromProgID("Microsoft.Update.Session");
                if (tSess == null)
                {
                    message = "Windows Update COM service unavailable.";
                    return;
                }

                dynamic sess = Activator.CreateInstance(tSess);
                dynamic searcher = sess.CreateUpdateSearcher();
                searcher.Online = true;
                dynamic res = searcher.Search("IsInstalled=0 and Type='Driver'");

                dynamic target = null;
                for (int i = 0; i < (int)res.Updates.Count; i++)
                {
                    dynamic u = res.Updates.Item(i);
                    if (string.Equals(Convert.ToString(u.Identity.UpdateID), updateId, StringComparison.OrdinalIgnoreCase))
                    {
                        target = u;
                        break;
                    }
                }
                if (target == null)
                {
                    outcome = "skipped";
                    message = "Update no longer in Windows Update queue (may already be installed).";
                    return;
                }

                string title = Convert.ToString(target.Title);
                string drvClass = "";
                try { drvClass = Convert.ToString(target.DriverClass); } catch { }
                bool isFw = (drvClass.IndexOf("Firmware", StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (title.IndexOf("Firmware", StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (title.IndexOf("BIOS", StringComparison.OrdinalIgnoreCase) >= 0);

                if (isFw)
                {
                    if (!allowFirmware)
                    {
                        outcome = "skipped";
                        message = "Skipped firmware update: " + title;
                        return;
                    }
                    string gateErr;
                    if (!CheckFirmwarePowerGate(out gateErr))
                    {
                        outcome = "skipped";
                        message = gateErr + " (" + title + ")";
                        return;
                    }
                }

                try
                {
                    if (!Convert.ToBoolean(target.EulaAccepted))
                        target.AcceptEula();
                }
                catch { }

                dynamic coll = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl"));
                coll.Add(target);

                dynamic downloader = sess.CreateUpdateDownloader();
                downloader.Updates = coll;
                dynamic dlRes = downloader.Download();
                int dlCode = (int)dlRes.ResultCode;
                if (dlCode != 2 && dlCode != 3)
                {
                    message = "Download failed for '" + title + "' (code " + dlCode + ").";
                    return;
                }

                dynamic installer = sess.CreateUpdateInstaller();
                installer.Updates = coll;
                dynamic instRes = installer.Install();
                int instCode = (int)instRes.ResultCode;
                rebootRequired = Convert.ToBoolean(instRes.RebootRequired);

                if (instCode == 2 || instCode == 3)
                {
                    outcome = "installed";
                    message = "Installed '" + title + "'" + (rebootRequired ? " (restart required)." : ".");
                }
                else
                {
                    message = "Install failed for '" + title + "' (code " + instCode + ").";
                }
            }
            catch (Exception ex)
            {
                message = "WU install error: " + ex.Message;
            }
        }

        private static void InstallCatalogEntryCore(
            Dictionary<string, object> entry,
            double pctStart,
            double pctEnd,
            bool allowFirmware,
            out string outcome,
            out string message,
            out bool rebootRequired)
        {
            outcome = "failed";
            message = "";
            rebootRequired = false;

            string updateId = Convert.ToString(entry["updateId"]);
            string devName = Convert.ToString(entry["deviceName"]);
            string devId = entry.ContainsKey("deviceId") ? Convert.ToString(entry["deviceId"]) : "";
            string devClass = entry.ContainsKey("deviceClass") ? Convert.ToString(entry["deviceClass"]) : "";
            string query = entry.ContainsKey("query") ? Convert.ToString(entry["query"]) : "";
            string installedDateStr = entry.ContainsKey("installedDate") ? Convert.ToString(entry["installedDate"]) : "";
            string targetVer = entry.ContainsKey("catalogVersion") ? Convert.ToString(entry["catalogVersion"]) : "";
            bool isFw = entry.ContainsKey("isFirmware") && Convert.ToBoolean(entry["isFirmware"]);
            bool autoInstallSafe = !entry.ContainsKey("autoInstallSafe") || Convert.ToBoolean(entry["autoInstallSafe"]);
            bool isFwAdvisory = entry.ContainsKey("firmwareAdvisory") && Convert.ToBoolean(entry["firmwareAdvisory"]);
            bool isOemLocked = entry.ContainsKey("oemLocked") && Convert.ToBoolean(entry["oemLocked"]);

            var devHwids = new List<string>();
            if (entry.ContainsKey("hardwareIds") && entry["hardwareIds"] is List<string>)
            {
                devHwids = new List<string>((List<string>)entry["hardwareIds"]);
            }
            else if (entry.ContainsKey("hardwareIds") && entry["hardwareIds"] is string[])
            {
                devHwids.AddRange((string[])entry["hardwareIds"]);
            }

            DateTime instDate = DateTime.MinValue;
            bool hasInstDate = DateTime.TryParse(installedDateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out instDate);

            if (isFw && (isFwAdvisory || !autoInstallSafe))
            {
                outcome = "skipped";
                message = devName + ": Blocked automatic BIOS/firmware install from Catalog GUID match. Use Windows Update or your OEM app (e.g., HONOR PC Manager) to verify your exact laptop model.";
                return;
            }
            if (isOemLocked)
            {
                outcome = "skipped";
                message = devName + ": " + (entry.ContainsKey("matchNote") ? Convert.ToString(entry["matchNote"]) : "Installed OEM driver outranks generic Catalog package.");
                return;
            }

            if (isFw)
            {
                if (!allowFirmware)
                {
                    outcome = "skipped";
                    message = "Skipped firmware package: " + devName;
                    return;
                }
                string gateErr;
                if (!CheckFirmwarePowerGate(out gateErr))
                {
                    outcome = "skipped";
                    message = gateErr + " (" + devName + ")";
                    return;
                }
            }

            SetUpdateProgress("Resolving Microsoft package for " + devName + "...", pctStart);
            string resolveErr;
            var urls = ResolveCatalogDownloadUrls(updateId, out resolveErr);
            if (urls.Count == 0)
            {
                outcome = "skipped";
                message = devName + ": " + resolveErr;
                return;
            }

            // Prefer .cab, then .msu, then .exe
            string chosenUrl = urls.FirstOrDefault(u => u.EndsWith(".cab", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(chosenUrl))
                chosenUrl = urls.FirstOrDefault(u => u.EndsWith(".msu", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(chosenUrl))
                chosenUrl = urls[0];

            string ext = Path.GetExtension(new Uri(chosenUrl).AbsolutePath).ToLowerInvariant();
            if (ext == ".exe")
            {
                // Avoid running unknown silent flags for arbitrary vendor EXE packages in headless mode
                outcome = "skipped";
                message = devName + ": Package is an .exe installer (cannot silently auto-verify INF). Use Details/.CAB button to run interactively.";
                return;
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "PulseDriverHub", Guid.NewGuid().ToString("N"));
            string downloadPath = Path.Combine(tempRoot, "package" + ext);
            string extractDir = Path.Combine(tempRoot, "extracted");

            try
            {
                Directory.CreateDirectory(tempRoot);
                AppendLog("info", "Downloading " + devName + (string.IsNullOrEmpty(targetVer) ? "" : " (" + targetVer + ")") + "...");

                string dlErr;
                bool dlOk = DownloadFileWithFallback(chosenUrl, downloadPath, devName, pctStart, pctStart + (pctEnd - pctStart) * 0.65, out dlErr);
                if (!dlOk)
                {
                    message = devName + ": Download failed — " + dlErr;
                    return;
                }

                if (ext == ".msu")
                {
                    SetUpdateProgress("Installing MSU update for " + devName + "...", pctStart + (pctEnd - pctStart) * 0.75);
                    string wusa = GetSystemToolPath("wusa.exe");
                    string stdout, stderr;
                    int code = RunHiddenTool(wusa, "\"" + downloadPath + "\" /quiet /norestart", 300000, out stdout, out stderr);
                    if (code == 0)
                    {
                        outcome = "installed";
                        message = "Installed MSU package for " + devName + ".";
                    }
                    else if (code == 3010)
                    {
                        outcome = "installed";
                        rebootRequired = true;
                        message = "Installed MSU package for " + devName + " (restart required).";
                    }
                    else if (code == 2359302) // WU_S_ALREADY_INSTALLED
                    {
                        outcome = "skipped";
                        message = devName + ": MSU update already installed.";
                    }
                    else
                    {
                        message = devName + ": wusa.exe exited with code " + code + ".";
                    }
                    return;
                }

                // Extract .cab using expand.exe
                Directory.CreateDirectory(extractDir);
                SetUpdateProgress("Extracting driver package for " + devName + "...", pctStart + (pctEnd - pctStart) * 0.70);
                string expandExe = GetSystemToolPath("expand.exe");
                string expOut, expErr;
                int expCode = RunHiddenTool(expandExe, "-F:* \"" + downloadPath + "\" \"" + extractDir + "\"", 180000, out expOut, out expErr);
                if (expCode != 0)
                {
                    message = devName + ": Failed to extract .cab (expand.exe exit " + expCode + ").";
                    return;
                }

                var allInfs = Directory.GetFiles(extractDir, "*.inf", SearchOption.AllDirectories);
                if (allInfs.Length == 0)
                {
                    outcome = "skipped";
                    message = devName + ": .cab package contains no .inf driver files.";
                    return;
                }

                string osArch = DetectSystemArch();
                bool devIsExtension = string.Equals(devClass, "EXTENSION", StringComparison.OrdinalIgnoreCase);
                var matchingInfs = new List<string>();
                bool detectedFirmwareInInf = isFw;
                int archRejected = 0;
                int extRejected = 0;
                int olderRejected = 0;

                foreach (string inf in allInfs)
                {
                    string infText = ReadInfText(inf);
                    if (string.IsNullOrEmpty(infText)) continue;

                    // Reject Extension INFs unless explicitly updating an Extension device
                    bool infIsExt = Regex.IsMatch(infText, @"(?im)^\s*Class\s*=\s*Extension\b") ||
                                    infText.IndexOf("e2f84ce7-8efa-411c-aa69-97454ca4cb57", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!devIsExtension && infIsExt)
                    {
                        extRejected++;
                        continue;
                    }

                    // Check exact hardware ID match against the device's full HardwareIDs list (prevents wrong-OEM SUBSYS matches)
                    if (devHwids.Count > 0)
                    {
                        bool exactMatch = false;
                        foreach (string hwid in devHwids)
                        {
                            if (string.IsNullOrEmpty(hwid)) continue;
                            if (hwid.IndexOf("&CC_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            if (infText.IndexOf(hwid, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                exactMatch = true;
                                break;
                            }
                        }
                        if (!exactMatch) continue;
                    }
                    else if (!string.IsNullOrEmpty(query) && infText.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    // Verify architecture compatibility
                    if (!IsInfArchCompatible(infText, osArch))
                    {
                        archRejected++;
                        continue;
                    }

                    // Verify INF DriverVer date is not older than the currently installed driver
                    DateTime infDate;
                    if (hasInstDate && TryExtractInfDriverDate(infText, out infDate) && infDate < instDate.AddDays(-3))
                    {
                        olderRejected++;
                        continue;
                    }

                    if (Regex.IsMatch(infText, @"(?im)^\s*Class\s*=\s*Firmware\b") ||
                        infText.IndexOf("f2e7dd72-6468-4e36-b6f1-6488f42c1b52", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        detectedFirmwareInInf = true;
                    }

                    matchingInfs.Add(inf);
                }

                if (matchingInfs.Count == 0)
                {
                    outcome = "skipped";
                    if (archRejected > 0)
                        message = devName + ": Skipped due to CPU architecture mismatch (system is " + osArch + ").";
                    else if (extRejected > 0)
                        message = devName + ": Skipped — package is an Extension INF, not a base driver.";
                    else if (olderRejected > 0)
                        message = devName + ": Skipped — INF DriverVer date is older than installed driver (" + installedDateStr + ").";
                    else
                        message = devName + ": Skipped — no .inf inside package matched this device's exact hardware ID.";
                    return;
                }

                // Refuse flashing BIOS/firmware INF discovered inside a generic Catalog package
                if (detectedFirmwareInInf)
                {
                    outcome = "skipped";
                    message = devName + ": Blocked flashing Firmware INF from Catalog package. Use Windows Update or your OEM app instead.";
                    return;
                }

                // Snapshot device driver state before pnputil so we can verify an actual update happened
                var beforeProps = QueryLiveDeviceDriverProps(devId);
                string beforeVer = beforeProps.ContainsKey("DriverVersion") ? Convert.ToString(beforeProps["DriverVersion"]) : "";
                string beforeInf = beforeProps.ContainsKey("DriverInfPath") ? Convert.ToString(beforeProps["DriverInfPath"]) : "";

                // Install matched INF(s) using pnputil.exe
                string pnputil = GetSystemToolPath("pnputil.exe");
                int infInstalled = 0;
                int infNoDevice = 0;
                int infSkipped = 0;
                int infFailed = 0;
                string lastPnpErr = "";

                for (int i = 0; i < matchingInfs.Count; i++)
                {
                    string infPath = matchingInfs[i];
                    string infName = Path.GetFileName(infPath);
                    SetUpdateProgress("Installing " + devName + " (" + infName + ")...", pctStart + (pctEnd - pctStart) * 0.85);
                    AppendLog("info", "Running pnputil for " + infName + "...");

                    string pnpOut, pnpErr;
                    int pnpCode = RunHiddenTool(pnputil, "/add-driver \"" + infPath + "\" /install", 300000, out pnpOut, out pnpErr);
                    string combined = (pnpOut + "\n" + pnpErr).Trim();

                    if (pnpCode == 3010 || combined.IndexOf("System reboot is needed", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        infInstalled++;
                        rebootRequired = true;
                    }
                    else if (pnpCode == 0)
                    {
                        // pnputil exits 0 even when it only stages an INF with no matching device!
                        bool noMatch = combined.IndexOf("no matching", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       combined.IndexOf("Unable to find any matching", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       combined.IndexOf("Devices updated: 0", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool updatedConfirmed = combined.IndexOf("Driver package installed on device", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                combined.IndexOf("successfully installed on", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (noMatch && !updatedConfirmed)
                        {
                            infNoDevice++;
                        }
                        else if (!string.IsNullOrEmpty(devId) && !updatedConfirmed)
                        {
                            var afterProps = QueryLiveDeviceDriverProps(devId);
                            string afterVer = afterProps.ContainsKey("DriverVersion") ? Convert.ToString(afterProps["DriverVersion"]) : "";
                            string afterInf = afterProps.ContainsKey("DriverInfPath") ? Convert.ToString(afterProps["DriverInfPath"]) : "";
                            if (!string.Equals(beforeVer, afterVer, StringComparison.OrdinalIgnoreCase) ||
                                !string.Equals(beforeInf, afterInf, StringComparison.OrdinalIgnoreCase))
                            {
                                infInstalled++;
                            }
                            else
                            {
                                infNoDevice++;
                            }
                        }
                        else
                        {
                            infInstalled++;
                        }
                    }
                    else if (pnpCode == 259) // ERROR_NO_MORE_ITEMS (outranked by OEM/specific or already up to date)
                    {
                        infSkipped++;
                    }
                    else
                    {
                        infFailed++;
                        lastPnpErr = "code " + pnpCode + (string.IsNullOrEmpty(combined) ? "" : ": " + TruncateOneLine(combined, 180));
                    }
                }

                if (infInstalled > 0)
                {
                    outcome = "installed";
                    message = "Installed " + devName + (string.IsNullOrEmpty(targetVer) ? "" : " " + targetVer) +
                              (rebootRequired ? " (restart required)." : ".");
                }
                else if (infNoDevice > 0 && infFailed == 0)
                {
                    outcome = "skipped";
                    message = devName + ": Package added to Driver Store, but Windows did not apply it to this device (no matching hardware/rank upgrade).";
                }
                else if (infSkipped > 0 && infFailed == 0)
                {
                    outcome = "skipped";
                    string matchId = beforeProps.ContainsKey("MatchingDeviceId") ? Convert.ToString(beforeProps["MatchingDeviceId"]) : "";
                    if (matchId.IndexOf("SUBSYS_", StringComparison.OrdinalIgnoreCase) >= 0)
                        message = devName + ": Outranked by installed OEM SUBSYS-specific driver (pnputil code 259). Use vendor tool/OEM app.";
                    else
                        message = devName + ": Already at latest compatible version (pnputil code 259).";
                }
                else
                {
                    message = devName + ": pnputil failed (" + lastPnpErr + ").";
                }
            }
            catch (Exception ex)
            {
                message = devName + ": " + ex.Message;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                        Directory.Delete(tempRoot, true);
                }
                catch { }
            }
        }

        private static string ReadInfText(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0) return "";
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                int nulls = 0;
                int checkLen = Math.Min(bytes.Length, 512);
                for (int i = 1; i < checkLen; i += 2)
                {
                    if (bytes[i] == 0) nulls++;
                }
                if (checkLen >= 16 && nulls > checkLen / 8)
                    return Encoding.Unicode.GetString(bytes);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return ""; }
        }

        private static bool TryExtractInfDriverDate(string infText, out DateTime date)
        {
            date = DateTime.MinValue;
            if (string.IsNullOrEmpty(infText)) return false;
            var m = Regex.Match(infText, @"(?im)^\s*DriverVer\s*=\s*(\d{1,2}/\d{1,2}/\d{4})");
            if (!m.Success) return false;
            return DateTime.TryParseExact(m.Groups[1].Value, new string[] { "MM/dd/yyyy", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        private static bool IsInfArchCompatible(string infText, string osArch)
        {
            if (string.IsNullOrEmpty(infText)) return true;
            bool hasArm64 = Regex.IsMatch(infText, @"\bNTarm64\b", RegexOptions.IgnoreCase);
            bool hasAmd64 = Regex.IsMatch(infText, @"\bNTamd64\b", RegexOptions.IgnoreCase);
            bool hasX86 = Regex.IsMatch(infText, @"\bNTx86\b", RegexOptions.IgnoreCase);

            if (string.Equals(osArch, "ARM64", StringComparison.OrdinalIgnoreCase))
            {
                if (hasArm64) return true;
                if (hasAmd64 || hasX86) return false;
                return true;
            }
            if (string.Equals(osArch, "AMD64", StringComparison.OrdinalIgnoreCase))
            {
                if (hasAmd64) return true;
                if (hasArm64 || hasX86) return false;
                return true;
            }
            return true;
        }

        private static bool DownloadFileWithFallback(string url, string destPath, string label, double pctStart, double pctEnd, out string errMsg)
        {
            errMsg = "";
            var candidates = new List<string>();
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                candidates.Add("https://" + url.Substring(7));
            candidates.Add(url);

            foreach (string u in candidates)
            {
                if (!IsTrustedMicrosoftDownloadUrl(u)) continue;
                try
                {
                    if (File.Exists(destPath)) File.Delete(destPath);
                    using (var wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                        Exception asyncErr = null;
                        var done = new ManualResetEvent(false);
                        int lastPct = -1;

                        wc.DownloadProgressChanged += delegate (object s, DownloadProgressChangedEventArgs e)
                        {
                            int p = e.ProgressPercentage;
                            if (p != lastPct && (p % 5 == 0 || p == 100))
                            {
                                lastPct = p;
                                double mapped = pctStart + (pctEnd - pctStart) * (p / 100.0);
                                double mbDone = Math.Round(e.BytesReceived / (1024.0 * 1024.0), 1);
                                string totalStr = e.TotalBytesToReceive > 0
                                    ? (" / " + Math.Round(e.TotalBytesToReceive / (1024.0 * 1024.0), 1) + " MB")
                                    : "";
                                SetUpdateProgress("Downloading " + label + ": " + p + "% (" + mbDone + totalStr + ")...", mapped);
                            }
                        };
                        wc.DownloadFileCompleted += delegate (object s, System.ComponentModel.AsyncCompletedEventArgs e)
                        {
                            if (e.Error != null) asyncErr = e.Error;
                            else if (e.Cancelled) asyncErr = new OperationCanceledException("Download cancelled.");
                            done.Set();
                        };

                        wc.DownloadFileAsync(new Uri(u), destPath);
                        if (!done.WaitOne(TimeSpan.FromMinutes(10)))
                        {
                            wc.CancelAsync();
                            errMsg = "Download timed out after 10 minutes.";
                            continue;
                        }
                        if (asyncErr != null)
                        {
                            errMsg = asyncErr.Message;
                            continue;
                        }
                        if (File.Exists(destPath) && new FileInfo(destPath).Length > 0)
                            return true;
                        errMsg = "Downloaded file was empty.";
                    }
                }
                catch (Exception ex)
                {
                    errMsg = ex.Message;
                }
            }
            return false;
        }

        private static int RunHiddenTool(string fileName, string args, int timeoutMs, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";
            var psi = new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var proc = Process.Start(psi))
            {
                var outSb = new StringBuilder();
                var errSb = new StringBuilder();
                proc.OutputDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) outSb.AppendLine(e.Data); };
                proc.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) errSb.AppendLine(e.Data); };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    stderr = "Timed out after " + (timeoutMs / 1000) + "s";
                    stdout = outSb.ToString();
                    return -1;
                }
                proc.WaitForExit();
                stdout = outSb.ToString();
                stderr = errSb.ToString();
                return proc.ExitCode;
            }
        }

        private static string TruncateOneLine(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string flat = Regex.Replace(text, @"\s+", " ").Trim();
            if (flat.Length <= maxLen) return flat;
            return flat.Substring(0, maxLen) + "...";
        }

        public static Dictionary<string, object> RestartComputer()
        {
            if (!Controls.IsElevated())
                return new Dictionary<string, object> { { "ok", false }, { "message", "Restarting requires Administrator privileges." } };
            try
            {
                string shutdownExe = GetSystemToolPath("shutdown.exe");
                Process.Start(new ProcessStartInfo(shutdownExe, "/r /t 5 /c \"SysDeck: Restarting to finish driver/BIOS update\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return new Dictionary<string, object> { { "ok", true }, { "message", "Windows will restart in 5 seconds to complete updates." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        private static List<string> DetectOemApps()
        {
            var found = new List<string>();
            string[] regPaths = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            string[] keywords = { "Honor PC Manager", "Lenovo Vantage", "Dell Command", "SupportAssist", "HP Support Assistant", "MyASUS", "Armoury Crate", "Surface" };
            foreach (var rp in regPaths)
            {
                try
                {
                    using (var baseKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(rp))
                    {
                        if (baseKey == null) continue;
                        foreach (var sub in baseKey.GetSubKeyNames())
                        {
                            using (var k = baseKey.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                string dn = (k.GetValue("DisplayName") ?? "").ToString().Trim();
                                if (string.IsNullOrEmpty(dn)) continue;
                                foreach (var kw in keywords)
                                {
                                    if (dn.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0 && !found.Contains(dn))
                                        found.Add(dn);
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return found;
        }

        public static string BuildReportMarkdown()
        {
            lock (_lock)
            {
                return DriverResearch.BuildMarkdownReport(
                    _bios, _docks, _peripherals, _catalogUpdates, _wuUpdates,
                    _stagedOutranked, _safetyFiltered, _problems, _companionApps, _vendorLinks, _lastScanTime);
            }
        }

        private static List<Dictionary<string, object>> BuildVendorLinks(
            string mfg, string model, string cpu,
            List<Dictionary<string, object>> docks,
            List<Dictionary<string, object>> peripherals)
        {
            var links = new List<Dictionary<string, object>>();
            links.Add(new Dictionary<string, object> { { "label", "Windows Optional Drivers" }, { "url", "ms-settings:windowsupdate-optionalupdates" }, { "kind", "system" } });
            links.Add(new Dictionary<string, object> { { "label", "Windows Update" }, { "url", "ms-settings:windowsupdate" }, { "kind", "system" } });

            string all = (mfg + " " + model).ToUpperInvariant();
            string cpuUp = (cpu ?? "").ToUpperInvariant();
            if (cpuUp.Contains("SNAPDRAGON") || cpuUp.Contains("QUALCOMM") || cpuUp.Contains("ORYON"))
                links.Add(new Dictionary<string, object> { { "label", "Qualcomm Adreno Drivers" }, { "url", "https://softwarecenter.qualcomm.com/catalog" }, { "kind", "vendor" } });
            if (cpuUp.Contains("INTEL"))
            {
                links.Add(new Dictionary<string, object> { { "label", "Intel Driver & Support" }, { "url", "https://www.intel.com/content/www/us/en/support/detect.html" }, { "kind", "vendor" } });
                links.Add(new Dictionary<string, object> { { "label", "Intel Arc Graphics (WHQL)" }, { "url", "https://www.intel.com/content/www/us/en/download/785597/intel-arc-graphics-windows.html" }, { "kind", "vendor" } });
                links.Add(new Dictionary<string, object> { { "label", "Intel Wi-Fi Drivers" }, { "url", "https://www.intel.com/content/www/us/en/download/19351/intel-wireless-wi-fi-drivers-for-windows-10-and-windows-11.html" }, { "kind", "vendor" } });
                links.Add(new Dictionary<string, object> { { "label", "Intel Bluetooth Drivers" }, { "url", "https://www.intel.com/content/www/us/en/download/18649/intel-wireless-bluetooth-drivers-for-windows-10-and-windows-11.html" }, { "kind", "vendor" } });
                links.Add(new Dictionary<string, object> { { "label", "Intel NPU (AI Boost)" }, { "url", "https://www.intel.com/content/www/us/en/download/794734/intel-npu-driver-windows.html" }, { "kind", "vendor" } });
            }
            if (cpuUp.Contains("AMD") || cpuUp.Contains("RYZEN"))
                links.Add(new Dictionary<string, object> { { "label", "AMD Drivers" }, { "url", "https://www.amd.com/en/support/download/drivers.html" }, { "kind", "vendor" } });

            if (all.Contains("HONOR"))
                links.Add(new Dictionary<string, object> { { "label", "HONOR Support & BIOS" }, { "url", "https://www.honor.com/global/support/" }, { "kind", "oem" } });
            else if (all.Contains("LENOVO"))
                links.Add(new Dictionary<string, object> { { "label", "Lenovo Support & BIOS" }, { "url", "https://pcsupport.lenovo.com/" }, { "kind", "oem" } });
            else if (all.Contains("DELL"))
                links.Add(new Dictionary<string, object> { { "label", "Dell Support & BIOS" }, { "url", "https://www.dell.com/support/" }, { "kind", "oem" } });
            else if (all.Contains("HP"))
                links.Add(new Dictionary<string, object> { { "label", "HP Support & BIOS" }, { "kind", "oem" }, { "url", "https://support.hp.com/" } });
            else if (all.Contains("ASUS"))
                links.Add(new Dictionary<string, object> { { "label", "ASUS Support & BIOS" }, { "url", "https://www.asus.com/support/" }, { "kind", "oem" } });

            if (docks != null && docks.Any(d => d["modelCode"].ToString() == "40AY"))
                links.Add(new Dictionary<string, object> { { "label", "ThinkPad Dock 40AY FW" }, { "url", "https://pcsupport.lenovo.com/us/en/solutions/ds548947" }, { "kind", "dock" } });
            if (peripherals != null && peripherals.Any(p => p["name"].ToString().IndexOf("Jabra", StringComparison.OrdinalIgnoreCase) >= 0))
                links.Add(new Dictionary<string, object> { { "label", "Jabra Direct FW Tool" }, { "url", "https://www.jabra.com/supportpages/jabra-direct" }, { "kind", "peripheral" } });
            if (peripherals != null && peripherals.Any(p => p["name"].ToString().IndexOf("LG ", StringComparison.OrdinalIgnoreCase) >= 0))
                links.Add(new Dictionary<string, object> { { "label", "LG Monitor Firmware" }, { "url", "https://www.lg.com/us/support/software-firmware-drivers" }, { "kind", "peripheral" } });

            return links;
        }

        public static Dictionary<string, object> OpenSafeUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Empty URL." } };
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Only https:// and ms-settings: links are allowed." } };
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return new Dictionary<string, object> { { "ok", true } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        public static Dictionary<string, object> OpenOemApp()
        {
            string[] candidates = {
                @"C:\Program Files\HONOR\PCManager\PCManager.exe",
                @"C:\Program Files (x86)\HONOR\PCManager\PCManager.exe",
                @"C:\Program Files\Huawei\PCManager\PCManager.exe",
                @"C:\Program Files\G-Helper\GHelper.exe",
                @"C:\Program Files\ASUS\Armoury Crate Service\ArmouryCrate.exe",
                @"C:\Program Files\Dell\Power Manager\DPMApp.exe"
            };
            foreach (var p in candidates)
            {
                if (File.Exists(p))
                {
                    try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); return new Dictionary<string, object> { { "ok", true }, { "path", p } }; }
                    catch (Exception ex) { return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
                }
            }
            return OpenSafeUrl("ms-settings:windowsupdate-optionalupdates");
        }

        private static string ExplainPnpCode(int code)
        {
            if (code == 10) return "Device cannot start (driver/hardware error)";
            if (code == 18) return "Reinstall drivers for this device";
            if (code == 22) return "Disabled in Device Manager (not necessarily broken)";
            if (code == 28) return "Driver not installed";
            if (code == 31) return "Device not working properly";
            if (code == 39) return "Corrupted or missing driver";
            if (code == 43) return "Device reported problems (stopped by Windows)";
            if (code == 45) return "Currently disconnected";
            if (code == 52) return "Unsigned driver blocked";
            if (code == 56) return "Class config pending (often benign on WAN Miniport/VPN)";
            return "PnP error code " + code;
        }
    }
}
