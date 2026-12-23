using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

namespace PulseApp
{
    internal static class Portable
    {
        // ---- Battery Health (Design vs Full Charge mWh + Cycle Count) via powercfg /xml ----
        public static Dictionary<string, object> GetBatteryHealth()
        {
            var ps = SystemInformation.PowerStatus;
            bool hasBattery = (ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown);
            if (!hasBattery)
            {
                return new Dictionary<string, object>
                {
                    { "hasBattery", false },
                    { "status", "No battery detected (Desktop / AC-only)" },
                    { "healthPct", -1 }
                };
            }

            int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
            bool charging = ps.PowerLineStatus == PowerLineStatus.Online;
            int estMins = ps.BatteryLifeRemaining > 0 ? ps.BatteryLifeRemaining / 60 : -1;

            int designMwh = 0, fullMwh = 0, cycles = -1;
            string manufacturer = "", chemistry = "", name = "";
            string tmpXml = Path.Combine(Path.GetTempPath(), "pulse-bat-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                var psi = new ProcessStartInfo("powercfg.exe", "/batteryreport /xml /output \"" + tmpXml + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var p = Process.Start(psi)) { p.WaitForExit(8000); }

                if (File.Exists(tmpXml))
                {
                    var doc = new XmlDocument();
                    doc.Load(tmpXml);
                    var nsm = new XmlNamespaceManager(doc.NameTable);
                    nsm.AddNamespace("b", "http://schemas.microsoft.com/battery/2012");

                    var batNode = doc.SelectSingleNode("//b:Batteries/b:Battery", nsm) ?? doc.SelectSingleNode("//*[local-name()='Battery']");
                    if (batNode != null)
                    {
                        designMwh = ReadXmlInt(batNode, "DesignCapacity");
                        fullMwh = ReadXmlInt(batNode, "FullChargeCapacity");
                        cycles = ReadXmlInt(batNode, "CycleCount", -1);
                        manufacturer = ReadXmlStr(batNode, "Manufacturer");
                        chemistry = ReadXmlStr(batNode, "Chemistry");
                        name = ReadXmlStr(batNode, "Id");
                    }
                }
            }
            catch { }
            finally
            {
                try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
            }

            double healthPct = (designMwh > 0 && fullMwh > 0) ? Math.Min(100.0, Math.Round((double)fullMwh / designMwh * 100.0, 1)) : -1;
            double wearPct = healthPct >= 0 ? Math.Max(0, Math.Round(100.0 - healthPct, 1)) : -1;

            return new Dictionary<string, object>
            {
                { "hasBattery", true },
                { "levelPct", pct },
                { "charging", charging },
                { "estMinutesRemaining", estMins },
                { "designMwh", designMwh },
                { "fullMwh", fullMwh },
                { "healthPct", healthPct },
                { "wearPct", wearPct },
                { "cycles", cycles },
                { "manufacturer", manufacturer },
                { "chemistry", chemistry },
                { "name", name }
            };
        }

        private static int ReadXmlInt(XmlNode parent, string localName, int def = 0)
        {
            var n = parent.SelectSingleNode("*[local-name()='" + localName + "']");
            int v;
            if (n != null && int.TryParse(n.InnerText.Trim(), out v)) return v;
            return def;
        }

        private static string ReadXmlStr(XmlNode parent, string localName)
        {
            var n = parent.SelectSingleNode("*[local-name()='" + localName + "']");
            return n != null ? n.InnerText.Trim() : "";
        }

        // ---- Physical Disks (NVMe / SSD / HDD + Health Status) ----
        public static List<Dictionary<string, object>> GetPhysicalDisks()
        {
            var disks = new List<Dictionary<string, object>>();
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName, MediaType, BusType, HealthStatus, Size, OperationalStatus FROM MSFT_PhysicalDisk"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            ulong sz = o["Size"] != null ? Convert.ToUInt64(o["Size"]) : 0;
                            int media = o["MediaType"] != null ? Convert.ToInt32(o["MediaType"]) : 0;
                            int bus = o["BusType"] != null ? Convert.ToInt32(o["BusType"]) : 0;
                            int health = o["HealthStatus"] != null ? Convert.ToInt32(o["HealthStatus"]) : 0;

                            string mediaStr = media == 4 ? "SSD" : media == 3 ? "HDD" : media == 5 ? "SCM" : "Storage";
                            string busStr = bus == 17 ? "NVMe" : bus == 11 ? "SATA" : bus == 7 ? "USB" : bus == 12 ? "SD" : "Internal";
                            string healthStr = health == 0 ? "Healthy" : health == 1 ? "Warning" : health == 2 ? "Unhealthy" : "Unknown";

                            disks.Add(new Dictionary<string, object>
                            {
                                { "name", (o["FriendlyName"] ?? "Disk").ToString().Trim() },
                                { "type", busStr + " " + mediaStr },
                                { "health", healthStr },
                                { "sizeGb", Math.Round(sz / (1024.0 * 1024.0 * 1024.0), 0) }
                            });
                        }
                    }
                }
            }
            catch
            {
                // Fallback to Win32_DiskDrive
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Model, InterfaceType, Size, Status FROM Win32_DiskDrive"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                ulong sz = o["Size"] != null ? Convert.ToUInt64(o["Size"]) : 0;
                                disks.Add(new Dictionary<string, object>
                                {
                                    { "name", (o["Model"] ?? "Disk").ToString().Trim() },
                                    { "type", (o["InterfaceType"] ?? "Drive").ToString() },
                                    { "health", (o["Status"] ?? "OK").ToString() },
                                    { "sizeGb", Math.Round(sz / (1024.0 * 1024.0 * 1024.0), 0) }
                                });
                            }
                        }
                    }
                }
                catch { }
            }
            return disks;
        }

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

        private static Dictionary<string, ulong> ReadRegistryGpuMemoryMap()
        {
            var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (root == null) return map;
                    foreach (var sub in root.GetSubKeyNames())
                    {
                        if (sub.Length != 4 || !char.IsDigit(sub[0])) continue;
                        try
                        {
                            using (var k = root.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                string desc = (k.GetValue("DriverDesc") ?? "").ToString().Trim();
                                if (string.IsNullOrEmpty(desc)) continue;
                                ulong bytes = 0;
                                object qw = k.GetValue("HardwareInformation.qwMemorySize");
                                if (qw != null)
                                {
                                    if (qw is long) bytes = (ulong)(long)qw;
                                    else if (qw is byte[] && ((byte[])qw).Length >= 8) bytes = BitConverter.ToUInt64((byte[])qw, 0);
                                }
                                if (bytes == 0)
                                {
                                    object m = k.GetValue("HardwareInformation.MemorySize");
                                    if (m is int) bytes = (uint)(int)m;
                                    else if (m is byte[] && ((byte[])m).Length >= 4) bytes = BitConverter.ToUInt32((byte[])m, 0);
                                }
                                if (bytes > 0 && !map.ContainsKey(desc)) map[desc] = bytes;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return map;
        }

        private static bool IsLikelyIntegratedGpu(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("nvidia") || n.Contains("geforce") || n.Contains("rtx ") || n.Contains("gtx ") || n.Contains("quadro") || n.Contains("radeon rx")) return false;
            return n.Contains("intel") || n.Contains("iris") || n.Contains("uhd") || n.Contains("arc(tm) 1") || n.Contains("arc(tm) graphics")
                || n.Contains("adreno") || n.Contains("qualcomm") || n.Contains("radeon(tm) graphics") || n.Contains("vega") || n.Contains("radeon 7") || n.Contains("radeon 8");
        }

        // ---- GPU Telemetry (NVIDIA-SMI when present + 64-bit registry VRAM + WMI for Intel/AMD/Qualcomm) ----
        public static Dictionary<string, object> GetGpuTelemetry()
        {
            var gpus = new List<Dictionary<string, object>>();
            var regVram = ReadRegistryGpuMemoryMap();
            double totalRamMb = 0;
            try
            {
                var mem = new Native.MEMORYSTATUSEX();
                if (Native.GlobalMemoryStatusEx(mem))
                    totalRamMb = mem.ullTotalPhys / (1024.0 * 1024.0);
            }
            catch { }

            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, AdapterRAM, CurrentRefreshRate, CurrentHorizontalResolution, CurrentVerticalResolution FROM Win32_VideoController"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            string gName = (o["Name"] ?? "GPU").ToString().Trim();
                            ulong vram = o["AdapterRAM"] != null ? Convert.ToUInt64(o["AdapterRAM"]) : 0;
                            ulong regBytes;
                            if (regVram.TryGetValue(gName, out regBytes) && regBytes > vram)
                                vram = regBytes;

                            double vramMb = Math.Round(vram / (1024.0 * 1024.0), 0);
                            bool integrated = IsLikelyIntegratedGpu(gName);
                            double sharedMemMb = (integrated && totalRamMb > 0 && !gName.ToLowerInvariant().Contains("virtual"))
                                ? Math.Round(totalRamMb * 0.5, 0)
                                : 0;

                            int w = o["CurrentHorizontalResolution"] != null ? Convert.ToInt32(o["CurrentHorizontalResolution"]) : 0;
                            int h = o["CurrentVerticalResolution"] != null ? Convert.ToInt32(o["CurrentVerticalResolution"]) : 0;
                            int hz = o["CurrentRefreshRate"] != null ? Convert.ToInt32(o["CurrentRefreshRate"]) : 0;
                            gpus.Add(new Dictionary<string, object>
                            {
                                { "name", gName },
                                { "driver", (o["DriverVersion"] ?? "").ToString() },
                                { "vramMb", vramMb },
                                { "sharedMemMb", sharedMemMb },
                                { "isIntegrated", integrated },
                                { "resolution", (w > 0 && h > 0) ? (w + "x" + h + (hz > 0 ? " @ " + hz + "Hz" : "")) : "" }
                            });
                        }
                    }
                }
            }
            catch { }

            // Try nvidia-smi only if present on system (avoids overhead on Intel/AMD/Qualcomm laptops)
            Dictionary<string, object> nvLive = null;
            string nvPath = @"C:\Windows\System32\nvidia-smi.exe";
            if (!File.Exists(nvPath)) nvPath = @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe";
            if (File.Exists(nvPath))
            {
                try
                {
                    var psi = new ProcessStartInfo(nvPath, "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total,power.draw,clocks.gr --format=csv,noheader,nounits")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        string outStr = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(2000);
                        if (p.ExitCode == 0 && !string.IsNullOrWhiteSpace(outStr))
                        {
                            var first = outStr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Split(',');
                            if (first.Length >= 7)
                            {
                                nvLive = new Dictionary<string, object>
                                {
                                    { "name", first[0].Trim() },
                                    { "tempC", first[1].Trim() },
                                    { "utilPct", first[2].Trim() },
                                    { "memUsedMb", first[3].Trim() },
                                    { "memTotalMb", first[4].Trim() },
                                    { "powerW", first[5].Trim() },
                                    { "clockMhz", first[6].Trim() }
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            // Thermal zone WMI check (filter dummy ACPI zones < 18°C)
            var temps = new List<double>();
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            double k = Convert.ToDouble(o["CurrentTemperature"]) / 10.0;
                            double c = Math.Round(k - 273.15, 1);
                            if (c >= 18.0 && c < 125.0) temps.Add(c);
                        }
                    }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "gpus", gpus },
                { "nvidiaLive", nvLive },
                { "thermalZonesC", temps }
            };
        }

        // ---- Wi-Fi Signal & Link Info (locale-resilient parsing) ----
        public static Dictionary<string, object> GetWifiInfo()
        {
            var info = new Dictionary<string, object>
            {
                { "connected", false },
                { "ssid", "Ethernet / Disconnected" },
                { "signalPct", -1 },
                { "radio", "" },
                { "band", "" },
                { "rxMbps", "" },
                { "txMbps", "" }
            };
            try
            {
                var psi = new ProcessStartInfo("netsh.exe", "wlan show interfaces")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int colon = raw.IndexOf(':');
                        if (colon < 0) continue;
                        string k = raw.Substring(0, colon).Trim().ToLowerInvariant();
                        string v = raw.Substring(colon + 1).Trim();
                        if (k == "ssid" && !string.IsNullOrEmpty(v)) { info["ssid"] = v; info["connected"] = true; }
                        else if (k.Contains("signal") || k.Contains("sinyal"))
                        {
                            var m = Regex.Match(v, @"\d+");
                            if (m.Success) info["signalPct"] = int.Parse(m.Value);
                        }
                        else if (k.Contains("radio") || k.Contains("radyo")) info["radio"] = v;
                        else if (k.Contains("band") || k.Contains("bant")) info["band"] = v;
                        else if (k.Contains("receive rate") || k.Contains("alma")) info["rxMbps"] = v;
                        else if (k.Contains("transmit rate") || k.Contains("iletim")) info["txMbps"] = v;
                    }
                }
            }
            catch { }
            return info;
        }

        // ---- Connected Displays / Monitors (native physical resolution via EnumDisplaySettings, avoids DPI virtualization) ----
        public static List<Dictionary<string, object>> GetDisplays()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                int idx = 1;
                foreach (var scr in Screen.AllScreens)
                {
                    int w = scr.Bounds.Width;
                    int h = scr.Bounds.Height;
                    int hz = 0;
                    int bpp = scr.BitsPerPixel;
                    int scalePct = 100;
                    try
                    {
                        var dm = new DEVMODE();
                        dm.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                        if (EnumDisplaySettings(scr.DeviceName, ENUM_CURRENT_SETTINGS, ref dm))
                        {
                            if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
                            {
                                if (w > 0 && dm.dmPelsWidth > w)
                                    scalePct = (int)Math.Round((dm.dmPelsWidth * 100.0) / w);
                                w = (int)dm.dmPelsWidth;
                                h = (int)dm.dmPelsHeight;
                            }
                            hz = (int)dm.dmDisplayFrequency;
                            if (dm.dmBitsPerPel > 0) bpp = (int)dm.dmBitsPerPel;
                        }
                    }
                    catch { }

                    string resStr = w + " × " + h + (hz > 0 ? " @ " + hz + "Hz" : "") + (scalePct != 100 ? " (" + scalePct + "% scale)" : "");
                    list.Add(new Dictionary<string, object>
                    {
                        { "name", "Display " + idx + (scr.Primary ? " (Primary)" : "") },
                        { "resolution", resStr },
                        { "workArea", scr.WorkingArea.Width + " × " + scr.WorkingArea.Height },
                        { "bpp", bpp + "-bit" },
                        { "refreshHz", hz },
                        { "scalePct", scalePct },
                        { "primary", scr.Primary }
                    });
                    idx++;
                }
            }
            catch { }
            return list;
        }

        // ---- Security & Defender Status ----
        public static Dictionary<string, object> GetSecurityStatus()
        {
            bool defenderOn = false;
            bool firewallOn = false;
            string antivirusName = "Windows Defender";

            try
            {
                using (var s = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntivirusProduct"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            antivirusName = (o["displayName"] ?? antivirusName).ToString();
                            uint st = o["productState"] != null ? Convert.ToUInt32(o["productState"]) : 0;
                            // Bit 0x1000 indicates real-time protection enabled
                            if ((st & 0x1000) != 0) defenderOn = true;
                            break;
                        }
                    }
                }
            }
            catch { }

            try
            {
                var psi = new ProcessStartInfo("netsh.exe", "advfirewall show allprofiles state")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd().ToLowerInvariant();
                    p.WaitForExit(3000);
                    if (o.Contains("on") || o.Contains("açık")) firewallOn = true;
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "antivirus", antivirusName },
                { "realtimeOn", defenderOn },
                { "firewallOn", firewallOn },
                { "isAdmin", Controls.IsElevated() }
            };
        }

        // ---- Full Laptop Health Audit + 0-100 Score ----
        public static Dictionary<string, object> GetLaptopHealthAudit()
        {
            var bat = GetBatteryHealth();
            var disks = GetPhysicalDisks();
            var gpu = GetGpuTelemetry();
            var wifi = GetWifiInfo();
            var displays = GetDisplays();
            var sec = GetSecurityStatus();

            var mem = new Native.MEMORYSTATUSEX();
            Native.GlobalMemoryStatusEx(mem);
            double memPct = mem.dwMemoryLoad;

            double minFreePct = 100;
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed || d.TotalSize <= 0) continue;
                    double fp = d.AvailableFreeSpace * 100.0 / d.TotalSize;
                    if (fp < minFreePct) minFreePct = fp;
                }
            }
            catch { }

            var startupList = (List<Dictionary<string, object>>)Controls.GetStartupApps()["items"];
            int enabledStartup = startupList.Count(x => (bool)x["enabled"]);

            // Compute honest 0-100 Health Score with explainable deductions
            int score = 100;
            var checks = new List<Dictionary<string, object>>();

            // Battery check
            if ((bool)bat["hasBattery"])
            {
                double hp = Convert.ToDouble(bat["healthPct"]);
                string hpStr = hp.ToString("0.0", CultureInfo.InvariantCulture);
                if (hp >= 0 && hp < 65) { score -= 18; checks.Add(MakeCheck("Battery Health", "warn", hpStr + "% capacity (consider replacement soon)")); }
                else if (hp >= 0 && hp < 82) { score -= 8; checks.Add(MakeCheck("Battery Health", "info", hpStr + "% of original design capacity")); }
                else checks.Add(MakeCheck("Battery Health", "ok", hp >= 0 ? hpStr + "% capacity — great condition!" : bat["levelPct"] + "% charge"));
            }
            else
            {
                checks.Add(MakeCheck("Power Source", "ok", "AC / Desktop system"));
            }

            // Disk space check
            string freeStr = minFreePct.ToString("0.0", CultureInfo.InvariantCulture);
            if (minFreePct < 10) { score -= 22; checks.Add(MakeCheck("Free Storage", "warn", "Low space (" + freeStr + "% free) — run Disk Radar!")); }
            else if (minFreePct < 20) { score -= 10; checks.Add(MakeCheck("Free Storage", "info", freeStr + "% free on tightest drive")); }
            else checks.Add(MakeCheck("Free Storage", "ok", freeStr + "%+ free space available"));

            // Physical disk SMART health
            bool badDisk = disks.Any(d => d["health"].ToString() != "Healthy" && d["health"].ToString() != "OK" && d["health"].ToString() != "Unknown");
            if (badDisk) { score -= 25; checks.Add(MakeCheck("Drive SMART", "warn", "One or more drives reported a warning!")); }
            else checks.Add(MakeCheck("Drive SMART", "ok", disks.Count + " drive(s) report healthy"));

            // RAM pressure
            if (memPct >= 88) { score -= 15; checks.Add(MakeCheck("Memory Pressure", "warn", memPct + "% RAM used — click Free RAM")); }
            else if (memPct >= 75) { score -= 6; checks.Add(MakeCheck("Memory Pressure", "info", memPct + "% RAM currently in use")); }
            else checks.Add(MakeCheck("Memory Pressure", "ok", memPct + "% RAM used — plenty of headroom"));

            // Startup bloat
            if (enabledStartup >= 8) { score -= 10; checks.Add(MakeCheck("Startup Load", "warn", enabledStartup + " enabled login apps — disable extras")); }
            else if (enabledStartup >= 5) { score -= 4; checks.Add(MakeCheck("Startup Load", "info", enabledStartup + " startup apps enabled")); }
            else checks.Add(MakeCheck("Startup Load", "ok", "Lean boot (" + enabledStartup + " startup apps)"));

            // Security
            if ((bool)sec["realtimeOn"] && (bool)sec["firewallOn"])
                checks.Add(MakeCheck("Security", "ok", sec["antivirus"] + " & Firewall active"));
            else
            {
                if (!(bool)sec["firewallOn"]) { score -= 10; checks.Add(MakeCheck("Firewall", "warn", "Windows Firewall appears off")); }
                if (!(bool)sec["realtimeOn"]) { score -= 10; checks.Add(MakeCheck("Antivirus", "info", "Real-time AV state could not be confirmed")); }
            }

            score = Math.Max(0, Math.Min(100, score));
            return new Dictionary<string, object>
            {
                { "score", score },
                { "grade", score >= 90 ? "A+" : score >= 80 ? "A" : score >= 70 ? "B" : score >= 55 ? "C" : "D" },
                { "checks", checks },
                { "battery", bat },
                { "disks", disks },
                { "gpu", gpu },
                { "wifi", wifi },
                { "displays", displays },
                { "security", sec },
                { "sensors", Sensors.GetLiveSensors() },
                { "enabledStartup", enabledStartup }
            };
        }

        private static Dictionary<string, object> MakeCheck(string title, string status, string detail)
        {
            return new Dictionary<string, object> { { "title", title }, { "status", status }, { "detail", detail } };
        }

        // ---- Network Dev Suite: Traceroute & Local Port Probe ----
        public static Dictionary<string, object> QuickTraceroute(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) host = "1.1.1.1";
            // Restrict characters strictly against command injection
            if (!Regex.IsMatch(host, @"^[a-zA-Z0-9\.\-]+$") || host.Length > 80)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid hostname or IP." } };
            try
            {
                var psi = new ProcessStartInfo("tracert.exe", "-d -h 10 -w 500 " + host)
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string outStr = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(14000);
                    return new Dictionary<string, object> { { "ok", true }, { "host", host }, { "output", outStr.Trim() } };
                }
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
        }

        public static Dictionary<string, object> CheckHttpEndpoint(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return new Dictionary<string, object> { { "ok", false }, { "message", "Enter a URL." } };
            if (!url.StartsWith("http://") && !url.StartsWith("https://")) url = "https://" + url;
            try
            {
                var sw = Stopwatch.StartNew();
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "HEAD";
                req.Timeout = 5000;
                req.AllowAutoRedirect = true;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    sw.Stop();
                    return new Dictionary<string, object>
                    {
                        { "ok", true }, { "url", url }, { "status", (int)resp.StatusCode }, { "statusText", resp.StatusDescription },
                        { "ms", sw.ElapsedMilliseconds }, { "server", resp.Headers["Server"] ?? "" }
                    };
                }
            }
            catch (WebException wex)
            {
                var r = wex.Response as HttpWebResponse;
                if (r != null) return new Dictionary<string, object> { { "ok", true }, { "url", url }, { "status", (int)r.StatusCode }, { "statusText", r.StatusDescription }, { "ms", -1 }, { "server", r.Headers["Server"] ?? "" } };
                return new Dictionary<string, object> { { "ok", false }, { "message", wex.Message } };
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
        }

        public static Dictionary<string, object> GetSavedWifiProfiles()
        {
            var profiles = new List<string>();
            try
            {
                var psi = new ProcessStartInfo("netsh.exe", "wlan show profiles")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    foreach (var line in o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var m = Regex.Match(line, @":\s*(.+)$");
                        if (m.Success && (line.Contains("Profile") || line.Contains("Profil")))
                        {
                            string n = m.Groups[1].Value.Trim();
                            if (!string.IsNullOrEmpty(n) && !profiles.Contains(n)) profiles.Add(n);
                        }
                    }
                }
            }
            catch { }
            return new Dictionary<string, object> { { "profiles", profiles } };
        }

        // ---- Standalone Shareable HTML Laptop Report ----
        public static string BuildHtmlReport()
        {
            var audit = GetLaptopHealthAudit();
            var specs = FunAndPerf.GetHardwareSpecs();
            var bat = (Dictionary<string, object>)audit["battery"];
            var wifi = (Dictionary<string, object>)audit["wifi"];
            var checks = (List<Dictionary<string, object>>)audit["checks"];
            var disks = (List<Dictionary<string, object>>)audit["disks"];
            var gpuObj = (Dictionary<string, object>)audit["gpu"];
            var gpus = (List<Dictionary<string, object>>)gpuObj["gpus"];

            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html><head><meta charset='UTF-8'><title>SysDeck Hardware Report — " + WebUtility.HtmlEncode(Environment.MachineName) + "</title>");
            sb.Append("<style>body{font-family:'Space Grotesk','Segoe UI Variable','Segoe UI',system-ui,sans-serif;background:#f2eee4;background-image:radial-gradient(rgba(21,20,18,0.055) 1px,transparent 1px);background-size:20px 20px;color:#151412;margin:0;padding:34px;}");
            sb.Append(".wrap{max-width:880px;margin:0 auto;}.masthead{background:#151412;color:#f4f1ea;border:1.5px solid #2b2926;border-top:4px solid #ff4d1c;padding:22px 24px;margin-bottom:18px;}");
            sb.Append(".card{background:#f7f4ec;border:1px solid #151412;padding:20px 22px;margin-bottom:16px;}");
            sb.Append("h1{margin:0 0 6px;font-family:'Fraunces',Georgia,serif;font-size:28px;letter-spacing:-0.02em;}h3{margin:0 0 12px;font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:11px;letter-spacing:0.15em;text-transform:uppercase;border-bottom:2px solid #151412;padding-bottom:8px;}");
            sb.Append(".muted{color:#a39e93;font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:11px;letter-spacing:0.06em;text-transform:uppercase;}.score{font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:48px;font-weight:800;color:#ff4d1c;line-height:1;}");
            sb.Append("table{width:100%;border-collapse:collapse;}td,th{text-align:left;padding:9px 10px;border-bottom:1px solid rgba(21,20,18,0.14);font-size:13px;}th{font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:10px;letter-spacing:0.1em;text-transform:uppercase;color:#656056;width:170px;}");
            sb.Append(".ok{color:#059669;font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:11px;font-weight:700;}.warn{color:#dc2626;font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:11px;font-weight:700;}.info{color:#b45309;font-family:'JetBrains Mono','Cascadia Code',Consolas,monospace;font-size:11px;font-weight:700;}</style></head><body><div class='wrap'>");
            sb.Append("<div class='masthead'><div style='display:flex;justify-content:space-between;align-items:center;gap:20px;flex-wrap:wrap;'><div><div class='muted' style='color:#ff4d1c;margin-bottom:6px;'>SYSDECK // HARDWARE AUDIT REPORT</div><h1>" + WebUtility.HtmlEncode(specs["model"].ToString()) + "</h1>");
            sb.Append("<div class='muted'>HOST: " + WebUtility.HtmlEncode(Environment.MachineName) + " · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "</div></div>");
            sb.Append("<div style='text-align:right;'><div class='score'>" + audit["score"] + "/100</div><div class='muted' style='margin-top:4px;'>GRADE: " + audit["grade"] + "</div></div></div></div>");
            sb.Append("<div class='card'><h3>Hardware</h3><table>");
            sb.Append("<tr><th>RAM</th><td>" + WebUtility.HtmlEncode(specs["ramDetail"].ToString()) + "</td></tr>");
            sb.Append("<tr><th>CPU Cores</th><td>" + Environment.ProcessorCount + " logical cores</td></tr>");
            sb.Append("<tr><th>Motherboard</th><td>" + WebUtility.HtmlEncode(specs["board"].ToString()) + "</td></tr>");
            sb.Append("<tr><th>GPUs</th><td>" + WebUtility.HtmlEncode(string.Join(" / ", gpus.Select(g => g["name"].ToString()).ToArray())) + "</td></tr>");
            sb.Append("<tr><th>Storage</th><td>" + WebUtility.HtmlEncode(string.Join(" · ", disks.Select(d => d["name"] + " (" + d["sizeGb"] + "GB " + d["type"] + ", " + d["health"] + ")").ToArray())) + "</td></tr>");
            sb.Append("<tr><th>Wi-Fi</th><td>" + WebUtility.HtmlEncode(wifi["ssid"].ToString()) + " (" + wifi["signalPct"] + "% signal)</td></tr>");
            if ((bool)bat["hasBattery"])
                sb.Append("<tr><th>Battery Health</th><td>" + bat["healthPct"] + "% (" + bat["fullMwh"] + " / " + bat["designMwh"] + " mWh, Cycles: " + bat["cycles"] + ")</td></tr>");
            sb.Append("</table></div>");
            sb.Append("<div class='card'><h3>Health Audit Checks</h3><table>");
            foreach (var c in checks)
                sb.Append("<tr><th>" + WebUtility.HtmlEncode(c["title"].ToString()) + "</th><td class='" + c["status"] + "'>" + c["status"].ToString().ToUpperInvariant() + "</td><td>" + WebUtility.HtmlEncode(c["detail"].ToString()) + "</td></tr>");
            sb.Append("</table></div></div></body></html>");
            return sb.ToString();
        }
    }
}
