using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace PulseApp
{
    internal static class DriverHub
    {
        private static readonly object _lock = new object();
        private static bool _scanning = false;
        private static string _statusText = "Idle";
        private static double _progressPct = 0.0;
        private static string _lastScanTime = "";
        private static string _error = "";

        private static Dictionary<string, object> _bios = new Dictionary<string, object>();
        private static List<Dictionary<string, object>> _firmware = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _problems = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _drivers = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _catalogUpdates = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _wuUpdates = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _vendorLinks = new List<Dictionary<string, object>>();
        private static List<string> _oemApps = new List<string>();
        private static int _catalogQueriedCount = 0;
        private static string _wuStatus = "Not scanned yet";
        private static string _catalogStatus = "Not scanned yet";

        // Retain Update COM objects? No — keep simple serializable keys + fresh search on explicit install.

        public static Dictionary<string, object> StartScan()
        {
            lock (_lock)
            {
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
                    { "isAdmin", Controls.IsElevated() },
                    { "powerOnline", SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online },
                    { "batteryPct", (int)Math.Round(SystemInformation.PowerStatus.BatteryLifePercent * 100.0) }
                };
            }
        }

        private class LocalDriver
        {
            public string DeviceClass;
            public string DeviceName;
            public string Manufacturer;
            public string DriverVersion;
            public DateTime DriverDate;
            public bool HasDate;
            public bool IsInbox;
            public string HardwareId;
            public string CatalogQuery;
            public int AgeDays;
        }

        private static void RunScanWorker()
        {
            try
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
                if (ServicePointManager.DefaultConnectionLimit < 12)
                    ServicePointManager.DefaultConnectionLimit = 12;

                // 1. Local BIOS, System, Firmware & Signed Drivers
                string sysMfg = "", sysModel = "", cpuName = "";
                var biosDict = new Dictionary<string, object>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
                    {
                        foreach (ManagementObject o in s.Get())
                        {
                            sysMfg = (o["Manufacturer"] ?? "").ToString().Trim();
                            sysModel = (o["Model"] ?? "").ToString().Trim();
                        }
                    }
                    using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor"))
                    {
                        foreach (ManagementObject o in s.Get()) { cpuName = (o["Name"] ?? "").ToString().Trim(); break; }
                    }
                    using (var s = new ManagementObjectSearcher("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"))
                    {
                        foreach (ManagementObject o in s.Get())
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
                            string pa = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
                            biosDict["arch"] = string.IsNullOrEmpty(pa) ? (Environment.Is64BitOperatingSystem ? "64-bit" : "x86") : pa;
                            break;
                        }
                    }
                }
                catch { }

                // Fallback arch without needing System.Runtime.InteropServices.RuntimeInformation on older .NET 4.x
                if (!biosDict.ContainsKey("arch") || string.IsNullOrEmpty(biosDict["arch"].ToString()))
                {
                    string pa = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
                    biosDict["arch"] = string.IsNullOrEmpty(pa) ? "64-bit" : pa;
                }

                var oemApps = DetectOemApps();
                var vendorLinks = BuildVendorLinks(sysMfg, sysModel, cpuName);

                // Problem / Disabled PnP Devices
                var problems = new List<Dictionary<string, object>>();
                var firmwareList = new List<Dictionary<string, object>>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Name, DeviceID, PNPClass, ConfigManagerErrorCode, Status FROM Win32_PnPEntity"))
                    {
                        foreach (ManagementObject o in s.Get())
                        {
                            string name = (o["Name"] ?? "").ToString().Trim();
                            string devId = (o["DeviceID"] ?? "").ToString().Trim();
                            string cls = (o["PNPClass"] ?? "").ToString().Trim();
                            uint code = o["ConfigManagerErrorCode"] != null ? Convert.ToUInt32(o["ConfigManagerErrorCode"]) : 0;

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
                                    { "status", (o["Status"] ?? "OK").ToString() },
                                    { "deviceId", devId }
                                });
                            }
                        }
                    }
                }
                catch { }

                // Key Signed Drivers
                var allLocal = new List<LocalDriver>();
                var keyClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "DISPLAY", "NET", "BLUETOOTH", "MEDIA", "FIRMWARE", "SCSIADAPTER", "CAMERA", "COMPUTE"
                };
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT DeviceClass, DeviceName, Manufacturer, DriverVersion, DriverDate, HardWareID FROM Win32_PnPSignedDriver"))
                    {
                        foreach (ManagementObject o in s.Get())
                        {
                            string name = (o["DeviceName"] ?? "").ToString().Trim();
                            string cls = (o["DeviceClass"] ?? "").ToString().Trim();
                            if (string.IsNullOrEmpty(name) || !keyClasses.Contains(cls)) continue;

                            DateTime dd = DateTime.MinValue;
                            bool hasDate = false;
                            if (o["DriverDate"] != null)
                            {
                                try
                                {
                                    dd = ManagementDateTimeConverter.ToDateTime(o["DriverDate"].ToString());
                                    hasDate = dd.Year >= 1995;
                                }
                                catch { }
                            }
                            bool isInbox = hasDate && dd.Year <= 2007; // 2006-06-21 MS inbox stub
                            string hwid = (o["HardWareID"] ?? "").ToString().Trim();
                            string ver = (o["DriverVersion"] ?? "").ToString().Trim();
                            string mfg = (o["Manufacturer"] ?? "").ToString().Trim();
                            int ageDays = (hasDate && !isInbox) ? Math.Max(0, (int)(DateTime.Now - dd).TotalDays) : -1;

                            allLocal.Add(new LocalDriver
                            {
                                DeviceClass = cls,
                                DeviceName = name,
                                Manufacturer = mfg,
                                DriverVersion = ver,
                                DriverDate = dd,
                                HasDate = hasDate,
                                IsInbox = isInbox,
                                HardwareId = hwid,
                                CatalogQuery = ExtractCatalogQuery(hwid),
                                AgeDays = ageDays
                            });
                        }
                    }
                }
                catch { }

                // Deduplicate non-inbox drivers by DeviceName (keep newest if duplicates)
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
                    { "manufacturer", d.Manufacturer },
                    { "version", d.DriverVersion },
                    { "date", d.HasDate ? d.DriverDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "Unknown" },
                    { "ageDays", d.AgeDays },
                    { "aged", d.AgeDays >= 365 },
                    { "hardwareId", d.HardwareId },
                    { "catalogQuery", d.CatalogQuery }
                }).ToList();

                lock (_lock)
                {
                    _bios = biosDict;
                    _firmware = firmwareList;
                    _problems = problems;
                    _drivers = driverOut;
                    _vendorLinks = vendorLinks;
                    _oemApps = oemApps;
                    _progressPct = 32.0;
                    _statusText = "Querying Microsoft Update Catalog by hardware ID...";
                }

                // 2. Direct Microsoft Update Catalog HWID scan (finds WHQL updates even when WU queue = 0!)
                var catalogCandidates = keyDrivers
                    .Where(d => !string.IsNullOrEmpty(d.CatalogQuery))
                    .GroupBy(d => d.CatalogQuery, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderBy(d => PriorityRank(d.DeviceClass))
                    .Take(10)
                    .ToList();

                var catalogResults = new List<Dictionary<string, object>>();
                int queried = 0;
                int catOk = 0;
                foreach (var drv in catalogCandidates)
                {
                    queried++;
                    lock (_lock)
                    {
                        _catalogQueriedCount = queried;
                        _progressPct = 32.0 + (queried / (double)Math.Max(1, catalogCandidates.Count)) * 40.0;
                        _statusText = "Catalog check (" + queried + "/" + catalogCandidates.Count + "): " + drv.DeviceName;
                    }
                    try
                    {
                        var found = QueryCatalogForDriver(drv);
                        catOk++;
                        if (found != null) catalogResults.Add(found);
                    }
                    catch { }
                }

                catalogResults = catalogResults
                    .OrderByDescending(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]))
                    .ThenBy(x => x["deviceName"].ToString())
                    .ToList();

                lock (_lock)
                {
                    _catalogUpdates = catalogResults;
                    int newer = catalogResults.Count(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"]));
                    _catalogStatus = "Checked " + catOk + "/" + catalogCandidates.Count + " hardware IDs · " + newer + " newer WHQL driver(s) found";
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
                    _scanning = false;
                    _progressPct = 100.0;
                    _statusText = "Scan complete";
                    _lastScanTime = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _scanning = false;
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

        private static string ExtractCatalogQuery(string hwid)
        {
            if (string.IsNullOrEmpty(hwid)) return "";
            // UEFI\RES_{guid}
            var mUefi = Regex.Match(hwid, @"\{([0-9a-fA-F\-]{36})\}");
            if (mUefi.Success) return mUefi.Groups[1].Value.ToLowerInvariant();
            // PCI\VEN_XXXX&DEV_YYYY
            var mPci = Regex.Match(hwid, @"(VEN_[0-9A-Fa-f]{4}&DEV_[0-9A-Fa-f]{4})");
            if (mPci.Success) return mPci.Groups[1].Value.ToUpperInvariant();
            // USB\VID_XXXX&PID_YYYY
            var mUsb = Regex.Match(hwid, @"(VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4})");
            if (mUsb.Success) return mUsb.Groups[1].Value.ToUpperInvariant();
            // ACPI\VEN_XXXX&DEV_YYYY
            var mAcpi = Regex.Match(hwid, @"(VEN_[0-9A-Za-z]+&DEV_[0-9A-Za-z]+)");
            if (mAcpi.Success) return mAcpi.Groups[1].Value.ToUpperInvariant();
            return "";
        }

        private static Dictionary<string, object> QueryCatalogForDriver(LocalDriver drv)
        {
            string url = "https://www.catalog.update.microsoft.com/Search.aspx?q=" + Uri.EscapeDataString(drv.CatalogQuery);
            string html;
            using (var wc = new WebClient())
            {
                wc.Encoding = System.Text.Encoding.UTF8;
                wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                html = wc.DownloadString(url);
            }

            int idx = html.IndexOf("ctl00_catalogBody_updateMatches", StringComparison.Ordinal);
            if (idx < 0) return null;

            string sub = html.Substring(idx);
            var rows = Regex.Matches(sub, @"(?s)<tr[^>]*id=""([0-9a-f\-]{36})_R\d+""[^>]*>(.*?)</tr>");
            if (rows.Count == 0) return null;

            string bestUid = "", bestTitle = "", bestProd = "", bestCat = "", bestDateStr = "", bestVer = "", bestSize = "";
            DateTime bestDate = DateTime.MinValue;
            Version bestVerObj = null;
            int bestScore = int.MinValue;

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

                // Filter obvious Win10/Server mismatch if Win11 entries exist via scoring
                int score = 0;
                if (prod.IndexOf("Windows 11", StringComparison.OrdinalIgnoreCase) >= 0) score += 100;
                if (prod.IndexOf("25H2", StringComparison.OrdinalIgnoreCase) >= 0 || prod.IndexOf("24H2", StringComparison.OrdinalIgnoreCase) >= 0) score += 40;
                if (prod.IndexOf("Server", StringComparison.OrdinalIgnoreCase) >= 0) score -= 200;

                DateTime parsedDate;
                bool hasCatDate = DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate);
                if (hasCatDate) score += (parsedDate.Year * 12 + parsedDate.Month) / 10;

                Version vObj = TryExtractVersion(verStr);
                if (vObj == null) vObj = TryExtractVersion(title);

                bool better = false;
                if (bestUid == "") better = true;
                else if (vObj != null && bestVerObj != null)
                {
                    int c = vObj.CompareTo(bestVerObj);
                    if (c > 0 && score >= bestScore - 50) better = true;
                    else if (c == 0 && score > bestScore) better = true;
                }
                else if (hasCatDate && bestDate != DateTime.MinValue)
                {
                    if (parsedDate > bestDate && score >= bestScore - 50) better = true;
                    else if (parsedDate == bestDate && score > bestScore) better = true;
                }
                else if (score > bestScore) better = true;

                if (better)
                {
                    bestUid = uid;
                    bestTitle = title;
                    bestProd = prod;
                    bestCat = cat;
                    bestDateStr = hasCatDate ? parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dateStr;
                    bestDate = hasCatDate ? parsedDate : DateTime.MinValue;
                    bestVer = vObj != null ? vObj.ToString() : (string.Equals(verStr, "n/a", StringComparison.OrdinalIgnoreCase) ? "" : verStr);
                    bestVerObj = vObj;
                    // Keep compact MB string only (strip trailing raw byte count)
                    var sm = Regex.Match(sizeStr, @"([0-9\.]+\s*(?:KB|MB|GB))", RegexOptions.IgnoreCase);
                    bestSize = sm.Success ? sm.Groups[1].Value : sizeStr;
                    bestScore = score;
                }
            }

            if (string.IsNullOrEmpty(bestUid)) return null;

            Version instVer = TryExtractVersion(drv.DriverVersion);
            bool isNewer = false;
            if (bestVerObj != null && instVer != null)
            {
                isNewer = bestVerObj.CompareTo(instVer) > 0;
            }
            else if (bestDate != DateTime.MinValue && drv.HasDate)
            {
                isNewer = bestDate > drv.DriverDate.AddDays(3);
            }

            return new Dictionary<string, object>
            {
                { "deviceName", drv.DeviceName },
                { "deviceClass", drv.DeviceClass },
                { "query", drv.CatalogQuery },
                { "installedVersion", drv.DriverVersion },
                { "installedDate", drv.HasDate ? drv.DriverDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "Unknown" },
                { "updateId", bestUid },
                { "title", bestTitle },
                { "product", bestProd },
                { "category", bestCat },
                { "catalogVersion", string.IsNullOrEmpty(bestVer) ? "see title" : bestVer },
                { "catalogDate", bestDateStr },
                { "size", bestSize },
                { "isNewer", isNewer },
                { "isFirmware", string.Equals(drv.DeviceClass, "FIRMWARE", StringComparison.OrdinalIgnoreCase) },
                { "detailsUrl", "https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid=" + bestUid },
                { "searchUrl", url }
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

        public static Dictionary<string, object> ResolveCatalogDownload(string updateId)
        {
            if (string.IsNullOrEmpty(updateId) || !Regex.IsMatch(updateId, @"^[0-9a-fA-F\-]{36}$"))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid Catalog Update ID." } };

            try
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "Mozilla/5.0");
                    wc.Headers.Add("Content-Type", "application/x-www-form-urlencoded");
                    string jsonArr = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
                    string body = "updateIDs=" + Uri.EscapeDataString(jsonArr);
                    string dlg = wc.UploadString("https://www.catalog.update.microsoft.com/DownloadDialog.aspx", "POST", body);
                    var urls = new List<string>();
                    foreach (Match m in Regex.Matches(dlg, @"https?://[^'""\s]+\.(?:cab|msu|exe)", RegexOptions.IgnoreCase))
                    {
                        string u = m.Value;
                        if (u.IndexOf("microsoft.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            u.IndexOf("windowsupdate.com", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (!urls.Contains(u)) urls.Add(u);
                        }
                    }
                    if (urls.Count == 0)
                        return new Dictionary<string, object> { { "ok", false }, { "message", "No direct Microsoft download link found. Open the Details link instead." } };

                    return new Dictionary<string, object> { { "ok", true }, { "urls", urls } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        public static Dictionary<string, object> InstallWuUpdate(string updateId)
        {
            if (string.IsNullOrEmpty(updateId))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Missing update ID." } };
            if (!Controls.IsElevated())
                return new Dictionary<string, object> { { "ok", false }, { "needsAdmin", true }, { "message", "Installing drivers/firmware requires Administrator privileges." } };

            try
            {
                Type tSess = Type.GetTypeFromProgID("Microsoft.Update.Session");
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
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Update not found in Windows Update queue (may already be installed)." } };

                string title = Convert.ToString(target.Title);
                bool isFw = title.IndexOf("Firmware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            title.IndexOf("BIOS", StringComparison.OrdinalIgnoreCase) >= 0;

                // Hard safety gate for BIOS / UEFI firmware updates!
                if (isFw)
                {
                    var ps = SystemInformation.PowerStatus;
                    int batPct = (int)Math.Round(ps.BatteryLifePercent * 100.0);
                    if (ps.PowerLineStatus != PowerLineStatus.Online)
                        return new Dictionary<string, object> { { "ok", false }, { "message", "SAFETY BLOCK: Plug in AC charger before installing BIOS/Firmware updates." } };
                    if (ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && batPct < 40)
                        return new Dictionary<string, object> { { "ok", false }, { "message", "SAFETY BLOCK: Charge battery to at least 40% (currently " + batPct + "%) before installing firmware." } };
                }

                dynamic coll = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl"));
                coll.Add(target);

                dynamic downloader = sess.CreateUpdateDownloader();
                downloader.Updates = coll;
                dynamic dlRes = downloader.Download();
                if ((int)dlRes.ResultCode != 2 && (int)dlRes.ResultCode != 3)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Download did not succeed (result code " + dlRes.ResultCode + ")." } };

                dynamic installer = sess.CreateUpdateInstaller();
                installer.Updates = coll;
                dynamic instRes = installer.Install();
                bool reboot = (bool)instRes.RebootRequired;
                return new Dictionary<string, object>
                {
                    { "ok", (int)instRes.ResultCode == 2 || (int)instRes.ResultCode == 3 },
                    { "rebootRequired", reboot },
                    { "message", "Installed '" + title + "' (code " + instRes.ResultCode + (reboot ? ", reboot required)." : ").") }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Install failed: " + ex.Message } };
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

        private static List<Dictionary<string, object>> BuildVendorLinks(string mfg, string model, string cpu)
        {
            var links = new List<Dictionary<string, object>>();
            links.Add(new Dictionary<string, object> { { "label", "Windows Optional Drivers" }, { "url", "ms-settings:windowsupdate-optionalupdates" }, { "kind", "system" } });
            links.Add(new Dictionary<string, object> { { "label", "Windows Update" }, { "url", "ms-settings:windowsupdate" }, { "kind", "system" } });

            string all = (mfg + " " + model).ToUpperInvariant();
            string cpuUp = (cpu ?? "").ToUpperInvariant();
            if (cpuUp.Contains("SNAPDRAGON") || cpuUp.Contains("QUALCOMM") || cpuUp.Contains("ORYON"))
                links.Add(new Dictionary<string, object> { { "label", "Qualcomm Adreno Drivers" }, { "url", "https://softwarecenter.qualcomm.com/catalog" }, { "kind", "vendor" } });
            if (cpuUp.Contains("INTEL"))
                links.Add(new Dictionary<string, object> { { "label", "Intel Driver & Support" }, { "url", "https://www.intel.com/content/www/us/en/support/detect.html" }, { "kind", "vendor" } });
            if (cpuUp.Contains("AMD") || cpuUp.Contains("RYZEN"))
                links.Add(new Dictionary<string, object> { { "label", "AMD Drivers" }, { "url", "https://www.amd.com/en/support/download/drivers.html" }, { "kind", "vendor" } });

            if (all.Contains("HONOR"))
                links.Add(new Dictionary<string, object> { { "label", "HONOR Support & BIOS" }, { "url", "https://www.honor.com/global/support/" }, { "kind", "oem" } });
            else if (all.Contains("LENOVO"))
                links.Add(new Dictionary<string, object> { { "label", "Lenovo Support & BIOS" }, { "url", "https://pcsupport.lenovo.com/" }, { "kind", "oem" } });
            else if (all.Contains("DELL"))
                links.Add(new Dictionary<string, object> { { "label", "Dell Support & BIOS" }, { "url", "https://www.dell.com/support/" }, { "kind", "oem" } });
            else if (all.Contains("HP"))
                links.Add(new Dictionary<string, object> { { "label", "HP Support & BIOS" }, { "url", "https://support.hp.com/" }, { "kind", "oem" } });
            else if (all.Contains("ASUS"))
                links.Add(new Dictionary<string, object> { { "label", "ASUS Support & BIOS" }, { "url", "https://www.asus.com/support/" }, { "kind", "oem" } });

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
                @"C:\Program Files\Huawei\PCManager\PCManager.exe"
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
            return "PnP error code " + code;
        }
    }
}
