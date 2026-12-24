using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace PulseApp
{
    internal static class Sensors
    {
        private static readonly object _lock = new object();
        private static DateTime _lastPoll = DateTime.MinValue;
        private static Dictionary<string, object> _cached = null;
        private static bool _pollInProgress = false;

        // Negative-cache / backoff timestamps for missing or slow WMI providers
        private static DateTime _nextBatteryRetryUtc = DateTime.MinValue;
        private static DateTime _nextThermalZoneInfoRetryUtc = DateTime.MinValue;
        private static DateTime _nextMsAcpiRetryUtc = DateTime.MinValue;
        private static DateTime _nextLhmRetryUtc = DateTime.MinValue;
        private static DateTime _nextOhmRetryUtc = DateTime.MinValue;
        private static DateTime _nextStorageRelRetryUtc = DateTime.MinValue;
        private static List<Dictionary<string, object>> _cachedSsdTemps = new List<Dictionary<string, object>>();
        private static readonly Dictionary<string, DateTime> _nextPowerMeterRetryUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _nextEnergyMeterFallbackRetryUtc = DateTime.MinValue;
        private static DateTime _lastSlowSamplerUtc = DateTime.MinValue;
        private static DateTime _nextEmiRetryUtc = DateTime.MinValue;

        // ---- Background non-blocking telemetry sampler (GPU, Disk, Brightness) ----
        private static readonly object _telLock = new object();
        private static bool _samplerStarted = false;
        private static double _cachedGpuPct = 0;
        private static bool _hasGpu = false;
        private static Dictionary<int, double> _gpuByPid = new Dictionary<int, double>();
        private static double _cachedDiskMBps = 0;
        private static int _cachedBrightness = -1;
        private static bool _hasBrightness = false;
        private static bool _audioAvailable = false;
        private static int _audioVol = 0;
        private static bool _audioMuted = false;
        private static double _audioPeak = 0.0;
        private static bool _cameraActive = false;
        private static bool _micActive = false;
        private static string _cameraApp = "";
        private static string _micApp = "";
        private static DateTime _lastFastCpuTime = DateTime.MinValue;
        private static ulong _lastIdle = 0, _lastKernel = 0, _lastUser = 0;
        private static double _lastCpuPct = 0;

        // ---- Windows Energy Metering Interface (EMI) state ----
        private static readonly object _emiLock = new object();
        private static DateTime _lastEmiPoll = DateTime.MinValue;
        private static List<EmiDeviceState> _emiDevices = null;
        private static DateTime _lastEmiEnum = DateTime.MinValue;
        private static EmiSnapshot _cachedEmi = new EmiSnapshot();

        private class EmiChannelInfo
        {
            public int Unit;
            public string Name;
            public bool HasPrev;
            public bool HasReadOnce;
            public bool EverNonZeroEnergy;
            public ulong PrevEnergy;
            public ulong PrevTime;
            public double LastWatts;
            public bool HasWatts;
        }

        private class EmiDeviceState
        {
            public string Path;
            public string ShortName;
            public string HardwareLabel;
            public int Version;
            public List<EmiChannelInfo> Channels = new List<EmiChannelInfo>();
            public bool AccessDenied;
            public string Error;
        }

        private class EmiRailReading
        {
            public string Name;
            public string Category;
            public string Color;
            public double Watts;
        }

        private class EmiSnapshot
        {
            public bool Found;
            public string Status = "unavailable"; // ok | calibrating | access_denied | no_data | unavailable
            public int DeviceCount;
            public string Detail = "No EMI device registered.";
            public List<EmiRailReading> Rails = new List<EmiRailReading>();
            public List<string> UnsupportedRails = new List<string>();
        }

        // ---- Win32 SetupAPI / EMI P/Invoke ----
        private static readonly Guid GUID_DEVINTERFACE_EMI = new Guid("45BD8344-7ED6-49CF-A440-C276C933B053");
        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const int ERROR_ACCESS_DENIED = 5;

        // CTL_CODE(FILE_DEVICE_UNKNOWN=0x22, fn, METHOD_BUFFERED=0, FILE_READ_ACCESS=1)
        private const uint IOCTL_EMI_GET_VERSION = 0x00224000u;
        private const uint IOCTL_EMI_GET_METADATA_SIZE = 0x00224004u;
        private const uint IOCTL_EMI_GET_METADATA = 0x00224008u;
        private const uint IOCTL_EMI_GET_MEASUREMENT = 0x0022400Cu;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint ioControlCode, IntPtr inBuffer, uint inBufferSize, byte[] outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

        public static Dictionary<string, object> GetLiveSensors()
        {
            return GetLiveSensors(-1.0, 0.0);
        }

        public static Dictionary<string, object> GetLiveSensors(double cpuPctHint, double netTotalBps)
        {
            EnsureBackgroundSampler();

            lock (_lock)
            {
                if (_cached != null && (DateTime.UtcNow - _lastPoll).TotalMilliseconds < 1800)
                    return _cached;

                if (_pollInProgress)
                {
                    Monitor.Wait(_lock, 2500);
                    if (_cached != null) return _cached;
                }
                _pollInProgress = true;
            }

            try
            {
                return PollLiveSensorsCore(cpuPctHint, netTotalBps);
            }
            finally
            {
                lock (_lock)
                {
                    _pollInProgress = false;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        private static Dictionary<string, object> PollLiveSensorsCore(double cpuPctHint, double netTotalBps)
        {
            DateTime utcNow = DateTime.UtcNow;

            // 1. Live Battery Wattage, Voltage, Current, Remaining Wh (root\WMI: BatteryStatus)
            bool hasPower = false;
            bool powerOnline = false, charging = false, discharging = false;
            double watts = 0, chargeW = 0, dischargeW = 0, volts = 0, amps = 0, remWh = 0;
            int estRuntimeMin = -1;
            string powerState = "AC / Desktop";
            if (utcNow >= _nextBatteryRetryUtc)
            {
                try
                {
                    using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity, Voltage FROM BatteryStatus"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                hasPower = true;
                                powerOnline = o["PowerOnline"] != null && Convert.ToBoolean(o["PowerOnline"]);
                                charging = o["Charging"] != null && Convert.ToBoolean(o["Charging"]);
                                discharging = o["Discharging"] != null && Convert.ToBoolean(o["Discharging"]);
                                uint cr = o["ChargeRate"] != null ? Convert.ToUInt32(o["ChargeRate"]) : 0;
                                uint dr = o["DischargeRate"] != null ? Convert.ToUInt32(o["DischargeRate"]) : 0;
                                uint rc = o["RemainingCapacity"] != null ? Convert.ToUInt32(o["RemainingCapacity"]) : 0;
                                uint v = o["Voltage"] != null ? Convert.ToUInt32(o["Voltage"]) : 0;

                                // Guard against ACPI 0xFFFFFFFF ("unknown") sentinel values on x86/ARM laptops
                                if (cr == uint.MaxValue || cr > 500000u) cr = 0;
                                if (dr == uint.MaxValue || dr > 500000u) dr = 0;
                                if (rc == uint.MaxValue || rc > 500000u) rc = 0;
                                if (v == uint.MaxValue || v > 60000u) v = 0;

                                chargeW += cr / 1000.0;
                                dischargeW += dr / 1000.0;
                                remWh += rc / 1000.0;
                                if (v > 0 && volts == 0) volts = v / 1000.0;
                            }
                        }
                    }
                    if (hasPower)
                    {
                        if (charging && chargeW > 0.05) { watts = chargeW; powerState = "Charging"; }
                        else if (discharging && dischargeW > 0.05) { watts = dischargeW; powerState = "Discharging"; }
                        else if (powerOnline) { watts = chargeW; powerState = "Plugged In"; }
                        else { watts = dischargeW; powerState = "On Battery"; }

                        if (volts > 0.5 && watts > 0) amps = Math.Round(watts / volts, 2);
                        if (discharging && dischargeW > 0.2 && remWh > 0) estRuntimeMin = (int)Math.Round(remWh / dischargeW * 60.0);
                    }
                    else
                    {
                        _nextBatteryRetryUtc = utcNow.AddSeconds(30);
                    }
                }
                catch
                {
                    _nextBatteryRetryUtc = utcNow.AddSeconds(30);
                }
            }

            // 2. High-Precision Thermal Zones (non-Admin! Works across Intel/AMD/Qualcomm laptops)
            var zones = new List<Dictionary<string, object>>();
            double maxTempC = -1, avgTempC = -1, minTempC = -1;
            int throttledZones = 0;
            if (utcNow >= _nextThermalZoneInfoRetryUtc)
            {
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Name, Temperature, HighPrecisionTemperature, ThrottleReasons FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string rawName = (o["Name"] ?? "").ToString().Trim();
                                double hp = o["HighPrecisionTemperature"] != null ? Convert.ToDouble(o["HighPrecisionTemperature"]) : 0;
                                double coarse = o["Temperature"] != null ? Convert.ToDouble(o["Temperature"]) : 0;
                                uint throttle = o["ThrottleReasons"] != null ? Convert.ToUInt32(o["ThrottleReasons"]) : 0;

                                double c = 0;
                                if (hp > 2000) c = (hp / 10.0) - 273.15;
                                else if (coarse > 200) c = coarse - 273.15;
                                else continue;

                                // Filter out dummy/placeholder ACPI zones (e.g. static ~10.1°C on Intel Core Ultra)
                                if (c < 18.0 || c > 125.0) continue;
                                c = Math.Round(c, 1);
                                if (throttle > 0) throttledZones++;

                                string shortName = rawName.Replace(@"\_SB.", "").Replace(@"\SB.", "");
                                zones.Add(new Dictionary<string, object>
                                {
                                    { "name", shortName },
                                    { "rawName", rawName },
                                    { "tempC", c },
                                    { "throttle", throttle }
                                });
                            }
                        }
                    }
                    if (zones.Count > 0)
                    {
                        zones = zones.OrderByDescending(z => Convert.ToDouble(z["tempC"])).ToList();
                        maxTempC = Convert.ToDouble(zones.First()["tempC"]);
                        minTempC = Convert.ToDouble(zones.Last()["tempC"]);
                        avgTempC = Math.Round(zones.Average(z => Convert.ToDouble(z["tempC"])), 1);
                    }
                    else
                    {
                        _nextThermalZoneInfoRetryUtc = utcNow.AddSeconds(30);
                    }
                }
                catch
                {
                    _nextThermalZoneInfoRetryUtc = utcNow.AddSeconds(30);
                }
            }

            string tempSource = zones.Count > 0 ? "ACPI Thermal Zones" : "unavailable";
            var fans = new List<Dictionary<string, object>>();
            double cpuClockMhz = 0, gpuClockMhz = 0;

            // 2a. Built-in self-contained hardware sensor bridge (in-process inside SysDeck.exe — zero external apps!)
            HardwareBridge.HardwareSnapshot hwSnap = null;
            try
            {
                hwSnap = HardwareBridge.Poll();
                if (hwSnap != null && hwSnap.Available)
                {
                    cpuClockMhz = hwSnap.CpuClockMhz;
                    gpuClockMhz = hwSnap.GpuClockMhz;
                    if (hwSnap.Temps.Count > 0)
                    {
                        zones = hwSnap.Temps;
                        tempSource = "Built-in Hardware Sensors";
                    }
                    if (hwSnap.Fans.Count > 0)
                        fans = hwSnap.Fans;
                }
            }
            catch { }

            // 2b. MSAcpi_ThermalZoneTemperature fallback (works when elevated on OEMs with real ACPI zones)
            if (zones.Count == 0 && utcNow >= _nextMsAcpiRetryUtc)
            {
                try
                {
                    using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                double raw = o["CurrentTemperature"] != null ? Convert.ToDouble(o["CurrentTemperature"]) : 0;
                                double c = Math.Round((raw / 10.0) - 273.15, 1);
                                if (c < 18.0 || c > 125.0) continue;
                                string inst = (o["InstanceName"] ?? "ACPI").ToString();
                                zones.Add(new Dictionary<string, object>
                                {
                                    { "name", inst.Replace(@"ACPI\ThermalZone\", "") },
                                    { "rawName", inst },
                                    { "tempC", c },
                                    { "throttle", 0 }
                                });
                            }
                        }
                    }
                    if (zones.Count > 0) tempSource = "MSAcpi Thermal Zones";
                    else _nextMsAcpiRetryUtc = utcNow.AddSeconds(60);
                }
                catch
                {
                    _nextMsAcpiRetryUtc = utcNow.AddSeconds(60);
                }
            }

            // 2c. LibreHardwareMonitor / OpenHardwareMonitor WMI bridge (negative-cached 60s when missing)
            string[] hwNamespaces = new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" };
            for (int nIdx = 0; nIdx < hwNamespaces.Length; nIdx++)
            {
                string ns = hwNamespaces[nIdx];
                DateTime nextRetry = nIdx == 0 ? _nextLhmRetryUtc : _nextOhmRetryUtc;
                if (utcNow < nextRetry) continue;

                bool foundInNs = false;
                try
                {
                    using (var s = new ManagementObjectSearcher(ns, "SELECT Name, SensorType, Value, Parent FROM Sensor WHERE SensorType = 'Temperature' OR SensorType = 'Fan'"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string sType = (o["SensorType"] ?? "").ToString();
                                string sName = (o["Name"] ?? "").ToString().Trim();
                                double val = o["Value"] != null ? Convert.ToDouble(o["Value"]) : 0;
                                if (double.IsNaN(val) || double.IsInfinity(val)) continue;
                                foundInNs = true;

                                if (sType == "Temperature")
                                {
                                    if (val < 18.0 || val > 125.0) continue;
                                    // Skip noisy individual duplicate "Core Distance to TjMax" readings
                                    if (sName.IndexOf("Distance to TjMax", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                                    zones.Add(new Dictionary<string, object>
                                    {
                                        { "name", sName },
                                        { "rawName", (o["Parent"] ?? "") + "/" + sName },
                                        { "tempC", Math.Round(val, 1) },
                                        { "throttle", 0 }
                                    });
                                }
                                else if (sType == "Fan" && val >= 0 && val < 15000)
                                {
                                    fans.Add(new Dictionary<string, object>
                                    {
                                        { "name", sName },
                                        { "rpm", Math.Round(val, 0) }
                                    });
                                }
                            }
                        }
                    }
                }
                catch { }
                if (!foundInNs)
                {
                    if (nIdx == 0) _nextLhmRetryUtc = utcNow.AddSeconds(60);
                    else _nextOhmRetryUtc = utcNow.AddSeconds(60);
                }
                else if (zones.Count > 0)
                {
                    tempSource = ns.Contains("Libre") ? "LibreHardwareMonitor" : "OpenHardwareMonitor";
                    break;
                }
            }

            if (zones.Count > 0)
            {
                zones = zones.OrderByDescending(z => Convert.ToDouble(z["tempC"])).ToList();
                maxTempC = Convert.ToDouble(zones.First()["tempC"]);
                minTempC = Convert.ToDouble(zones.Last()["tempC"]);
                avgTempC = Math.Round(zones.Average(z => Convert.ToDouble(z["tempC"])), 1);
            }

            // 3. NVMe / SSD Temperature & Wear (skip when non-Admin; cache 30s when elevated)
            var ssdTemps = _cachedSsdTemps;
            if (Controls.IsElevated() && utcNow >= _nextStorageRelRetryUtc)
            {
                var freshSsd = new List<Dictionary<string, object>>();
                try
                {
                    using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, Temperature, TemperatureMax, Wear, PowerOnHours FROM MSFT_StorageReliabilityCounter"))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                int t = o["Temperature"] != null ? Convert.ToInt32(o["Temperature"]) : 0;
                                if (t <= 0 || t > 120) continue;
                                freshSsd.Add(new Dictionary<string, object>
                                {
                                    { "deviceId", (o["DeviceId"] ?? "0").ToString() },
                                    { "tempC", t },
                                    { "maxC", o["TemperatureMax"] != null ? Convert.ToInt32(o["TemperatureMax"]) : 0 },
                                    { "wearPct", o["Wear"] != null ? Convert.ToInt32(o["Wear"]) : -1 },
                                    { "powerOnHours", o["PowerOnHours"] != null ? Convert.ToInt32(o["PowerOnHours"]) : -1 }
                                });
                            }
                        }
                    }
                    _cachedSsdTemps = freshSsd;
                    ssdTemps = freshSsd;
                    _nextStorageRelRetryUtc = utcNow.AddSeconds(30);
                }
                catch
                {
                    _nextStorageRelRetryUtc = utcNow.AddSeconds(60);
                }
            }

            // 4. Real PowerMeter counter (negative-cache missing classes 60s)
            double sysPowerMeterW = -1;
            foreach (string pmClass in new[] { "Win32_PerfFormattedData_PowerMeterCounter_PowerMeter", "Win32_PerfFormattedData_Counters_PowerMeter" })
            {
                DateTime retryAt;
                if (_nextPowerMeterRetryUtc.TryGetValue(pmClass, out retryAt) && utcNow < retryAt) continue;
                bool anyValid = false;
                try
                {
                    using (var s = new ManagementObjectSearcher("SELECT Name, Power FROM " + pmClass))
                    using (var col = s.Get())
                    {
                        foreach (ManagementObject o in col)
                        {
                            using (o)
                            {
                                string nm = (o["Name"] ?? "").ToString();
                                if (nm.Equals("_Total", StringComparison.OrdinalIgnoreCase)) continue;
                                double mw = o["Power"] != null ? Convert.ToDouble(o["Power"]) : 0;
                                if (mw > 0 && mw < 500000) { sysPowerMeterW = Math.Round(mw / 1000.0, 2); anyValid = true; break; }
                            }
                        }
                    }
                }
                catch { }
                if (!anyValid) _nextPowerMeterRetryUtc[pmClass] = utcNow.AddSeconds(60);
                if (sysPowerMeterW > 0) break;
            }

            // 5. Hybrid live component power breakdown (EMI hardware rails -> EnergyMeter WMI -> battery-anchored/model estimate)
            double cpuPct = cpuPctHint >= 0 ? Math.Max(0, Math.Min(100, cpuPctHint)) : SampleFastCpuPercent();
            double netMbps = netTotalBps > 0 ? (netTotalBps * 8.0) / 1000000.0 : 0.0;
            double gpuPct;
            bool hasGpu;
            double diskMBps;
            int brightnessPct;
            bool hasBrightness;
            bool audioAvail, audioMuted, camActive, micActive;
            int audioVol;
            double audioPeak;
            string camApp, micApp;
            lock (_telLock)
            {
                gpuPct = _cachedGpuPct;
                hasGpu = _hasGpu;
                diskMBps = _cachedDiskMBps;
                brightnessPct = _cachedBrightness;
                hasBrightness = _hasBrightness;
                audioAvail = _audioAvailable;
                audioVol = _audioVol;
                audioMuted = _audioMuted;
                audioPeak = _audioPeak;
                camActive = _cameraActive;
                micActive = _micActive;
                camApp = _cameraApp;
                micApp = _micApp;
            }

            double memPct = 0.0;
            double memTotalGb = 16.0;
            try
            {
                var mem = new Native.MEMORYSTATUSEX();
                if (Native.GlobalMemoryStatusEx(mem) && mem.ullTotalPhys > 0)
                {
                    memTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    memPct = Math.Max(0.0, Math.Min(100.0, ((double)(mem.ullTotalPhys - mem.ullAvailPhys) / mem.ullTotalPhys) * 100.0));
                }
            }
            catch { }

            int refreshHz = 60;
            bool isHighRefresh = false;
            try
            {
                var disp = PowerLab.GetDisplayInfo();
                if (disp != null && disp.ContainsKey("available") && Convert.ToBoolean(disp["available"]))
                {
                    refreshHz = Convert.ToInt32(disp["refreshHz"]);
                    isHighRefresh = disp.ContainsKey("isHighRefresh") && Convert.ToBoolean(disp["isHighRefresh"]);
                }
            }
            catch { }

            double fanRpmTotal = 0.0;
            double maxFanRpm = 0.0;
            foreach (var fn in fans)
            {
                try
                {
                    double rpm = Convert.ToDouble(fn["rpm"]);
                    if (rpm > 0)
                    {
                        fanRpmTotal += rpm;
                        if (rpm > maxFanRpm) maxFanRpm = rpm;
                    }
                }
                catch { }
            }

            var emi = PollEmiSnapshot();
            if (emi.Status != "ok" || emi.Rails.Count == 0)
            {
                var wmiEmi = PollEnergyMeterFallback();
                if (wmiEmi != null && wmiEmi.Rails.Count > 0) emi = wmiEmi;
            }
            if ((emi.Status != "ok" || emi.Rails.Count == 0) && hwSnap != null && hwSnap.Available)
            {
                var lhmEmi = BuildLhmPowerSnapshot(hwSnap);
                if (lhmEmi != null && lhmEmi.Rails.Count > 0) emi = lhmEmi;
            }
            var breakdown = BuildPowerBreakdown(
                emi, hasPower, discharging, dischargeW, sysPowerMeterW,
                cpuPct, gpuPct, hasGpu, brightnessPct, hasBrightness, diskMBps, netMbps,
                audioAvail, audioVol, audioMuted, audioPeak, camActive, micActive, camApp, micApp,
                memPct, memTotalGb, refreshHz, isHighRefresh, fanRpmTotal, maxFanRpm);

            string bdMode = breakdown.ContainsKey("mode") && breakdown["mode"] != null ? breakdown["mode"].ToString() : "estimated_ac";
            double bdTotalW = breakdown.ContainsKey("totalW") ? Convert.ToDouble(breakdown["totalW"], CultureInfo.InvariantCulture) : 0.0;
            double bdMeasuredW = breakdown.ContainsKey("measuredW") ? Convert.ToDouble(breakdown["measuredW"], CultureInfo.InvariantCulture) : 0.0;

            double systemWatts;
            bool systemWattsMeasured;
            string powerModeLabel;
            if (hasPower && discharging && dischargeW > 0.05)
            {
                systemWatts = dischargeW;
                systemWattsMeasured = true;
                powerModeLabel = "DISCHARGING";
            }
            else if (sysPowerMeterW > 0.05)
            {
                systemWatts = sysPowerMeterW;
                systemWattsMeasured = true;
                powerModeLabel = "POWER METER";
            }
            else
            {
                systemWatts = bdTotalW;
                systemWattsMeasured = (bdMode == "measured");
                if (charging && chargeW > 0.05) powerModeLabel = "CHARGING";
                else if (bdMode == "hybrid") powerModeLabel = "AC · EMI+EST";
                else if (bdMode == "measured") powerModeLabel = "AC · EMI";
                else if (bdMode == "calibrating") powerModeLabel = "CALIBRATING";
                else powerModeLabel = "AC · EST";
            }

            var payload = new Dictionary<string, object>
            {
                { "hasPower", hasPower },
                { "powerState", powerState },
                { "powerModeLabel", powerModeLabel },
                { "powerOnline", powerOnline },
                { "charging", charging },
                { "discharging", discharging },
                { "watts", Math.Round(watts, 2) },
                { "batteryWatts", Math.Round(watts, 2) },
                { "systemWatts", Math.Round(systemWatts, 2) },
                { "systemWattsMeasured", systemWattsMeasured },
                { "measuredWatts", Math.Round(bdMeasuredW, 2) },
                { "chargeW", Math.Round(chargeW, 2) },
                { "dischargeW", Math.Round(dischargeW, 2) },
                { "volts", Math.Round(volts, 2) },
                { "amps", amps },
                { "remainingWh", Math.Round(remWh, 1) },
                { "estRuntimeMin", estRuntimeMin },
                { "sysPowerMeterW", sysPowerMeterW },
                { "hasTemps", zones.Count > 0 || ssdTemps.Count > 0 },
                { "tempSource", tempSource },
                { "cpuClockMhz", cpuClockMhz },
                { "gpuClockMhz", gpuClockMhz },
                { "needsAdminForTemps", (zones.Count == 0 && ssdTemps.Count == 0 && !Controls.IsElevated()) },
                { "maxTempC", maxTempC },
                { "avgTempC", avgTempC },
                { "minTempC", minTempC },
                { "throttledZones", throttledZones },
                { "zoneCount", zones.Count },
                { "zones", zones.Take(20).ToList() },
                { "fans", fans.Take(10).ToList() },
                { "ssdTemps", ssdTemps },
                { "powerBreakdown", breakdown }
            };

            lock (_lock)
            {
                _cached = payload;
                _lastPoll = DateTime.UtcNow;
            }
            return payload;
        }

        // ---- Background telemetry sampler (avoids slow WMI GPU/Disk calls on /api/metrics) ----
        private static void EnsureBackgroundSampler()
        {
            lock (_telLock)
            {
                if (_samplerStarted) return;
                _samplerStarted = true;
            }

            var t = new Thread(() =>
            {
                while (Program.IsRunning)
                {
                    try
                    {
                        bool foundGpu;
                        Dictionary<int, double> byPid;
                        double gpuPct = SampleGpuUtilization(out foundGpu, out byPid);
                        double diskMBps = SampleDiskMBps();

                        bool aAvail = false, aMuted = false;
                        int aVol = 0;
                        double aPeak = 0.0;
                        try
                        {
                            var aDict = Controls.GetAudioTelemetry();
                            if (aDict != null && aDict.ContainsKey("available") && (bool)aDict["available"])
                            {
                                aAvail = true;
                                aVol = Convert.ToInt32(aDict["volume"]);
                                aMuted = Convert.ToBoolean(aDict["muted"]);
                                aPeak = Convert.ToDouble(aDict["peak"]);
                            }
                        }
                        catch { }

                        bool doSlow = (DateTime.UtcNow - _lastSlowSamplerUtc).TotalSeconds >= 8.0;
                        int bri = -1;
                        bool hasBri = false;
                        bool cActive = false, mActive = false;
                        string cApp = "", mApp = "";
                        if (doSlow)
                        {
                            _lastSlowSamplerUtc = DateTime.UtcNow;
                            try
                            {
                                var bDict = Controls.GetBrightness();
                                if (bDict != null && bDict.ContainsKey("available") && (bool)bDict["available"])
                                {
                                    hasBri = true;
                                    bri = Convert.ToInt32(bDict["brightness"]);
                                }
                            }
                            catch { }
                            cActive = IsCapabilityActive("webcam", out cApp);
                            mActive = IsCapabilityActive("microphone", out mApp);
                        }

                        lock (_telLock)
                        {
                            _cachedGpuPct = gpuPct;
                            _hasGpu = foundGpu;
                            _gpuByPid = byPid;
                            _cachedDiskMBps = diskMBps;
                            _audioAvailable = aAvail;
                            _audioVol = aVol;
                            _audioMuted = aMuted;
                            _audioPeak = aPeak;
                            if (doSlow)
                            {
                                _cachedBrightness = bri;
                                _hasBrightness = hasBri;
                                _cameraActive = cActive;
                                _micActive = mActive;
                                _cameraApp = cApp;
                                _micApp = mApp;
                            }
                        }
                    }
                    catch { }

                    Thread.Sleep(2200);
                }
            });
            t.IsBackground = true;
            t.Name = "PulseTelemetrySampler";
            t.Start();
        }

        private static double SampleFastCpuPercent()
        {
            try
            {
                Native.FILETIME idle, kernel, user;
                if (!Native.GetSystemTimes(out idle, out kernel, out user)) return _lastCpuPct;
                ulong i = idle.ToUInt64(), k = kernel.ToUInt64(), u = user.ToUInt64();
                DateTime now = DateTime.UtcNow;
                if (_lastFastCpuTime != DateTime.MinValue && (now - _lastFastCpuTime).TotalMilliseconds >= 200)
                {
                    ulong di = i >= _lastIdle ? i - _lastIdle : 0;
                    ulong dk = k >= _lastKernel ? k - _lastKernel : 0;
                    ulong du = u >= _lastUser ? u - _lastUser : 0;
                    ulong total = dk + du;
                    if (total > 0)
                    {
                        double busy = total > di ? (double)(total - di) : 0.0;
                        _lastCpuPct = Math.Round(Math.Max(0, Math.Min(100, (busy / total) * 100.0)), 1);
                    }
                }
                _lastIdle = i; _lastKernel = k; _lastUser = u; _lastFastCpuTime = now;
            }
            catch { }
            return _lastCpuPct;
        }

        public static Dictionary<int, double> GetGpuByPidSnapshot()
        {
            lock (_telLock)
            {
                return new Dictionary<int, double>(_gpuByPid);
            }
        }

        public static void GetActiveCameraMicApps(out bool camActive, out string camApp, out bool micActive, out string micApp)
        {
            lock (_telLock)
            {
                camActive = _cameraActive;
                camApp = _cameraApp;
                micActive = _micActive;
                micApp = _micApp;
            }
        }

        private static double SampleGpuUtilization(out bool found, out Dictionary<int, double> byPid)
        {
            found = false;
            byPid = new Dictionary<int, double>();
            var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE UtilizationPercentage > 0"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            found = true;
                            string name = (o["Name"] ?? "").ToString();
                            double util = o["UtilizationPercentage"] != null ? Convert.ToDouble(o["UtilizationPercentage"]) : 0;
                            if (util <= 0) continue;

                            string eng = "other";
                            string luid = "gpu0";
                            int lIdx = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                            if (lIdx >= 0)
                            {
                                int endP = name.IndexOf("_phys_", lIdx, StringComparison.OrdinalIgnoreCase);
                                if (endP > lIdx) luid = name.Substring(lIdx, endP - lIdx);
                            }
                            int idx = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                            if (idx >= 0) eng = name.Substring(idx + 8);
                            string engKey = luid + "|" + eng;
                            if (!byEngine.ContainsKey(engKey)) byEngine[engKey] = 0;
                            byEngine[engKey] += util;

                            // Parse pid_XXXX_ from instance name
                            if (name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
                            {
                                int u2 = name.IndexOf('_', 4);
                                if (u2 > 4)
                                {
                                    int pid;
                                    if (int.TryParse(name.Substring(4, u2 - 4), out pid) && pid > 0)
                                    {
                                        double cur;
                                        if (!byPid.TryGetValue(pid, out cur) || util > cur)
                                            byPid[pid] = Math.Min(100.0, util);
                                    }
                                }
                            }
                        }
                    }
                }
                if (byEngine.Count > 0)
                {
                    double peak = byEngine.Values.Max();
                    return Math.Round(Math.Max(0, Math.Min(100, peak)), 1);
                }
                found = true;
            }
            catch { found = false; }
            return 0.0;
        }

        private static bool IsCapabilityActive(string capability, out string activeApp)
        {
            activeApp = "";
            try
            {
                string basePath = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + capability;
                using (var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(basePath))
                {
                    if (root == null) return false;
                    if (CheckConsentSubkeys(root, out activeApp)) return true;
                    using (var nonPkg = root.OpenSubKey("NonPackaged"))
                    {
                        if (nonPkg != null && CheckConsentSubkeys(nonPkg, out activeApp)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool CheckConsentSubkeys(Microsoft.Win32.RegistryKey parent, out string activeApp)
        {
            activeApp = "";
            foreach (var name in parent.GetSubKeyNames())
            {
                if (string.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using (var sub = parent.OpenSubKey(name))
                    {
                        if (sub == null) continue;
                        object startObj = sub.GetValue("LastUsedTimeStart");
                        object stopObj = sub.GetValue("LastUsedTimeStop");
                        long start = startObj != null ? Convert.ToInt64(startObj) : 0;
                        long stop = stopObj != null ? Convert.ToInt64(stopObj) : -1;
                        if (start > 0 && stop == 0)
                        {
                            activeApp = CleanConsentAppName(name);
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        private static string CleanConsentAppName(string raw)
        {
            string s = (raw ?? "").Replace('#', '\\');
            int slash = s.LastIndexOf('\\');
            if (slash >= 0 && slash + 1 < s.Length) s = s.Substring(slash + 1);
            int under = s.IndexOf('_');
            if (under > 3 && s.Contains(".")) s = s.Substring(0, under);
            return s;
        }

        private static double SampleDiskMBps()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT DiskBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            double bps = o["DiskBytesPersec"] != null ? Convert.ToDouble(o["DiskBytesPersec"]) : 0;
                            return Math.Round(Math.Max(0, bps / (1024.0 * 1024.0)), 2);
                        }
                    }
                }
            }
            catch { }
            return 0.0;
        }

        // ---- WMI EnergyMeter fallback (Win32_PerfFormattedData_PowerMeterCounter_EnergyMeter, negative-cached 60s) ----
        private static EmiSnapshot PollEnergyMeterFallback()
        {
            if (DateTime.UtcNow < _nextEnergyMeterFallbackRetryUtc) return null;
            try
            {
                var rails = new List<EmiRailReading>();
                var unsupported = new List<string>();
                using (var s = new ManagementObjectSearcher("SELECT Name, Power, Energy FROM Win32_PerfFormattedData_PowerMeterCounter_EnergyMeter"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            string name = (o["Name"] ?? "").ToString().Trim();
                            if (string.IsNullOrEmpty(name) || name.Equals("_Total", StringComparison.OrdinalIgnoreCase)) continue;
                            double mw = o["Power"] != null ? Convert.ToDouble(o["Power"]) : 0;
                            ulong energy = o["Energy"] != null ? Convert.ToUInt64(o["Energy"]) : 0;
                            if (mw < 0 || mw > 500000) continue;
                            // Skip firmware stub rails whose cumulative energy counter is permanently 0
                            if (energy == 0 && mw <= 0)
                            {
                                unsupported.Add(name);
                                continue;
                            }
                            string cat = CategorizeRail(name);
                            rails.Add(new EmiRailReading
                            {
                                Name = name,
                                Category = cat,
                                Color = ColorForCategory(cat),
                                Watts = Math.Round(mw / 1000.0, 2)
                            });
                        }
                    }
                }
                if (rails.Count > 0)
                {
                    return new EmiSnapshot
                    {
                        Found = true,
                        Status = "ok",
                        DeviceCount = 1,
                        Detail = "Windows PowerMeterCounter (RAPL)",
                        Rails = rails.OrderByDescending(r => r.Watts).ToList(),
                        UnsupportedRails = unsupported
                    };
                }
                _nextEnergyMeterFallbackRetryUtc = DateTime.UtcNow.AddSeconds(60);
            }
            catch
            {
                _nextEnergyMeterFallbackRetryUtc = DateTime.UtcNow.AddSeconds(60);
            }
            return null;
        }

        private static EmiSnapshot BuildLhmPowerSnapshot(HardwareBridge.HardwareSnapshot hw)
        {
            if (hw == null || !hw.Available) return null;
            var rails = new List<EmiRailReading>();
            if (hw.PlatformPowerW > 0.05)
                rails.Add(new EmiRailReading { Name = "LHM_PSYS", Category = "system", Color = ColorForCategory("system"), Watts = hw.PlatformPowerW });
            if (hw.CpuPowerW > 0.05)
                rails.Add(new EmiRailReading { Name = "LHM_Package0_PKG", Category = "cpu", Color = ColorForCategory("cpu"), Watts = hw.CpuPowerW });
            if (hw.CpuCoresPowerW > 0.05 && hw.CpuPowerW > 0.05)
                rails.Add(new EmiRailReading { Name = "LHM_Package0_PP0", Category = "cpu", Color = ColorForCategory("cpu"), Watts = hw.CpuCoresPowerW });
            if (hw.DramPowerW > 0.05)
                rails.Add(new EmiRailReading { Name = "LHM_Package0_DRAM", Category = "ram", Color = ColorForCategory("ram"), Watts = hw.DramPowerW });
            if (hw.GpuPowerW > 0.05)
            {
                string gpuName = (hw.GpuPowerIsIntegrated && hw.CpuPowerW > 0.05) ? "LHM_Package0_PP1" : (string.IsNullOrEmpty(hw.GpuHwName) ? "Discrete GPU" : hw.GpuHwName);
                rails.Add(new EmiRailReading { Name = gpuName, Category = "gpu", Color = ColorForCategory("gpu"), Watts = hw.GpuPowerW });
            }
            if (rails.Count == 0) return null;
            return new EmiSnapshot
            {
                Found = true,
                Status = "ok",
                DeviceCount = 1,
                Detail = "Built-in Hardware Sensors (LHM)",
                Rails = rails.OrderByDescending(r => r.Watts).ToList()
            };
        }

        // ---- Windows EMI (Energy Metering Interface) reader ----
        private static EmiSnapshot PollEmiSnapshot()
        {
            lock (_emiLock)
            {
                DateTime now = DateTime.UtcNow;
                if (now < _nextEmiRetryUtc)
                    return _cachedEmi;
                if ((now - _lastEmiPoll).TotalMilliseconds < 1800)
                    return _cachedEmi;
                _lastEmiPoll = now;

                if (_emiDevices == null || (now - _lastEmiEnum).TotalSeconds > 60)
                {
                    _emiDevices = EnumerateEmiDevices();
                    _lastEmiEnum = now;
                }

                var snap = new EmiSnapshot();
                snap.Found = _emiDevices.Count > 0;
                snap.DeviceCount = _emiDevices.Count;

                if (_emiDevices.Count == 0)
                {
                    snap.Status = "unavailable";
                    snap.Detail = "No Windows EMI energy meter device exposed on this system.";
                    _cachedEmi = snap;
                    _nextEmiRetryUtc = now.AddSeconds(60);
                    return snap;
                }

                bool anyAccessDenied = false;
                bool anyCalibrating = false;
                var details = new List<string>();
                var rails = new List<EmiRailReading>();

                foreach (var dev in _emiDevices)
                {
                    PollSingleEmiDevice(dev);

                    if (dev.AccessDenied)
                    {
                        anyAccessDenied = true;
                        details.Add(dev.ShortName + " (access denied — requires Admin)");
                        continue;
                    }
                    if (!string.IsNullOrEmpty(dev.Error))
                    {
                        details.Add(dev.ShortName + " (" + dev.Error + ")");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(dev.HardwareLabel))
                        details.Add(dev.HardwareLabel);
                    else
                        details.Add(dev.ShortName);

                    foreach (var ch in dev.Channels)
                    {
                        if (ch.HasWatts && ch.EverNonZeroEnergy)
                        {
                            string cat = CategorizeRail(ch.Name);
                            rails.Add(new EmiRailReading
                            {
                                Name = ch.Name,
                                Category = cat,
                                Color = ColorForCategory(cat),
                                Watts = Math.Round(ch.LastWatts, 2)
                            });
                        }
                        else if (ch.HasReadOnce && !ch.EverNonZeroEnergy)
                        {
                            snap.UnsupportedRails.Add(ch.Name);
                        }
                        else if (ch.HasPrev)
                        {
                            anyCalibrating = true;
                        }
                    }
                }

                snap.Rails = rails.OrderByDescending(r => r.Watts).ToList();
                snap.Detail = string.Join(" · ", details.Distinct().ToArray());

                if (rails.Count > 0)
                    snap.Status = "ok";
                else if (anyCalibrating)
                    snap.Status = "calibrating";
                else if (anyAccessDenied)
                {
                    snap.Status = "access_denied";
                    _nextEmiRetryUtc = now.AddSeconds(45);
                }
                else
                {
                    snap.Status = "no_data";
                    _nextEmiRetryUtc = now.AddSeconds(45);
                }

                _cachedEmi = snap;
                return snap;
            }
        }

        private static List<EmiDeviceState> EnumerateEmiDevices()
        {
            var list = new List<EmiDeviceState>();
            Guid guid = GUID_DEVINTERFACE_EMI;
            IntPtr set = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
                return list;

            try
            {
                uint index = 0;
                while (index < 64)
                {
                    var ifData = new SP_DEVICE_INTERFACE_DATA();
                    ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref ifData))
                        break;

                    uint reqSize = 0;
                    SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                    if (reqSize > 8 && reqSize < 4096)
                    {
                        IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                        try
                        {
                            // SP_DEVICE_INTERFACE_DETAIL_DATA cbSize is 8 on 64-bit, 6 on 32-bit (Unicode)
                            Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                            if (SetupDiGetDeviceInterfaceDetail(set, ref ifData, detailBuf, reqSize, out reqSize, IntPtr.Zero))
                            {
                                string path = Marshal.PtrToStringUni(new IntPtr(detailBuf.ToInt64() + 4));
                                if (!string.IsNullOrEmpty(path))
                                {
                                    list.Add(new EmiDeviceState
                                    {
                                        Path = path,
                                        ShortName = ShortenDevicePath(path)
                                    });
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(detailBuf);
                        }
                    }
                    index++;
                }
            }
            catch { }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }

            return list;
        }

        private static string ShortenDevicePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "EMI";
            string s = path;
            if (s.StartsWith(@"\\?\")) s = s.Substring(4);
            int hash = s.IndexOf("#{", StringComparison.Ordinal);
            if (hash > 0) s = s.Substring(0, hash);
            string[] parts = s.Split('#');
            if (parts.Length >= 2) return parts[1];
            return s;
        }

        private static void PollSingleEmiDevice(EmiDeviceState dev)
        {
            dev.AccessDenied = false;
            dev.Error = null;

            try
            {
                using (SafeFileHandle h = CreateFile(dev.Path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_ACCESS_DENIED) dev.AccessDenied = true;
                        else dev.Error = "open err " + err;
                        return;
                    }

                    uint ret = 0;
                    if (dev.Version == 0)
                    {
                        byte[] verBuf = new byte[4];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_VERSION, IntPtr.Zero, 0, verBuf, (uint)verBuf.Length, out ret, IntPtr.Zero))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == ERROR_ACCESS_DENIED) dev.AccessDenied = true;
                            else dev.Error = "version err " + err;
                            return;
                        }

                        ushort ver = BitConverter.ToUInt16(verBuf, 0);
                        if (ver != 1 && ver != 2)
                        {
                            dev.Error = "unsupported EMI v" + ver;
                            return;
                        }

                        byte[] szBuf = new byte[4];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_METADATA_SIZE, IntPtr.Zero, 0, szBuf, (uint)szBuf.Length, out ret, IntPtr.Zero))
                        {
                            dev.Error = "meta size err " + Marshal.GetLastWin32Error();
                            return;
                        }
                        uint metaSize = BitConverter.ToUInt32(szBuf, 0);
                        if (metaSize == 0 || metaSize > 1024 * 1024)
                        {
                            dev.Error = "invalid metadata size";
                            return;
                        }

                        byte[] meta = new byte[metaSize];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_METADATA, IntPtr.Zero, 0, meta, metaSize, out ret, IntPtr.Zero))
                        {
                            dev.Error = "meta err " + Marshal.GetLastWin32Error();
                            return;
                        }

                        if (ver == 2) ParseEmiMetadataV2(dev, meta, (int)ret);
                        else ParseEmiMetadataV1(dev, meta, (int)ret);
                        dev.Version = ver;
                    }

                    if (dev.Channels.Count == 0)
                    {
                        dev.Error = "no channels";
                        return;
                    }

                    int measBytes = dev.Channels.Count * 16;
                    byte[] meas = new byte[measBytes];
                    if (!DeviceIoControl(h, IOCTL_EMI_GET_MEASUREMENT, IntPtr.Zero, 0, meas, (uint)meas.Length, out ret, IntPtr.Zero))
                    {
                        dev.Error = "meas err " + Marshal.GetLastWin32Error();
                        return;
                    }

                    int available = (int)(ret / 16);
                    int count = Math.Min(dev.Channels.Count, available);
                    for (int i = 0; i < count; i++)
                    {
                        var ch = dev.Channels[i];
                        ulong energy = BitConverter.ToUInt64(meas, i * 16);
                        ulong time100ns = BitConverter.ToUInt64(meas, i * 16 + 8);
                        ch.HasReadOnce = true;
                        if (energy > 0) ch.EverNonZeroEnergy = true;

                        if (ch.HasPrev && time100ns > ch.PrevTime && energy >= ch.PrevEnergy)
                        {
                            double dt100ns = (double)(time100ns - ch.PrevTime);
                            double dEnergy = (double)(energy - ch.PrevEnergy);
                            // MeasurementUnit 0 = picowatt-hours (pWh); time is 100-ns ticks
                            // W = (dEnergy_pWh / 1e12) / (dt100ns / 3.6e10) = dEnergy_pWh * 0.036 / dt100ns
                            if (ch.Unit == 0 && dt100ns >= 100000.0 && ch.EverNonZeroEnergy)
                            {
                                double w = (dEnergy * 0.036) / dt100ns;
                                if (!double.IsNaN(w) && !double.IsInfinity(w) && w >= 0.0 && w <= 500.0)
                                {
                                    ch.LastWatts = w;
                                    ch.HasWatts = true;
                                }
                            }
                            else if (!ch.EverNonZeroEnergy)
                            {
                                ch.HasWatts = false;
                            }
                        }

                        ch.PrevEnergy = energy;
                        ch.PrevTime = time100ns;
                        ch.HasPrev = true;
                    }
                }
            }
            catch (Exception ex)
            {
                dev.Error = ex.Message;
            }
        }

        private static void ParseEmiMetadataV1(EmiDeviceState dev, byte[] meta, int len)
        {
            if (len < 72) return;
            int unit = BitConverter.ToInt32(meta, 0);
            string oem = ReadFixedUnicode(meta, 4, 32);
            string model = ReadFixedUnicode(meta, 36, 32);
            int nameOffset = len > 72 ? 70 : 68;
            int nameLen = Math.Max(0, len - nameOffset);
            string chName = nameLen >= 2 ? Encoding.Unicode.GetString(meta, nameOffset, nameLen).TrimEnd('\0') : "System Power";
            if (string.IsNullOrEmpty(chName)) chName = "System Power";

            dev.HardwareLabel = (oem + " " + model).Trim();
            dev.Channels.Clear();
            dev.Channels.Add(new EmiChannelInfo { Unit = unit, Name = chName });
        }

        private static void ParseEmiMetadataV2(EmiDeviceState dev, byte[] meta, int len)
        {
            if (len < 68) return;
            string oem = ReadFixedUnicode(meta, 0, 32);
            string model = ReadFixedUnicode(meta, 32, 32);
            ushort chCount = BitConverter.ToUInt16(meta, 66);
            dev.HardwareLabel = (oem + " " + model).Trim();
            dev.Channels.Clear();

            int pos = 68;
            int maxCh = Math.Min((int)chCount, 128);
            for (int i = 0; i < maxCh; i++)
            {
                if (pos + 6 > len) break;
                int unit = BitConverter.ToInt32(meta, pos);
                ushort nameBytes = BitConverter.ToUInt16(meta, pos + 4);
                if (nameBytes == 0 || nameBytes > 512 || pos + 6 + nameBytes > len)
                    break;

                string name = Encoding.Unicode.GetString(meta, pos + 6, nameBytes).TrimEnd('\0').Trim();
                if (string.IsNullOrEmpty(name)) name = "Rail #" + (i + 1);
                dev.Channels.Add(new EmiChannelInfo { Unit = unit, Name = name });

                int unaligned = pos + 6 + nameBytes;
                int aligned = (unaligned + 3) & ~3;
                // Handle both packed and 4-byte aligned EMI_CHANNEL_V2 offsets safely
                if (i + 1 < maxCh)
                {
                    if (unaligned != aligned && aligned + 6 <= len && IsPlausibleChannelHeader(meta, aligned, len) && !IsPlausibleChannelHeader(meta, unaligned, len))
                        pos = aligned;
                    else
                        pos = unaligned;
                }
                else
                {
                    pos = unaligned;
                }
            }
        }

        private static bool IsPlausibleChannelHeader(byte[] meta, int pos, int len)
        {
            if (pos + 6 > len) return false;
            int unit = BitConverter.ToInt32(meta, pos);
            ushort nameBytes = BitConverter.ToUInt16(meta, pos + 4);
            return unit == 0 && nameBytes >= 2 && nameBytes <= 512 && (nameBytes % 2 == 0) && (pos + 6 + nameBytes <= len);
        }

        private static string ReadFixedUnicode(byte[] buf, int offset, int byteCount)
        {
            if (offset + byteCount > buf.Length) return "";
            string s = Encoding.Unicode.GetString(buf, offset, byteCount);
            int nullIdx = s.IndexOf('\0');
            if (nullIdx >= 0) s = s.Substring(0, nullIdx);
            return s.Trim();
        }

        private static string CategorizeRail(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            // Check specific subdomains BEFORE "pkg" / "package" (e.g. RAPL_Package0_PP1 is iGPU, RAPL_Package0_DRAM is RAM)
            if (n.Contains("psys") || n.Contains("platform") || n.Contains("total")) return "system";
            if (n.Contains("pp1") || n.Contains("gpu") || n.Contains("gfx") || n.Contains("adreno") || n.Contains("graphics")) return "gpu";
            if (n.Contains("npu") || n.Contains("dsp") || n.Contains("cdsp") || n.Contains("neural") || n.Contains("vpu") || n.Contains("ai")) return "npu";
            if (n.Contains("dram") || n.Contains("ram") || n.Contains("mem") || n.Contains("ddr")) return "ram";
            if (n.Contains("disp") || n.Contains("panel") || n.Contains("lcd") || n.Contains("oled") || n.Contains("backlight") || n.Contains("screen")) return "display";
            if (n.Contains("ssd") || n.Contains("nvme") || n.Contains("stor") || n.Contains("disk")) return "disk";
            if (n.Contains("wifi") || n.Contains("wlan") || n.Contains("net") || n.Contains("modem") || n.Contains("bt")) return "net";
            if (n.Contains("pp0") || n.Contains("cpu") || n.Contains("core") || n.Contains("pkg") || n.Contains("package") || n.Contains("oryon") || n.Contains("cluster")) return "cpu";
            if (n.Contains("soc") || n.Contains("sys")) return "system";
            return "other";
        }

        private static string FriendlyRailLabel(string rawName, string category)
        {
            if (string.IsNullOrEmpty(rawName)) return "Power Rail";
            string n = rawName.ToLowerInvariant();
            if ((n.Contains("rapl_") || n.Contains("lhm_")) && n.Contains("_pkg")) return "CPU Package (PKG)";
            if ((n.Contains("rapl_") || n.Contains("lhm_")) && n.Contains("_pp0")) return "CPU Cores (PP0)";
            if ((n.Contains("rapl_") || n.Contains("lhm_")) && n.Contains("_pp1")) return "Integrated GPU (PP1)";
            if ((n.Contains("rapl_") || n.Contains("lhm_")) && n.Contains("_dram")) return "Memory (DRAM)";
            if ((n.Contains("rapl_") || n.Contains("lhm_")) && n.Contains("_psys")) return "Platform (PSYS)";
            return rawName;
        }

        private static string ExtractRaplPackagePrefix(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return null;
            int idx = rawName.IndexOf("_PKG", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return rawName.Substring(0, idx);
            idx = rawName.IndexOf("_PP0", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return rawName.Substring(0, idx);
            idx = rawName.IndexOf("_PP1", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return rawName.Substring(0, idx);
            idx = rawName.IndexOf("_DRAM", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return rawName.Substring(0, idx);
            idx = rawName.IndexOf("_PSYS", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return rawName.Substring(0, idx);
            return null;
        }

        private static bool IsRaplSubRailOfPackage(string rawName, HashSet<string> pkgPrefixes, bool hasPsys)
        {
            if (string.IsNullOrEmpty(rawName)) return false;
            string n = rawName.ToLowerInvariant();
            if (hasPsys && (n.Contains("rapl_") || n.Contains("lhm_")) && !n.Contains("_psys")) return true;
            if (n.Contains("_pp0") || n.Contains("_pp1"))
            {
                string pfx = ExtractRaplPackagePrefix(rawName);
                if (pfx != null && pkgPrefixes.Contains(pfx)) return true;
            }
            return false;
        }

        private static string ColorForCategory(string cat)
        {
            if (cat == "cpu") return "#38bdf8";
            if (cat == "gpu") return "#818cf8";
            if (cat == "uncore") return "#2dd4bf";
            if (cat == "npu") return "#c084fc";
            if (cat == "display") return "#fbbf24";
            if (cat == "disk") return "#34d399";
            if (cat == "net") return "#2dd4bf";
            if (cat == "ram") return "#60a5fa";
            if (cat == "system") return "#fb7185";
            return "#94a3b8";
        }

        private class EstRailItem
        {
            public string Key;
            public string Label;
            public string Detail;
            public double RawW;
            public string Color;
        }

        // ---- Build Hybrid Breakdown Payload ----
        private static Dictionary<string, object> BuildPowerBreakdown(
            EmiSnapshot emi,
            bool hasPower,
            bool discharging,
            double dischargeW,
            double sysPowerMeterW,
            double cpuPct,
            double gpuPct,
            bool hasGpu,
            int brightnessPct,
            bool hasBrightness,
            double diskMBps,
            double netMbps,
            bool audioAvail,
            int audioVol,
            bool audioMuted,
            double audioPeak,
            bool camActive,
            bool micActive,
            string camApp,
            string micApp,
            double memPct,
            double memTotalGb,
            int refreshHz,
            bool isHighRefresh,
            double fanRpmTotal,
            double maxFanRpm)
        {
            var topComponents = new List<Dictionary<string, object>>();
            var subComponents = new List<Dictionary<string, object>>();
            string mode;
            string sourceLabel;
            string note;
            double totalW;
            double measuredW = 0.0;
            double estimatedW = 0.0;
            bool anchored = false;
            var unsupportedList = (emi.UnsupportedRails ?? new List<string>()).Distinct().ToList();
            bool dramUnsupported = unsupportedList.Any(u => CategorizeRail(u) == "ram");

            // Shared live peripheral model estimates (used cleanly for unmeasured components on AC & battery)
            double bri = hasBrightness ? Math.Max(0, Math.Min(100, brightnessPct)) : 55.0;
            double hzExtra = isHighRefresh ? 0.65 : 0.0;
            double rawDisplay = 0.55 + 2.8 * Math.Pow(bri / 100.0, 1.4) + hzExtra;
            string dispDetail = hasBrightness
                ? (brightnessPct.ToString(CultureInfo.InvariantCulture) + "% bri · " + refreshHz.ToString(CultureInfo.InvariantCulture) + " Hz")
                : ("Est. bri · " + refreshHz.ToString(CultureInfo.InvariantCulture) + " Hz");

            double ramGbClamped = memTotalGb > 1.0 ? Math.Min(64.0, memTotalGb) : 16.0;
            double rawRam = 0.45 + 0.025 * ramGbClamped + 0.90 * (Math.Max(0.0, Math.Min(100.0, memPct)) / 100.0);
            string ramDetail = dramUnsupported
                ? ("RAPL DRAM=0 · " + Math.Round(memPct, 0).ToString(CultureInfo.InvariantCulture) + "% of " + Math.Round(ramGbClamped, 0).ToString(CultureInfo.InvariantCulture) + "G est.")
                : ("Est. · " + Math.Round(memPct, 0).ToString(CultureInfo.InvariantCulture) + "% of " + Math.Round(ramGbClamped, 0).ToString(CultureInfo.InvariantCulture) + " GB");

            double rawDisk = 0.15 + Math.Min(3.5, Math.Max(0, diskMBps) * 0.012);
            double rawNet = 0.20 + Math.Min(2.0, Math.Max(0, netMbps) * 0.008);

            double rawAudio = 0.04;
            string audioDetail = "No device";
            if (audioAvail)
            {
                if (audioMuted)
                {
                    rawAudio = 0.02;
                    audioDetail = "Muted";
                }
                else if (audioPeak >= 0.005)
                {
                    double eff = (audioVol / 100.0) * Math.Min(1.0, audioPeak * 1.4);
                    rawAudio = 0.08 + 2.2 * Math.Pow(eff, 1.3);
                    audioDetail = "Playing · " + audioVol.ToString(CultureInfo.InvariantCulture) + "% vol";
                }
                else
                {
                    rawAudio = 0.04;
                    audioDetail = "Idle · " + audioVol.ToString(CultureInfo.InvariantCulture) + "% vol";
                }
            }

            double rawCam = (camActive ? 1.15 : 0.0) + (micActive ? 0.18 : 0.0);
            string camDetail = "Idle";
            if (camActive && micActive) camDetail = "Cam + Mic ON";
            else if (camActive) camDetail = string.IsNullOrEmpty(camApp) ? "Camera ON" : ("Cam: " + camApp);
            else if (micActive) camDetail = string.IsNullOrEmpty(micApp) ? "Mic ON" : ("Mic: " + micApp);

            double fanW = fanRpmTotal > 0 ? Math.Min(1.5, fanRpmTotal * 0.00018) : 0.0;
            double rawSys = 1.45 + fanW;
            string sysDetail = fanRpmTotal > 0
                ? ("PMIC, VRMs · " + Math.Round(maxFanRpm, 0).ToString(CultureInfo.InvariantCulture) + " RPM")
                : "PMIC, VRMs & chipset";

            if (emi.Status == "ok" && emi.Rails.Count > 0)
            {
                // Avoid double-counting nested Intel/AMD RAPL domains (PSYS > PKG > PP0/PP1)
                bool hasPsys = emi.Rails.Any(r => (r.Name ?? "").IndexOf("_PSYS", StringComparison.OrdinalIgnoreCase) >= 0);
                double psysW = 0.0;
                var pkgTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var pkgSubSums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var pkgSubCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var pkgPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var r in emi.Rails)
                {
                    string rn = r.Name ?? "";
                    if (rn.IndexOf("_PSYS", StringComparison.OrdinalIgnoreCase) >= 0) psysW += r.Watts;
                    if (rn.IndexOf("_PKG", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        string pfx = ExtractRaplPackagePrefix(rn);
                        if (pfx != null)
                        {
                            pkgPrefixes.Add(pfx);
                            pkgTotals[pfx] = r.Watts;
                        }
                    }
                }

                var measuredCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                double topLevelSum = 0.0;
                foreach (var r in emi.Rails)
                {
                    string rn = r.Name ?? "";
                    bool isSub = IsRaplSubRailOfPackage(rn, pkgPrefixes, hasPsys);
                    if (!isSub)
                    {
                        topLevelSum += r.Watts;
                        measuredCats.Add(r.Category);
                    }
                    else if (rn.IndexOf("_PP0", StringComparison.OrdinalIgnoreCase) >= 0 || rn.IndexOf("_PP1", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        string pfx = ExtractRaplPackagePrefix(rn);
                        if (pfx != null && pkgTotals.ContainsKey(pfx))
                        {
                            pkgSubSums[pfx] = (pkgSubSums.ContainsKey(pfx) ? pkgSubSums[pfx] : 0.0) + r.Watts;
                            pkgSubCounts[pfx] = (pkgSubCounts.ContainsKey(pfx) ? pkgSubCounts[pfx] : 0) + 1;
                        }
                    }
                }

                measuredW = topLevelSum;
                bool isAnchoredBat = hasPower && discharging && dischargeW > 0.3;
                bool isAnchoredMeter = !isAnchoredBat && sysPowerMeterW > 0.3;
                anchored = isAnchoredBat || isAnchoredMeter;
                double anchorTotal = isAnchoredBat ? dischargeW : (isAnchoredMeter ? sysPowerMeterW : 0.0);

                // Collect missing peripheral estimates so components stay complete & honest
                var estCandidates = new List<EstRailItem>();
                if (!hasPsys)
                {
                    if (!measuredCats.Contains("display")) estCandidates.Add(new EstRailItem { Key = "display", Label = "Display", Detail = dispDetail, RawW = rawDisplay, Color = "#fbbf24" });
                    if (!measuredCats.Contains("ram")) estCandidates.Add(new EstRailItem { Key = "ram", Label = "Memory (DRAM)", Detail = ramDetail, RawW = rawRam, Color = "#60a5fa" });
                    if (!measuredCats.Contains("system")) estCandidates.Add(new EstRailItem { Key = "system", Label = "Board & Fans", Detail = sysDetail, RawW = rawSys, Color = "#fb7185" });
                    if (!measuredCats.Contains("disk")) estCandidates.Add(new EstRailItem { Key = "disk", Label = "Storage (SSD)", Detail = diskMBps.ToFixed1() + " MB/s", RawW = rawDisk, Color = "#34d399" });
                    if (!measuredCats.Contains("net")) estCandidates.Add(new EstRailItem { Key = "net", Label = "Network (Wi-Fi)", Detail = netMbps.ToFixed1() + " Mbps", RawW = rawNet, Color = "#2dd4bf" });
                    if (!measuredCats.Contains("audio")) estCandidates.Add(new EstRailItem { Key = "audio", Label = "Speakers / Audio", Detail = audioDetail, RawW = rawAudio, Color = "#f472b6" });
                    if (!measuredCats.Contains("camera")) estCandidates.Add(new EstRailItem { Key = "camera", Label = "Camera & Mic", Detail = camDetail, RawW = rawCam, Color = "#fb923c" });
                }
                else if (anchored && (anchorTotal - topLevelSum) > 0.25)
                {
                    estCandidates.Add(new EstRailItem { Key = "display", Label = "Display & Panel", Detail = dispDetail, RawW = rawDisplay, Color = "#fbbf24" });
                    estCandidates.Add(new EstRailItem { Key = "audio", Label = "Speakers / Audio", Detail = audioDetail, RawW = rawAudio, Color = "#f472b6" });
                    estCandidates.Add(new EstRailItem { Key = "camera", Label = "Camera & Mic", Detail = camDetail, RawW = rawCam, Color = "#fb923c" });
                    estCandidates.Add(new EstRailItem { Key = "system", Label = "Board & Losses", Detail = "Outside PSYS rail", RawW = 0.9, Color = "#fb7185" });
                }

                double estRawSum = estCandidates.Sum(x => x.RawW);
                double estScale = 0.0;
                if (anchored)
                {
                    double remainder = anchorTotal - topLevelSum;
                    if (estCandidates.Count > 0 && remainder > 0.05 && estRawSum > 0)
                    {
                        estScale = remainder / estRawSum;
                        estimatedW = remainder;
                        totalW = anchorTotal;
                    }
                    else
                    {
                        estScale = 0.0;
                        estimatedW = 0.0;
                        totalW = Math.Max(topLevelSum, anchorTotal);
                    }
                }
                else
                {
                    if (estCandidates.Count > 0 && estRawSum > 0)
                    {
                        estScale = 1.0;
                        estimatedW = estRawSum;
                        totalW = topLevelSum + estRawSum;
                    }
                    else
                    {
                        totalW = topLevelSum;
                    }
                }

                // 1) Measured top-level rails
                foreach (var r in emi.Rails.Take(12))
                {
                    string rn = r.Name ?? "";
                    bool isSub = IsRaplSubRailOfPackage(rn, pkgPrefixes, hasPsys);
                    if (isSub)
                    {
                        string pfx = ExtractRaplPackagePrefix(rn);
                        bool subOfPkg = (rn.IndexOf("_PP0", StringComparison.OrdinalIgnoreCase) >= 0 || rn.IndexOf("_PP1", StringComparison.OrdinalIgnoreCase) >= 0) && pfx != null && pkgTotals.ContainsKey(pfx);
                        string parentLabel = subOfPkg ? "PKG" : (hasPsys ? "PSYS" : "PKG");
                        double parentW = subOfPkg ? pkgTotals[pfx] : (hasPsys ? psysW : totalW);
                        double pkgShare = parentW > 0 ? Math.Round((r.Watts / parentW) * 100.0, 1) : 0.0;
                        double totShare = totalW > 0 ? Math.Round((r.Watts / totalW) * 100.0, 1) : 0.0;
                        string detail = rn + " · incl. in " + parentLabel;
                        subComponents.Add(new Dictionary<string, object>
                        {
                            { "key", r.Category },
                            { "label", FriendlyRailLabel(rn, r.Category) },
                            { "detail", detail },
                            { "watts", Math.Round(r.Watts, 2) },
                            { "sharePct", totShare },
                            { "pkgSharePct", pkgShare },
                            { "parentLabel", parentLabel },
                            { "color", r.Color },
                            { "measured", true },
                            { "isSubRail", true },
                            { "badge", "SUB" }
                        });
                    }
                    else
                    {
                        double pct = totalW > 0 ? Math.Round((r.Watts / totalW) * 100.0, 1) : 0;
                        topComponents.Add(new Dictionary<string, object>
                        {
                            { "key", r.Category },
                            { "label", FriendlyRailLabel(rn, r.Category) },
                            { "detail", "Measured · " + rn },
                            { "watts", Math.Round(r.Watts, 2) },
                            { "sharePct", pct },
                            { "color", r.Color },
                            { "measured", true },
                            { "isSubRail", false },
                            { "badge", "LIVE" }
                        });
                    }
                }

                // 2) Derived Uncore / SoC / NPU remainder inside each measured PKG rail
                foreach (var kv in pkgTotals)
                {
                    string pfx = kv.Key;
                    double pkgW = kv.Value;
                    if (!pkgSubCounts.ContainsKey(pfx) || pkgSubCounts[pfx] == 0) continue;
                    double subSum = pkgSubSums.ContainsKey(pfx) ? pkgSubSums[pfx] : 0.0;
                    double uncoreW = pkgW - subSum;
                    if (uncoreW >= 0.15)
                    {
                        double pkgShare = pkgW > 0 ? Math.Round((uncoreW / pkgW) * 100.0, 1) : 0.0;
                        double totShare = totalW > 0 ? Math.Round((uncoreW / totalW) * 100.0, 1) : 0.0;
                        subComponents.Add(new Dictionary<string, object>
                        {
                            { "key", "uncore" },
                            { "label", "Uncore / SoC & NPU" },
                            { "detail", "PKG rest (IO, L3, media, NPU)" },
                            { "watts", Math.Round(uncoreW, 2) },
                            { "sharePct", totShare },
                            { "pkgSharePct", pkgShare },
                            { "parentLabel", "PKG" },
                            { "color", ColorForCategory("uncore") },
                            { "measured", false },
                            { "isSubRail", true },
                            { "badge", "DERIVED" }
                        });
                    }
                }

                // 3) Unmeasured peripheral rails (clearly marked EST — never masquerading as hardware-measured!)
                if (estCandidates.Count > 0 && estScale > 0)
                {
                    foreach (var it in estCandidates)
                    {
                        double ew = it.RawW * estScale;
                        topComponents.Add(new Dictionary<string, object>
                        {
                            { "key", it.Key },
                            { "label", it.Label },
                            { "detail", it.Detail },
                            { "watts", Math.Round(ew, 2) },
                            { "sharePct", totalW > 0 ? Math.Round((ew / totalW) * 100.0, 1) : 0 },
                            { "color", it.Color },
                            { "measured", false },
                            { "isSubRail", false },
                            { "badge", "EST" }
                        });
                    }
                }

                topComponents = topComponents.OrderByDescending(x => Convert.ToDouble(x["watts"], CultureInfo.InvariantCulture)).ToList();
                subComponents = subComponents.OrderByDescending(x => Convert.ToDouble(x["watts"], CultureInfo.InvariantCulture)).ToList();

                if (estCandidates.Count > 0 && estimatedW > 0.05)
                {
                    mode = "hybrid";
                    sourceLabel = isAnchoredBat ? "EMI + Battery" : (isAnchoredMeter ? "EMI + Meter" : "EMI + Est");
                }
                else
                {
                    mode = "measured";
                    sourceLabel = "EMI Hardware Rails";
                }

                string unsupNote = unsupportedList.Count > 0
                    ? (" Firmware returned 0 energy for " + string.Join(", ", unsupportedList.ToArray()) + " (estimated instead).")
                    : "";
                if (mode == "hybrid")
                {
                    note = (isAnchoredBat
                        ? ("Anchored to live battery discharge (" + totalW.ToFixed1() + " W): " + measuredW.ToFixed1() + " W measured via " + emi.Detail + ", " + estimatedW.ToFixed1() + " W split across unmeasured rails.")
                        : isAnchoredMeter
                        ? ("Anchored to system power meter (" + totalW.ToFixed1() + " W): " + measuredW.ToFixed1() + " W measured via " + emi.Detail + ", " + estimatedW.ToFixed1() + " W estimated.")
                        : (measuredW.ToFixed1() + " W measured live (" + emi.Detail + ") + ~" + estimatedW.ToFixed1() + " W estimated peripherals on AC."))
                        + unsupNote;
                }
                else
                {
                    note = "Live hardware energy counters from " + emi.Detail + ". Nested RAPL sub-rails (PP0/PP1) are shown for detail without double-counting." + unsupNote;
                }
            }
            else
            {
                double rawCpu = 0.6 + 18.0 * Math.Pow(Math.Max(0, cpuPct) / 100.0, 1.3);
                double rawGpu = 0.15 + 10.0 * Math.Pow(Math.Max(0, gpuPct) / 100.0, 1.25);
                double rawCamSafe = rawCam > 0 ? rawCam : 0.0;
                double rawSum = rawCpu + rawGpu + rawDisplay + rawRam + rawDisk + rawNet + rawAudio + rawCamSafe + rawSys;

                if (emi.Status == "calibrating")
                {
                    mode = "calibrating";
                    sourceLabel = "Calibrating EMI";
                }
                else if (hasPower && discharging && dischargeW > 0.3)
                {
                    mode = "estimated_battery";
                    sourceLabel = "Estimated · Battery";
                    anchored = true;
                }
                else if (sysPowerMeterW > 0.3)
                {
                    mode = "estimated_battery";
                    sourceLabel = "Estimated · Meter";
                    anchored = true;
                }
                else
                {
                    mode = "estimated_ac";
                    sourceLabel = "Estimated · AC";
                }

                double targetTotal = (hasPower && discharging && dischargeW > 0.3)
                    ? dischargeW
                    : (sysPowerMeterW > 0.3 ? sysPowerMeterW : rawSum);
                double scale = rawSum > 0 ? (targetTotal / rawSum) : 1.0;
                totalW = targetTotal;
                estimatedW = targetTotal;

                var items = new[]
                {
                    new EstRailItem { Key = "cpu", Label = "CPU", Detail = Math.Round(cpuPct, 0).ToString(CultureInfo.InvariantCulture) + "% load", RawW = rawCpu * scale, Color = "#38bdf8" },
                    new EstRailItem { Key = "display", Label = "Display", Detail = dispDetail, RawW = rawDisplay * scale, Color = "#fbbf24" },
                    new EstRailItem { Key = "ram", Label = "Memory (DRAM)", Detail = ramDetail, RawW = rawRam * scale, Color = "#60a5fa" },
                    new EstRailItem { Key = "system", Label = "Board & Fans", Detail = sysDetail, RawW = rawSys * scale, Color = "#fb7185" },
                    new EstRailItem { Key = "gpu", Label = "GPU", Detail = hasGpu ? (Math.Round(gpuPct, 0).ToString(CultureInfo.InvariantCulture) + "% load") : "Est. idle", RawW = rawGpu * scale, Color = "#818cf8" },
                    new EstRailItem { Key = "audio", Label = "Speakers / Audio", Detail = audioDetail, RawW = rawAudio * scale, Color = "#f472b6" },
                    new EstRailItem { Key = "camera", Label = "Camera & Mic", Detail = camDetail, RawW = rawCamSafe * scale, Color = "#fb923c" },
                    new EstRailItem { Key = "disk", Label = "Storage (SSD)", Detail = diskMBps.ToString("0.0", CultureInfo.InvariantCulture) + " MB/s", RawW = rawDisk * scale, Color = "#34d399" },
                    new EstRailItem { Key = "net", Label = "Network (Wi-Fi)", Detail = netMbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps", RawW = rawNet * scale, Color = "#2dd4bf" }
                };

                foreach (var it in items.OrderByDescending(x => x.RawW))
                {
                    topComponents.Add(new Dictionary<string, object>
                    {
                        { "key", it.Key },
                        { "label", it.Label },
                        { "detail", it.Detail },
                        { "watts", Math.Round(it.RawW, 2) },
                        { "sharePct", totalW > 0 ? Math.Round((it.RawW / totalW) * 100.0, 1) : 0 },
                        { "color", it.Color },
                        { "measured", false },
                        { "isSubRail", false },
                        { "badge", "EST" }
                    });
                }

                if (emi.Status == "calibrating")
                    note = "EMI device opened — collecting baseline sample for live hardware rail deltas.";
                else if (emi.Status == "access_denied" && anchored)
                    note = "Anchored to real battery discharge (" + totalW.ToFixed1() + " W). EMI device detected (" + emi.Detail + ") — try Admin mode to unlock hardware rails.";
                else if (emi.Status == "access_denied")
                    note = "Plugged in (no live battery discharge total). Showing model estimate; EMI device detected (" + emi.Detail + ") — try Admin mode for hardware rails.";
                else if (anchored)
                    note = "Estimated split anchored to live battery discharge (" + totalW.ToFixed1() + " W). No accessible EMI rail sensor on this device.";
                else
                    note = "Model estimate only (plugged in — Windows BatteryStatus reports 0 W discharge on AC).";
            }

            var components = new List<Dictionary<string, object>>(topComponents.Count + subComponents.Count);
            components.AddRange(topComponents);
            components.AddRange(subComponents);

            return new Dictionary<string, object>
            {
                { "mode", mode },
                { "sourceLabel", sourceLabel },
                { "note", note },
                { "totalW", Math.Round(totalW, 2) },
                { "measuredW", Math.Round(measuredW, 2) },
                { "estimatedW", Math.Round(estimatedW, 2) },
                { "anchored", anchored },
                { "emiFound", emi.Found },
                { "emiStatus", emi.Status },
                { "emiDeviceCount", emi.DeviceCount },
                { "emiDetail", emi.Detail },
                { "unsupportedRails", unsupportedList },
                { "components", components },
                {
                    "telemetry", new Dictionary<string, object>
                    {
                        { "cpuPct", Math.Round(cpuPct, 1) },
                        { "gpuPct", Math.Round(gpuPct, 1) },
                        { "hasGpu", hasGpu },
                        { "brightnessPct", brightnessPct },
                        { "hasBrightness", hasBrightness },
                        { "refreshHz", refreshHz },
                        { "isHighRefresh", isHighRefresh },
                        { "memPct", Math.Round(memPct, 1) },
                        { "memTotalGb", Math.Round(memTotalGb, 1) },
                        { "diskMBps", Math.Round(diskMBps, 2) },
                        { "netMbps", Math.Round(netMbps, 2) },
                        { "audioAvailable", audioAvail },
                        { "audioVolume", audioVol },
                        { "audioMuted", audioMuted },
                        { "audioPeak", audioPeak },
                        { "cameraActive", camActive },
                        { "micActive", micActive }
                    }
                }
            };
        }

        private static string ToFixed1(this double v)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }

        // ---- On-demand SRUM historical per-app energy breakdown (powercfg /srumutil) ----
        public static Dictionary<string, object> GetSrumTopApps()
        {
            if (!Controls.IsElevated())
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "needsAdmin", true },
                    { "message", "Windows SRUM per-app energy history requires Administrator privileges." },
                    { "items", new List<Dictionary<string, object>>() }
                };
            }

            string tmpCsv = Path.Combine(Path.GetTempPath(), "pulse-srum-" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powercfg.exe",
                    Arguments = "/srumutil /output \"" + tmpCsv + "\" /csv",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (var p = Process.Start(psi))
                {
                    if (!p.WaitForExit(20000))
                    {
                        try { p.Kill(); } catch { }
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "needsAdmin", false },
                            { "message", "SRUM query timed out." },
                            { "items", new List<Dictionary<string, object>>() }
                        };
                    }
                }

                if (!File.Exists(tmpCsv))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "needsAdmin", false },
                        { "message", "powercfg /srumutil did not generate data." },
                        { "items", new List<Dictionary<string, object>>() }
                    };
                }

                var lines = File.ReadAllLines(tmpCsv, Encoding.UTF8);
                if (lines.Length < 2)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "needsAdmin", false },
                        { "message", "No SRUM energy records available yet." },
                        { "items", new List<Dictionary<string, object>>() }
                    };
                }

                var headers = SplitCsvLine(lines[0]).Select(h => h.Trim()).ToList();
                int iApp = FindHeader(headers, "AppId", "Application");
                int iTotal = FindHeader(headers, "TotalEnergyConsumption");
                int iCpu = FindHeader(headers, "CPUEnergyConsumption");
                int iNet = FindHeader(headers, "NetworkEnergyConsumption");
                int iDisp = FindHeader(headers, "DisplayEnergyConsumption");
                int iDisk = FindHeader(headers, "DiskEnergyConsumption");

                if (iApp < 0 || iTotal < 0)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "needsAdmin", false },
                        { "message", "Unexpected SRUM CSV column format." },
                        { "items", new List<Dictionary<string, object>>() }
                    };
                }

                var agg = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
                for (int r = 1; r < lines.Length; r++)
                {
                    if (string.IsNullOrWhiteSpace(lines[r])) continue;
                    var cols = SplitCsvLine(lines[r]);
                    if (cols.Count <= Math.Max(iApp, iTotal)) continue;

                    string rawApp = cols[iApp].Trim();
                    if (string.IsNullOrEmpty(rawApp)) continue;
                    string appName = CleanSrumAppName(rawApp);
                    if (string.IsNullOrEmpty(appName)) continue;

                    double tot = ParseDoubleSafe(cols, iTotal);
                    if (tot <= 0) continue;
                    double cpu = ParseDoubleSafe(cols, iCpu);
                    double net = ParseDoubleSafe(cols, iNet);
                    double disp = ParseDoubleSafe(cols, iDisp);
                    double disk = ParseDoubleSafe(cols, iDisk);

                    double[] bucket;
                    if (!agg.TryGetValue(appName, out bucket))
                    {
                        bucket = new double[5];
                        agg[appName] = bucket;
                    }
                    bucket[0] += tot;
                    bucket[1] += cpu;
                    bucket[2] += disp;
                    bucket[3] += net;
                    bucket[4] += disk;
                }

                double grandTotal = agg.Values.Sum(b => b[0]);
                var items = agg
                    .OrderByDescending(kv => kv.Value[0])
                    .Take(10)
                    .Select(kv => new Dictionary<string, object>
                    {
                        { "app", kv.Key },
                        { "total", Math.Round(kv.Value[0], 0) },
                        { "sharePct", grandTotal > 0 ? Math.Round((kv.Value[0] / grandTotal) * 100.0, 1) : 0 },
                        { "cpu", Math.Round(kv.Value[1], 0) },
                        { "display", Math.Round(kv.Value[2], 0) },
                        { "network", Math.Round(kv.Value[3], 0) },
                        { "disk", Math.Round(kv.Value[4], 0) }
                    })
                    .ToList();

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "needsAdmin", false },
                    { "message", "Historical energy share from Windows SRUM (relative units)." },
                    { "items", items }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "needsAdmin", false },
                    { "message", "SRUM query failed: " + ex.Message },
                    { "items", new List<Dictionary<string, object>>() }
                };
            }
            finally
            {
                try { if (File.Exists(tmpCsv)) File.Delete(tmpCsv); } catch { }
            }
        }

        private static int FindHeader(List<string> headers, params string[] candidates)
        {
            foreach (var c in candidates)
            {
                for (int i = 0; i < headers.Count; i++)
                {
                    if (headers[i].IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0)
                        return i;
                }
            }
            return -1;
        }

        private static double ParseDoubleSafe(List<string> cols, int idx)
        {
            if (idx < 0 || idx >= cols.Count) return 0;
            double v;
            if (double.TryParse(cols[idx].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                return v;
            return 0;
        }

        private static string CleanSrumAppName(string raw)
        {
            string s = raw.Trim();
            int slash = Math.Max(s.LastIndexOf('\\'), s.LastIndexOf('/'));
            if (slash >= 0 && slash + 1 < s.Length) s = s.Substring(slash + 1);
            int excl = s.IndexOf('!');
            if (excl > 0) s = s.Substring(0, excl);
            int under = s.IndexOf('_');
            if (under > 3 && s.Contains(".")) s = s.Substring(0, under);
            return s;
        }

        private static List<string> SplitCsvLine(string line)
        {
            var res = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = !inQuotes;
                }
                else if (ch == ',' && !inQuotes)
                {
                    res.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(ch);
                }
            }
            res.Add(sb.ToString());
            return res;
        }
    }
}
