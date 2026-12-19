using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;

namespace PulseApp
{
    internal static class Sensors
    {
        private static readonly object _lock = new object();
        private static DateTime _lastPoll = DateTime.MinValue;
        private static Dictionary<string, object> _cached = null;

        public static Dictionary<string, object> GetLiveSensors()
        {
            lock (_lock)
            {
                if (_cached != null && (DateTime.UtcNow - _lastPoll).TotalMilliseconds < 1100)
                    return _cached;
            }

            // 1. Live Battery Wattage, Voltage, Current, Remaining Wh (root\WMI: BatteryStatus)
            bool hasPower = false;
            bool powerOnline = false, charging = false, discharging = false;
            double watts = 0, chargeW = 0, dischargeW = 0, volts = 0, amps = 0, remWh = 0;
            int estRuntimeMin = -1;
            string powerState = "AC / Desktop";
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity, Voltage FROM BatteryStatus"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        hasPower = true;
                        powerOnline = o["PowerOnline"] != null && Convert.ToBoolean(o["PowerOnline"]);
                        charging = o["Charging"] != null && Convert.ToBoolean(o["Charging"]);
                        discharging = o["Discharging"] != null && Convert.ToBoolean(o["Discharging"]);
                        uint cr = o["ChargeRate"] != null ? Convert.ToUInt32(o["ChargeRate"]) : 0;
                        uint dr = o["DischargeRate"] != null ? Convert.ToUInt32(o["DischargeRate"]) : 0;
                        uint rc = o["RemainingCapacity"] != null ? Convert.ToUInt32(o["RemainingCapacity"]) : 0;
                        uint v = o["Voltage"] != null ? Convert.ToUInt32(o["Voltage"]) : 0;

                        chargeW += cr / 1000.0;
                        dischargeW += dr / 1000.0;
                        remWh += rc / 1000.0;
                        if (v > 0 && volts == 0) volts = v / 1000.0;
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
            }
            catch { }

            // 2. High-Precision Thermal Zones (non-Admin! Works across Intel/AMD/Qualcomm laptops)
            var zones = new List<Dictionary<string, object>>();
            double maxTempC = -1, avgTempC = -1, minTempC = -1;
            int throttledZones = 0;
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, Temperature, HighPrecisionTemperature, ThrottleReasons FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        string rawName = (o["Name"] ?? "").ToString().Trim();
                        double hp = o["HighPrecisionTemperature"] != null ? Convert.ToDouble(o["HighPrecisionTemperature"]) : 0;
                        double coarse = o["Temperature"] != null ? Convert.ToDouble(o["Temperature"]) : 0;
                        uint throttle = o["ThrottleReasons"] != null ? Convert.ToUInt32(o["ThrottleReasons"]) : 0;

                        double c = 0;
                        if (hp > 2000) c = (hp / 10.0) - 273.15;
                        else if (coarse > 200) c = coarse - 273.15;
                        else continue;

                        if (c < 5 || c > 125) continue;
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
                if (zones.Count > 0)
                {
                    zones = zones.OrderByDescending(z => Convert.ToDouble(z["tempC"])).ToList();
                    maxTempC = Convert.ToDouble(zones.First()["tempC"]);
                    minTempC = Convert.ToDouble(zones.Last()["tempC"]);
                    avgTempC = Math.Round(zones.Average(z => Convert.ToDouble(z["tempC"])), 1);
                }
            }
            catch { }

            // 3. NVMe / SSD Temperature & Wear (requires Admin on Windows — fails gracefully if non-Admin)
            var ssdTemps = new List<Dictionary<string, object>>();
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, Temperature, TemperatureMax, Wear, PowerOnHours FROM MSFT_StorageReliabilityCounter"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        int t = o["Temperature"] != null ? Convert.ToInt32(o["Temperature"]) : 0;
                        if (t <= 0 || t > 120) continue;
                        ssdTemps.Add(new Dictionary<string, object>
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
            catch { }

            // 4. Optional PowerMeter / Energy Meter (rare, desktop/laptop OEMs)
            double sysPowerMeterW = -1;
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, Power FROM Win32_PerfFormattedData_Counters_PowerMeter"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        double mw = o["Power"] != null ? Convert.ToDouble(o["Power"]) : 0;
                        if (mw > 0) { sysPowerMeterW = Math.Round(mw / 1000.0, 2); break; }
                    }
                }
            }
            catch { }

            var payload = new Dictionary<string, object>
            {
                { "hasPower", hasPower },
                { "powerState", powerState },
                { "powerOnline", powerOnline },
                { "charging", charging },
                { "discharging", discharging },
                { "watts", Math.Round(watts, 2) },
                { "chargeW", Math.Round(chargeW, 2) },
                { "dischargeW", Math.Round(dischargeW, 2) },
                { "volts", Math.Round(volts, 2) },
                { "amps", amps },
                { "remainingWh", Math.Round(remWh, 1) },
                { "estRuntimeMin", estRuntimeMin },
                { "sysPowerMeterW", sysPowerMeterW },
                { "hasTemps", zones.Count > 0 },
                { "maxTempC", maxTempC },
                { "avgTempC", avgTempC },
                { "minTempC", minTempC },
                { "throttledZones", throttledZones },
                { "zoneCount", zones.Count },
                { "zones", zones.Take(20).ToList() },
                { "ssdTemps", ssdTemps }
            };

            lock (_lock)
            {
                _cached = payload;
                _lastPoll = DateTime.UtcNow;
            }
            return payload;
        }
    }
}
