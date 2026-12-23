using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace PulseApp
{
    internal static class DriverResearch
    {
        internal sealed class PnpEntitySnapshot
        {
            public string Name;
            public string DeviceId;
            public string PnpClass;
            public uint ErrorCode;
            public string Status;
            public string[] HardwareIds;
        }

        internal sealed class SignedDriverSnapshot
        {
            public string DeviceClass;
            public string DeviceName;
            public string DeviceId;
            public string Manufacturer;
            public string Provider;
            public string InfName;
            public string DriverVersion;
            public string DriverDateRaw;
            public string HardwareId;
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

        private static readonly string[] BetaKeywords = new string[]
        {
            "beta", "preview", "insider", "pre-release", "prerelease",
            "engineering", "canary", "alpha", "test driver", "experimental", "dev channel"
        };

        private static readonly string[] CompetingPcOems = new string[]
        {
            "honor", "huawei", "xiaomi", "redmi", "lenovo", "dell", "hewlett-packard",
            "hp inc", "asus", "acer", "msi", "gigabyte", "samsung", "lg electronics",
            "razer", "toshiba", "fujitsu", "panasonic", "sony", "dynabook"
        };

        public static bool IsBetaOrPreview(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string low = text.ToLowerInvariant();
            for (int i = 0; i < BetaKeywords.Length; i++)
            {
                if (low.Contains(BetaKeywords[i])) return true;
            }
            if (Regex.IsMatch(text, @"\b(RC\d|ES\d|WIP)\b")) return true;
            return false;
        }

        private static string DetectBrandToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string low = text.ToLowerInvariant();
            for (int i = 0; i < CompetingPcOems.Length; i++)
            {
                if (low.Contains(CompetingPcOems[i])) return CompetingPcOems[i];
            }
            return "";
        }

        public static bool IsCrossOemConflict(string sysMfg, string deviceClass, string pkgCompany, string pkgProvider, out string reason)
        {
            reason = "";
            string sysBrand = DetectBrandToken(sysMfg);
            if (string.IsNullOrEmpty(sysBrand)) return false;

            string cls = (deviceClass ?? "").ToUpperInvariant();
            bool oemSensitive = (cls == "MONITOR" || cls == "FIRMWARE" || cls == "AUDIOPROCESSINGOBJECT" || cls == "BIOMETRIC");
            if (!oemSensitive) return false;

            // Provider conflict (e.g. Xiaomi monitor driver on an Honor laptop)
            string provBrand = DetectBrandToken(pkgProvider);
            if (!string.IsNullOrEmpty(provBrand) && provBrand != sysBrand)
            {
                // Honor/Huawei shared ecosystem tolerance not assumed; keep strict OEM match
                if (cls == "MONITOR" || cls == "FIRMWARE" || cls == "AUDIOPROCESSINGOBJECT")
                {
                    reason = "Cross-OEM provider blocked (" + pkgProvider + " package on " + sysMfg + " PC).";
                    return true;
                }
            }

            // Company conflict on internal monitors & firmware capsules
            if (cls == "MONITOR" || cls == "FIRMWARE")
            {
                string compBrand = DetectBrandToken(pkgCompany);
                if (!string.IsNullOrEmpty(compBrand) && compBrand != sysBrand)
                {
                    reason = "Cross-OEM package blocked (" + pkgCompany + " submission on " + sysMfg + " PC).";
                    return true;
                }
            }
            return false;
        }

        public static string ExtractRevFirmware(string hwidOrList)
        {
            if (string.IsNullOrEmpty(hwidOrList)) return "";
            Match m = Regex.Match(hwidOrList, @"&REV_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
            if (!m.Success) return "";
            string hex = m.Groups[1].Value;
            if (hex.Length == 4)
            {
                int a, b, c;
                if (int.TryParse(hex.Substring(0, 1), out a) &&
                    int.TryParse(hex.Substring(1, 1), out b) &&
                    int.TryParse(hex.Substring(2, 2), out c))
                {
                    return a + "." + b + "." + c;
                }
            }
            return hex;
        }

        private static string DecodeWmiChars(object raw)
        {
            if (raw == null) return "";
            ushort[] arr = raw as ushort[];
            if (arr == null) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] == 0) break;
                sb.Append((char)arr[i]);
            }
            return sb.ToString().Trim();
        }

        private static string DecodeMonitorBrand(string pnpCode)
        {
            string c = (pnpCode ?? "").ToUpperInvariant();
            if (c == "GSM") return "LG Electronics";
            if (c == "DEL") return "Dell";
            if (c == "SAM") return "Samsung";
            if (c == "LEN") return "Lenovo";
            if (c == "HPN" || c == "HWP") return "HP";
            if (c == "AUS" || c == "ACI") return "ASUS";
            if (c == "BNQ") return "BenQ";
            if (c == "AOC") return "AOC";
            if (c == "PHL") return "Philips";
            if (c == "ACR") return "Acer";
            if (c == "MSI") return "MSI";
            if (c == "EDO") return "EDO (Internal Panel)";
            if (c == "BOE") return "BOE (Internal Panel)";
            if (c == "SDC") return "Samsung Display (Internal Panel)";
            return pnpCode;
        }

        public static List<string> DetectCompanionApps()
        {
            var found = new List<string>();
            string[] mustMatch = new string[]
            {
                "Jabra Direct", "Lenovo Dock Manager", "Driver & Support Assistant",
                "Logi Options", "Logitech G HUB", "Logi Download Assistant",
                "LG OnScreen Control", "LG Switch", "Honor PC Manager"
            };
            string[] regPaths = new string[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (var root in new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                for (int r = 0; r < regPaths.Length; r++)
                {
                    try
                    {
                        using (var bk = root.OpenSubKey(regPaths[r]))
                        {
                            if (bk == null) continue;
                            foreach (var sub in bk.GetSubKeyNames())
                            {
                                using (var k = bk.OpenSubKey(sub))
                                {
                                    if (k == null) continue;
                                    string dn = (k.GetValue("DisplayName") ?? "").ToString().Trim();
                                    string dv = (k.GetValue("DisplayVersion") ?? "").ToString().Trim();
                                    if (string.IsNullOrEmpty(dn)) continue;
                                    for (int i = 0; i < mustMatch.Length; i++)
                                    {
                                        if (dn.IndexOf(mustMatch[i], StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            string entry = string.IsNullOrEmpty(dv) ? dn : (dn + " (" + dv + ")");
                                            if (!found.Contains(entry)) found.Add(entry);
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }

        private static bool HasInstalledApp(List<string> apps, string needle)
        {
            for (int i = 0; i < apps.Count; i++)
            {
                if (apps[i].IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        public static Dictionary<string, object> QueryLenovoDockCatalog(string dockModelCode, string currentFw)
        {
            var result = new Dictionary<string, object>
            {
                { "checked", false },
                { "latestVersion", "" },
                { "releaseDate", "" },
                { "updateAvailable", false },
                { "downloadUrl", "" },
                { "sha256", "" },
                { "xmlUrl", "" },
                { "status", "Not checked" }
            };
            if (string.IsNullOrEmpty(dockModelCode)) return result;

            string catalogUrl = "https://download.lenovo.com/catalog/" + dockModelCode + "_Win11.xml";
            try
            {
                using (var wc = new TimeoutWebClient(12000))
                {
                    wc.Encoding = Encoding.UTF8;
                    wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    string catXml = wc.DownloadString(catalogUrl);
                    Match mFw = Regex.Match(catXml, @"<location>(https://download\.lenovo\.com/pccbbs/mobiles/usbcundkfw[^<]+\.xml)</location>", RegexOptions.IgnoreCase);
                    if (!mFw.Success)
                        mFw = Regex.Match(catXml, @"<location>(https://download\.lenovo\.com/[^<]+fw[^<]+\.xml)</location>", RegexOptions.IgnoreCase);
                    if (!mFw.Success)
                    {
                        result["status"] = "No firmware entry in Lenovo catalog";
                        return result;
                    }
                    string fwXmlUrl = mFw.Groups[1].Value;
                    result["xmlUrl"] = fwXmlUrl;
                    string pkgXml = wc.DownloadString(fwXmlUrl);
                    XmlDocument doc = new XmlDocument();
                    doc.LoadXml(pkgXml);
                    XmlNode pkgNode = doc.SelectSingleNode("//Package");
                    string latestVer = pkgNode != null && pkgNode.Attributes["version"] != null ? pkgNode.Attributes["version"].Value : "";
                    XmlNode relNode = doc.SelectSingleNode("//ReleaseDate");
                    string relDate = relNode != null ? relNode.InnerText.Trim() : "";
                    XmlNode nameNode = doc.SelectSingleNode("//Files/Installer/File/Name");
                    string exeName = nameNode != null ? nameNode.InnerText.Trim() : "";
                    XmlNode crcNode = doc.SelectSingleNode("//Files/Installer/File/CRC");
                    string sha = crcNode != null ? crcNode.InnerText.Trim() : "";

                    result["checked"] = true;
                    result["latestVersion"] = latestVer;
                    result["releaseDate"] = relDate;
                    result["sha256"] = sha;
                    if (!string.IsNullOrEmpty(exeName))
                        result["downloadUrl"] = "https://download.lenovo.com/pccbbs/mobiles/" + exeName;

                    bool newer = false;
                    Version curV, latV;
                    if (TryParseVer(currentFw, out curV) && TryParseVer(latestVer, out latV))
                        newer = latV.CompareTo(curV) > 0;
                    result["updateAvailable"] = newer;
                    result["status"] = newer
                        ? ("Update available: " + currentFw + " → " + latestVer + " (" + relDate + ")")
                        : ("Up to date (" + (string.IsNullOrEmpty(latestVer) ? currentFw : latestVer) + ")");
                }
            }
            catch (Exception ex)
            {
                result["status"] = "Catalog check skipped: " + Trunc(ex.Message, 80);
            }
            return result;
        }

        private static bool TryParseVer(string s, out Version v)
        {
            v = null;
            if (string.IsNullOrEmpty(s)) return false;
            Match m = Regex.Match(s, @"(\d+\.\d+(?:\.\d+)?(?:\.\d+)?)");
            if (!m.Success) return false;
            string vs = m.Groups[1].Value;
            if (vs.Split('.').Length == 2) vs += ".0";
            return Version.TryParse(vs, out v);
        }

        public static void ScanDocksAndPeripherals(
            List<string> companionApps,
            out List<Dictionary<string, object>> docks,
            out List<Dictionary<string, object>> peripherals,
            out string dockSummary)
        {
            ScanDocksAndPeripherals(companionApps, null, null, out docks, out peripherals, out dockSummary);
        }

        public static void ScanDocksAndPeripherals(
            List<string> companionApps,
            List<PnpEntitySnapshot> pnpSnapshot,
            List<SignedDriverSnapshot> signedDriverSnapshot,
            out List<Dictionary<string, object>> docks,
            out List<Dictionary<string, object>> peripherals,
            out string dockSummary)
        {
            docks = new List<Dictionary<string, object>>();
            peripherals = new List<Dictionary<string, object>>();
            var seenPeriphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sawLenovo40AY = false;
            string lenovo40AYRev = "";
            string lenovo40AYSerial = "";
            bool sawRealtekGbE = false;
            string rtkGbEId = "";
            string rtkGbEVer = "";
            bool sawJabra = false;
            string jabraName = "";
            bool sawLogiUnify = false;
            bool sawLogiLightspeed = false;
            string logiLightspeedVer = "";
            bool sawUsb4 = false;
            string usb4Ver = "";

            if (pnpSnapshot == null)
            {
                pnpSnapshot = new List<PnpEntitySnapshot>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Name, DeviceID, PNPClass, HardwareID, Status FROM Win32_PnPEntity WHERE Status='OK'"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                pnpSnapshot.Add(new PnpEntitySnapshot
                                {
                                    Name = (o["Name"] ?? "").ToString().Trim(),
                                    DeviceId = (o["DeviceID"] ?? "").ToString().Trim(),
                                    PnpClass = (o["PNPClass"] ?? "").ToString().Trim(),
                                    Status = (o["Status"] ?? "").ToString().Trim(),
                                    HardwareIds = o["HardwareID"] as string[]
                                });
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (var o in pnpSnapshot)
            {
                if (!string.Equals(o.Status, "OK", StringComparison.OrdinalIgnoreCase)) continue;
                string name = (o.Name ?? "").Trim();
                string devId = (o.DeviceId ?? "").Trim();
                string cls = (o.PnpClass ?? "").Trim();
                string upId = devId.ToUpperInvariant();
                string[] hwArr = o.HardwareIds;
                string hwJoined = hwArr != null ? string.Join(" ", hwArr) : "";

                if (upId.Contains("VID_17EF&PID_30A9") && !upId.Contains("MI_"))
                {
                    sawLenovo40AY = true;
                    lenovo40AYRev = ExtractRevFirmware(hwJoined);
                    int slash = devId.LastIndexOf('\\');
                    if (slash >= 0 && slash + 1 < devId.Length) lenovo40AYSerial = devId.Substring(slash + 1);
                }
                if (upId.Contains("VID_0BDA&PID_8153") || upId.Contains("VID_0BDA&PID_8156"))
                {
                    sawRealtekGbE = true;
                    rtkGbEId = hwArr != null && hwArr.Length > 0 ? hwArr[0] : devId;
                }
                if (upId.Contains("VID_0B0E&") && !upId.Contains("COL") && !upId.Contains("MI_03"))
                {
                    if (!sawJabra && (upId.Contains("MI_00") || cls.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) || cls.Equals("USB", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawJabra = true;
                        jabraName = (name == "USB Composite Device" || string.IsNullOrEmpty(name)) ? "Jabra USB Audio Adapter" : name;
                        if (upId.Contains("PID_2E51")) jabraName = "Jabra Link 390";
                    }
                }
                if (upId.Contains("VID_046D&PID_C52B") && !upId.Contains("MI_"))
                    sawLogiUnify = true;
                if (upId.Contains("VID_046D&PID_C545") && !upId.Contains("MI_") && !upId.Contains("LAMPARRAY"))
                    sawLogiLightspeed = true;
                if (upId.Contains("USB4_MS_CM"))
                    sawUsb4 = true;

                // Other common dock brands (Dell, HP, CalDigit, Anker, UGREEN, Plugable, DisplayLink)
                if ((upId.Contains("VID_413C&PID_B06") || upId.Contains("VID_03F0&PID_0488") ||
                     upId.Contains("VID_2188&") || upId.Contains("VID_17E9&")) && !upId.Contains("MI_"))
                {
                    string k = upId.Substring(0, Math.Min(21, upId.Length));
                    if (seenPeriphs.Add("DOCK|" + k))
                    {
                        docks.Add(new Dictionary<string, object>
                        {
                            { "name", string.IsNullOrEmpty(name) ? "USB-C / Thunderbolt Dock" : name },
                            { "vendor", upId.Contains("413C") ? "Dell" : (upId.Contains("03F0") ? "HP" : (upId.Contains("2188") ? "CalDigit" : "DisplayLink")) },
                            { "modelCode", "" },
                            { "serial", "" },
                            { "firmwareVersion", ExtractRevFirmware(hwJoined) },
                            { "latestFirmware", "" },
                            { "updateAvailable", false },
                            { "status", "Detected — check vendor dock utility for firmware updates" },
                            { "downloadUrl", upId.Contains("413C") ? "https://www.dell.com/support/" : (upId.Contains("03F0") ? "https://support.hp.com/" : "https://www.synaptics.com/products/displaylink-graphics/downloads") },
                            { "updaterApp", upId.Contains("413C") ? "Dell Command | Update" : "" },
                            { "updaterInstalled", false },
                            { "wingetCmd", "" }
                        });
                    }
                }
            }

            // Fetch driver versions for dock/peripheral components (reuse pre-fetched snapshot when supplied)
            if (signedDriverSnapshot == null)
            {
                signedDriverSnapshot = new List<SignedDriverSnapshot>();
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT DeviceID, DriverVersion, DeviceName FROM Win32_PnPSignedDriver"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                signedDriverSnapshot.Add(new SignedDriverSnapshot
                                {
                                    DeviceId = (o["DeviceID"] ?? "").ToString().Trim(),
                                    DriverVersion = (o["DriverVersion"] ?? "").ToString().Trim(),
                                    DeviceName = (o["DeviceName"] ?? "").ToString().Trim()
                                });
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (var o in signedDriverSnapshot)
            {
                string id = (o.DeviceId ?? "").ToUpperInvariant();
                string dv = (o.DriverVersion ?? "").Trim();
                if (id.Contains("VID_0BDA&PID_8153") || id.Contains("VID_0BDA&PID_8156")) rtkGbEVer = dv;
                if (id.Contains("VID_046D&PID_C545") && !id.Contains("MI_")) logiLightspeedVer = dv;
                if (id.Contains("USB4_MS_CM")) usb4Ver = dv;
            }

            if (sawLenovo40AY)
            {
                var cat = QueryLenovoDockCatalog("40AY", lenovo40AYRev);
                bool hasDockMgr = HasInstalledApp(companionApps, "Lenovo Dock Manager");
                docks.Add(new Dictionary<string, object>
                {
                    { "name", "Lenovo ThinkPad Universal USB-C Dock (40AY)" },
                    { "vendor", "Lenovo" },
                    { "modelCode", "40AY" },
                    { "serial", lenovo40AYSerial },
                    { "firmwareVersion", string.IsNullOrEmpty(lenovo40AYRev) ? "Unknown" : lenovo40AYRev },
                    { "latestFirmware", cat["latestVersion"].ToString() },
                    { "releaseDate", cat["releaseDate"].ToString() },
                    { "updateAvailable", Convert.ToBoolean(cat["updateAvailable"]) },
                    { "status", cat["status"].ToString() },
                    { "downloadUrl", !string.IsNullOrEmpty(cat["downloadUrl"].ToString()) ? cat["downloadUrl"].ToString() : "https://pcsupport.lenovo.com/us/en/solutions/ds548947" },
                    { "sha256", cat["sha256"].ToString() },
                    { "updaterApp", "Lenovo Dock Manager" },
                    { "updaterInstalled", hasDockMgr },
                    { "wingetCmd", "winget install Lenovo.DockManager" }
                });
            }

            if (sawRealtekGbE)
            {
                string rev = ExtractRevFirmware(rtkGbEId);
                peripherals.Add(new Dictionary<string, object>
                {
                    { "category", "Dock Ethernet" },
                    { "name", "Realtek USB GbE Family Controller" },
                    { "version", string.IsNullOrEmpty(rtkGbEVer) ? "Installed" : rtkGbEVer },
                    { "detail", "VID_0BDA&PID_8153" + (string.IsNullOrEmpty(rev) ? "" : " · HW REV " + rev) },
                    { "status", "Active on dock/USB" },
                    { "actionLabel", "Realtek Downloads" },
                    { "actionUrl", "https://www.realtek.com/en/downloads" },
                    { "updaterInstalled", true },
                    { "wingetCmd", "" }
                });
            }

            if (sawJabra)
            {
                bool hasJabra = HasInstalledApp(companionApps, "Jabra Direct");
                peripherals.Add(new Dictionary<string, object>
                {
                    { "category", "Audio Dongle" },
                    { "name", jabraName },
                    { "version", "USB Audio/HID" },
                    { "detail", "VID_0B0E&PID_2E51 · Firmware managed via Jabra Direct" },
                    { "status", hasJabra ? "Jabra Direct installed — check Updates tab" : "Install Jabra Direct for official firmware updates" },
                    { "actionLabel", "Jabra Support" },
                    { "actionUrl", "https://www.jabra.com/supportpages/jabra-direct" },
                    { "updaterInstalled", hasJabra },
                    { "wingetCmd", hasJabra ? "" : "winget install Jabra.Direct" }
                });
            }

            if (sawLogiUnify)
            {
                bool hasOpts = HasInstalledApp(companionApps, "Logi Options");
                peripherals.Add(new Dictionary<string, object>
                {
                    { "category", "Wireless Receiver" },
                    { "name", "Logitech Unifying Receiver" },
                    { "version", "1.10.80.0 / Ext" },
                    { "detail", "VID_046D&PID_C52B · Receiver firmware managed via Logi Options+" },
                    { "status", hasOpts ? "Logi Options+ installed" : "Driver managed via Windows/Logi" },
                    { "actionLabel", "Logitech Support" },
                    { "actionUrl", "https://support.logi.com/" },
                    { "updaterInstalled", hasOpts },
                    { "wingetCmd", hasOpts ? "" : "winget install Logitech.OptionsPlus" }
                });
            }

            if (sawLogiLightspeed)
            {
                bool hasGhub = HasInstalledApp(companionApps, "Logitech G HUB");
                peripherals.Add(new Dictionary<string, object>
                {
                    { "category", "Wireless Receiver" },
                    { "name", "Logitech LIGHTSPEED Receiver" },
                    { "version", string.IsNullOrEmpty(logiLightspeedVer) ? "Installed" : logiLightspeedVer },
                    { "detail", "VID_046D&PID_C545 · Receiver firmware managed via Logitech G HUB" },
                    { "status", hasGhub ? "Logitech G HUB installed" : "Driver current · G HUB optional for FW updates" },
                    { "actionLabel", "Logitech G HUB" },
                    { "actionUrl", "https://www.logitechg.com/innovation/g-hub.html" },
                    { "updaterInstalled", hasGhub },
                    { "wingetCmd", hasGhub ? "" : "winget install Logitech.GHUB" }
                });
            }

            if (sawUsb4)
            {
                peripherals.Add(new Dictionary<string, object>
                {
                    { "category", "USB4 / Thunderbolt" },
                    { "name", "USB4(TM) Host Router (Microsoft)" },
                    { "version", string.IsNullOrEmpty(usb4Ver) ? "Inbox" : usb4Ver },
                    { "detail", "Managed by Windows 11 cumulative updates" },
                    { "status", "Active" },
                    { "actionLabel", "Windows Update" },
                    { "actionUrl", "ms-settings:windowsupdate" },
                    { "updaterInstalled", true },
                    { "wingetCmd", "" }
                });
            }

            // External monitors via root\wmi WmiMonitorID
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT ManufacturerName, ProductCodeID, UserFriendlyName, SerialNumberID, YearOfManufacture FROM WmiMonitorID"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            string mfr = DecodeWmiChars(o["ManufacturerName"]);
                            string prod = DecodeWmiChars(o["ProductCodeID"]);
                            string ufn = DecodeWmiChars(o["UserFriendlyName"]);
                            string ser = DecodeWmiChars(o["SerialNumberID"]);
                            string brand = DecodeMonitorBrand(mfr);
                            // Skip internal panels (already tracked in main driver list)
                            if (mfr.Equals("EDO", StringComparison.OrdinalIgnoreCase) || mfr.Equals("BOE", StringComparison.OrdinalIgnoreCase))
                                continue;
                            bool isLg = mfr.Equals("GSM", StringComparison.OrdinalIgnoreCase);
                            bool hasLgApp = HasInstalledApp(companionApps, "LG OnScreen") || HasInstalledApp(companionApps, "LG Switch");
                            peripherals.Add(new Dictionary<string, object>
                            {
                                { "category", "External Monitor" },
                                { "name", string.IsNullOrEmpty(ufn) ? (brand + " " + prod) : (brand + " " + ufn) },
                                { "version", mfr + prod },
                                { "detail", "Serial: " + ser + (o["YearOfManufacture"] != null ? " · " + o["YearOfManufacture"].ToString() : "") },
                                { "status", isLg ? (hasLgApp ? "LG software installed — connect USB upstream for monitor FW" : "Connect USB upstream + LG OnScreen Control/Switch for monitor FW") : "Connected via dock/HDMI/DP" },
                                { "actionLabel", isLg ? "LG Support" : "Monitor Support" },
                                { "actionUrl", isLg ? "https://www.lg.com/us/support/software-firmware-drivers" : "ms-settings:display" },
                                { "updaterInstalled", !isLg || hasLgApp },
                                { "wingetCmd", "" }
                            });
                        }
                    }
                }
            }
            catch { }

            int fwUpds = docks.Count(d => d.ContainsKey("updateAvailable") && Convert.ToBoolean(d["updateAvailable"]));
            if (docks.Count > 0)
                dockSummary = docks.Count + " dock" + (docks.Count > 1 ? "s" : "") + (fwUpds > 0 ? (" · " + fwUpds + " FW update") : " · FW current") + " · " + peripherals.Count + " device(s)";
            else
                dockSummary = peripherals.Count + " peripheral(s) detected";
        }

        public static List<Dictionary<string, object>> DetectStagedOutrankedDrivers(List<Dictionary<string, object>> activeDrivers)
        {
            var result = new List<Dictionary<string, object>>();
            try
            {
                var psi = new ProcessStartInfo("pnputil.exe", "/enum-drivers")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                string output = "";
                using (var p = Process.Start(psi))
                {
                    var outSb = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (p.WaitForExit(15000)) p.WaitForExit();
                    else { try { p.Kill(); } catch { } }
                    output = outSb.ToString();
                }

                // Map active oem*.inf -> (name, version, date, provider, class, originalName)
                var activeByOem = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in activeDrivers)
                {
                    string inf = d.ContainsKey("infName") ? d["infName"].ToString() : "";
                    if (inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase) && !activeByOem.ContainsKey(inf))
                        activeByOem[inf] = d;
                }

                var blocks = Regex.Split(output, @"(?=Published Name\s*:)");
                var staged = new List<Dictionary<string, string>>();
                foreach (var b in blocks)
                {
                    Match mPub = Regex.Match(b, @"Published Name\s*:\s*(\S+)");
                    Match mOrig = Regex.Match(b, @"Original Name\s*:\s*(\S+)");
                    Match mProv = Regex.Match(b, @"Provider Name\s*:\s*(.+)");
                    Match mCls = Regex.Match(b, @"Class Name\s*:\s*(.+)");
                    Match mVer = Regex.Match(b, @"Driver Version\s*:\s*([0-9/]+)\s+([0-9.]+)");
                    if (!mPub.Success || !mOrig.Success || !mVer.Success) continue;
                    staged.Add(new Dictionary<string, string>
                    {
                        { "pub", mPub.Groups[1].Value.Trim() },
                        { "orig", mOrig.Groups[1].Value.Trim() },
                        { "prov", mProv.Success ? mProv.Groups[1].Value.Trim() : "" },
                        { "cls", mCls.Success ? mCls.Groups[1].Value.Trim() : "" },
                        { "date", mVer.Groups[1].Value.Trim() },
                        { "ver", mVer.Groups[2].Value.Trim() }
                    });
                }

                // Map published oem*.inf -> original name
                var pubToOrig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in staged) pubToOrig[s["pub"]] = s["orig"];

                foreach (var kv in activeByOem)
                {
                    string activePub = kv.Key;
                    string activeOrig;
                    if (!pubToOrig.TryGetValue(activePub, out activeOrig)) continue;
                    string activeVerStr = kv.Value.ContainsKey("version") ? kv.Value["version"].ToString() : "";
                    string activeProv = kv.Value.ContainsKey("provider") ? kv.Value["provider"].ToString() : "";
                    string activeName = kv.Value.ContainsKey("name") ? kv.Value["name"].ToString() : activeOrig;
                    Version activeVer;
                    if (!TryParseVer(activeVerStr, out activeVer)) continue;

                    var bestNewer = staged
                        .Where(s => s["orig"].Equals(activeOrig, StringComparison.OrdinalIgnoreCase) &&
                                    !s["pub"].Equals(activePub, StringComparison.OrdinalIgnoreCase))
                        .Select(s => { Version v; TryParseVer(s["ver"], out v); return new { Item = s, Ver = v }; })
                        .Where(x => x.Ver != null && x.Ver.CompareTo(activeVer) > 0)
                        .OrderByDescending(x => x.Ver)
                        .FirstOrDefault();

                    if (bestNewer != null)
                    {
                        string reason = "Newer driver is staged in Windows DriverStore but outranked by OEM SUBSYS/REV pinning (" + activePub + "). Install official vendor EXE to upgrade.";
                        result.Add(new Dictionary<string, object>
                        {
                            { "deviceName", activeName },
                            { "originalName", activeOrig },
                            { "provider", activeProv },
                            { "activeInf", activePub },
                            { "activeVersion", activeVerStr },
                            { "stagedInf", bestNewer.Item["pub"] },
                            { "stagedVersion", bestNewer.Item["ver"] },
                            { "stagedDate", bestNewer.Item["date"] },
                            { "reason", reason }
                        });
                    }
                }
            }
            catch { }
            return result;
        }

        public static string BuildMarkdownReport(
            Dictionary<string, object> bios,
            List<Dictionary<string, object>> docks,
            List<Dictionary<string, object>> peripherals,
            List<Dictionary<string, object>> catalogUpdates,
            List<Dictionary<string, object>> wuUpdates,
            List<Dictionary<string, object>> stagedOutranked,
            List<Dictionary<string, object>> safetyFiltered,
            List<Dictionary<string, object>> problems,
            List<string> companionApps,
            List<Dictionary<string, object>> vendorLinks,
            string lastScanTime)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# SysDeck — Driver, Dock & Peripheral Audit Report");
            sb.AppendLine();
            sb.AppendLine("- **Machine:** " + Environment.MachineName);
            sb.AppendLine("- **Generated:** " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("- **Last Scan:** " + (string.IsNullOrEmpty(lastScanTime) ? "N/A" : lastScanTime));
            if (bios != null && bios.ContainsKey("system"))
                sb.AppendLine("- **System:** " + bios["system"]);
            if (bios != null && bios.ContainsKey("cpu"))
                sb.AppendLine("- **CPU:** " + bios["cpu"]);
            if (bios != null && bios.ContainsKey("version"))
                sb.AppendLine("- **BIOS:** " + (bios.ContainsKey("manufacturer") ? bios["manufacturer"] + " " : "") + bios["version"] + (bios.ContainsKey("releaseDate") ? " (" + bios["releaseDate"] + ")" : ""));
            sb.AppendLine();

            sb.AppendLine("## Connected Docks");
            if (docks == null || docks.Count == 0)
                sb.AppendLine("_No docking stations detected._");
            else
            {
                sb.AppendLine("| Dock | Current FW | Latest Official FW | Status | Official Link |");
                sb.AppendLine("| --- | --- | --- | --- | --- |");
                foreach (var d in docks)
                {
                    sb.AppendLine("| " + d["name"] + " | " + d["firmwareVersion"] + " | " + d["latestFirmware"] + " | " + d["status"] + " | " + d["downloadUrl"] + " |");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## Connected Peripherals");
            if (peripherals == null || peripherals.Count == 0)
                sb.AppendLine("_No external dock/USB peripherals detected._");
            else
            {
                sb.AppendLine("| Category | Device | Version/ID | Status | Action |");
                sb.AppendLine("| --- | --- | --- | --- | --- |");
                foreach (var p in peripherals)
                {
                    string act = p["wingetCmd"].ToString();
                    if (string.IsNullOrEmpty(act)) act = p["actionUrl"].ToString();
                    sb.AppendLine("| " + p["category"] + " | " + p["name"] + " | " + p["version"] + " | " + p["status"] + " | `" + act + "` |");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## Staged / Outranked DriverStore Packages");
            if (stagedOutranked == null || stagedOutranked.Count == 0)
                sb.AppendLine("_None detected._");
            else
            {
                foreach (var s in stagedOutranked)
                    sb.AppendLine("- **" + s["deviceName"] + "** (`" + s["originalName"] + "`): active `" + s["activeVersion"] + "` (" + s["activeInf"] + ") outranks staged `" + s["stagedVersion"] + "` (" + s["stagedInf"] + ", " + s["stagedDate"] + ") — " + s["reason"]);
            }
            sb.AppendLine();

            sb.AppendLine("## Verified Official Updates (Microsoft Update Catalog)");
            var newerCat = catalogUpdates == null ? new List<Dictionary<string, object>>() : catalogUpdates.Where(x => x.ContainsKey("isNewer") && Convert.ToBoolean(x["isNewer"])).ToList();
            if (newerCat.Count == 0)
                sb.AppendLine("_All scanned Catalog drivers appear current._");
            else
            {
                sb.AppendLine("| Device | Installed | Catalog Latest | Date | Company |");
                sb.AppendLine("| --- | --- | --- | --- | --- |");
                foreach (var c in newerCat)
                    sb.AppendLine("| " + c["deviceName"] + " | " + c["installedVersion"] + " | " + c["catalogVersion"] + " | " + c["catalogDate"] + " | " + c["company"] + " |");
            }
            sb.AppendLine();

            sb.AppendLine("## Windows Update Driver Queue");
            if (wuUpdates == null || wuUpdates.Count == 0)
                sb.AppendLine("_0 pending driver updates in Windows Update._");
            else
            {
                foreach (var w in wuUpdates)
                    sb.AppendLine("- **" + w["title"] + "** (" + w["driverClass"] + ", " + w["date"] + ", " + w["sizeMb"] + " MB)");
            }
            sb.AppendLine();

            sb.AppendLine("## Safety-Filtered Candidates (Beta / Preview / Cross-OEM)");
            if (safetyFiltered == null || safetyFiltered.Count == 0)
                sb.AppendLine("_No unsafe candidates encountered during scan._");
            else
            {
                foreach (var r in safetyFiltered)
                    sb.AppendLine("- **BLOCKED:** " + r["deviceName"] + " — `" + r["title"] + "` (" + r["reason"] + ")");
            }
            sb.AppendLine();

            sb.AppendLine("## Device Manager Flags");
            if (problems == null || problems.Count == 0)
                sb.AppendLine("_No problem devices._");
            else
            {
                foreach (var p in problems)
                    sb.AppendLine("- **" + p["name"] + "** — Code " + p["code"] + ": " + p["meaning"]);
            }
            sb.AppendLine();

            if (companionApps != null && companionApps.Count > 0)
            {
                sb.AppendLine("## Installed Vendor Updater Tools");
                foreach (var a in companionApps) sb.AppendLine("- " + a);
                sb.AppendLine();
            }

            if (vendorLinks != null && vendorLinks.Count > 0)
            {
                sb.AppendLine("## Official Vendor Support Links");
                foreach (var l in vendorLinks) sb.AppendLine("- [" + l["label"] + "](" + l["url"] + ")");
            }

            return sb.ToString();
        }

        private static string Trunc(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(0, max - 3) + "...";
        }
    }
}
