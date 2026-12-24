using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace PulseApp
{
    /// <summary>
    /// Self-contained in-process hardware sensor bridge.
    /// Loads embedded LibreHardwareMonitorLib (and its tiny managed dependencies) from Pulse.exe resources
    /// via AppDomain.AssemblyResolve so Pulse remains a SINGLE standalone portable .exe with ZERO external apps.
    /// Uses the signed PawnIO kernel driver when elevated for direct Intel/AMD MSR die temps, GPU temps/clocks,
    /// NVMe temperatures, and fan RPMs. Gracefully falls back when non-Admin or on unsupported architectures (ARM64).
    /// </summary>
    internal static class HardwareBridge
    {
        private static readonly object _lock = new object();
        private static bool _resolverInstalled = false;
        private static bool _initAttempted = false;
        private static bool _available = false;
        private static string _status = "not_initialized";
        private static object _computer = null;
        private static Type _computerType = null;
        private static PropertyInfo _propHardware = null;
        private static MethodInfo _methClose = null;
        private static DateTime _lastPoll = DateTime.MinValue;
        private static HardwareSnapshot _cached = new HardwareSnapshot();
        private static readonly Dictionary<string, Assembly> _loadedAsm = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        private sealed class MemberCache
        {
            public MethodInfo UpdateMethod;
            public PropertyInfo NameProp;
            public PropertyInfo HardwareTypeProp;
            public PropertyInfo SensorsProp;
            public PropertyInfo SubHardwareProp;
            public PropertyInfo ValueProp;
            public PropertyInfo SensorTypeProp;
        }
        private static readonly Dictionary<Type, MemberCache> _memberCache = new Dictionary<Type, MemberCache>();

        private static MemberCache GetMembers(Type t)
        {
            MemberCache mc;
            if (!_memberCache.TryGetValue(t, out mc))
            {
                mc = new MemberCache
                {
                    UpdateMethod = t.GetMethod("Update", Type.EmptyTypes),
                    NameProp = t.GetProperty("Name"),
                    HardwareTypeProp = t.GetProperty("HardwareType"),
                    SensorsProp = t.GetProperty("Sensors"),
                    SubHardwareProp = t.GetProperty("SubHardware"),
                    ValueProp = t.GetProperty("Value"),
                    SensorTypeProp = t.GetProperty("SensorType")
                };
                _memberCache[t] = mc;
            }
            return mc;
        }

        internal class HardwareSnapshot
        {
            public bool Available;
            public string Status = "unavailable";
            public List<Dictionary<string, object>> Temps = new List<Dictionary<string, object>>();
            public List<Dictionary<string, object>> Fans = new List<Dictionary<string, object>>();
            public double CpuClockMhz = 0;
            public double GpuClockMhz = 0;
            public double CpuPowerW = 0;
            public double CpuCoresPowerW = 0;
            public double DramPowerW = 0;
            public double PlatformPowerW = 0;
            public double GpuPowerW = 0;
            public bool GpuPowerIsIntegrated = false;
            public string GpuHwName = "";
        }

        public static void InstallResolver()
        {
            lock (_lock)
            {
                if (_resolverInstalled) return;
                _resolverInstalled = true;
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string shortName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(shortName)) return null;

                lock (_lock)
                {
                    Assembly existing;
                    if (_loadedAsm.TryGetValue(shortName, out existing)) return existing;
                }

                string resName = "Pulse.lib." + shortName + ".dll";
                var self = Assembly.GetExecutingAssembly();
                using (var s = self.GetManifestResourceStream(resName))
                {
                    if (s == null) return null;
                    byte[] data;
                    if (s.CanSeek && s.Length >= 0 && s.Length <= int.MaxValue)
                    {
                        int len = (int)s.Length;
                        data = new byte[len];
                        int offset = 0;
                        while (offset < len)
                        {
                            int n = s.Read(data, offset, len - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                        if (offset != len)
                        {
                            Array.Resize(ref data, offset);
                        }
                    }
                    else
                    {
                        using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            data = ms.ToArray();
                        }
                    }
                    var asm = Assembly.Load(data);
                    lock (_lock) { _loadedAsm[shortName] = asm; }
                    return asm;
                }
            }
            catch
            {
                return null;
            }
        }

        private static void EnsureInitialized()
        {
            lock (_lock)
            {
                if (_initAttempted) return;
                _initAttempted = true;
                InstallResolver();

                try
                {
                    // Skip gracefully on ARM64 Windows where x86/x64 MSR/PawnIO isn't applicable
                    string arch = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432")
                        ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
                    if (arch.Contains("ARM"))
                    {
                        _status = "arm64_skipped";
                        return;
                    }

                    Assembly lhmAsm = Assembly.Load("LibreHardwareMonitorLib");
                    if (lhmAsm == null)
                    {
                        _status = "lib_missing";
                        return;
                    }

                    _computerType = lhmAsm.GetType("LibreHardwareMonitor.Hardware.Computer");
                    if (_computerType == null)
                    {
                        _status = "type_missing";
                        return;
                    }

                    object comp = Activator.CreateInstance(_computerType);
                    bool isAdmin = Controls.IsElevated();
                    SetBoolProp(_computerType, comp, "IsCpuEnabled", true);
                    SetBoolProp(_computerType, comp, "IsGpuEnabled", true);
                    SetBoolProp(_computerType, comp, "IsStorageEnabled", true);
                    if (isAdmin)
                    {
                        SetBoolProp(_computerType, comp, "IsMotherboardEnabled", true);
                        SetBoolProp(_computerType, comp, "IsControllerEnabled", true);
                    }

                    MethodInfo methOpen = _computerType.GetMethod("Open", Type.EmptyTypes);
                    _methClose = _computerType.GetMethod("Close", Type.EmptyTypes);
                    _propHardware = _computerType.GetProperty("Hardware");

                    if (methOpen == null || _propHardware == null)
                    {
                        _status = "api_mismatch";
                        return;
                    }

                    methOpen.Invoke(comp, null);
                    _computer = comp;
                    _available = true;
                    _status = "ok";
                }
                catch (Exception ex)
                {
                    _available = false;
                    _status = "err: " + ex.Message;
                }
            }
        }

        private static void SetBoolProp(Type t, object target, string name, bool value)
        {
            var p = t.GetProperty(name);
            if (p != null && p.CanWrite) p.SetValue(target, value, null);
        }

        public static HardwareSnapshot Poll()
        {
            EnsureInitialized();
            lock (_lock)
            {
                if (!_available || _computer == null)
                    return new HardwareSnapshot { Available = false, Status = _status };

                if ((DateTime.UtcNow - _lastPoll).TotalMilliseconds < 1400)
                    return _cached;

                _lastPoll = DateTime.UtcNow;
                var snap = new HardwareSnapshot { Available = true, Status = "ok" };

                try
                {
                    var hwList = _propHardware.GetValue(_computer, null) as System.Collections.IEnumerable;
                    if (hwList != null)
                    {
                        foreach (var hw in hwList)
                        {
                            if (hw == null) continue;
                            ReadHardwareNode(hw, snap, 0);
                        }
                    }
                    snap.Temps = snap.Temps
                        .OrderByDescending(z => Convert.ToDouble(z["tempC"]))
                        .ToList();
                }
                catch (Exception ex)
                {
                    snap.Status = "poll_err: " + ex.Message;
                }

                _cached = snap;
                return snap;
            }
        }

        private static void ReadHardwareNode(object hw, HardwareSnapshot snap, int depth)
        {
            if (hw == null || depth > 2) return;
            try
            {
                Type ht = hw.GetType();
                MemberCache hm = GetMembers(ht);
                if (hm.UpdateMethod != null) hm.UpdateMethod.Invoke(hw, null);

                string hwName = (hm.NameProp != null ? (hm.NameProp.GetValue(hw, null) ?? "") : "").ToString().Trim();
                string hwType = (hm.HardwareTypeProp != null ? (hm.HardwareTypeProp.GetValue(hw, null) ?? "") : "").ToString();

                var sensors = (hm.SensorsProp != null ? hm.SensorsProp.GetValue(hw, null) : null) as System.Collections.IEnumerable;
                if (sensors != null)
                {
                    foreach (var s in sensors)
                    {
                        if (s == null) continue;
                        MemberCache sm = GetMembers(s.GetType());
                        object valObj = sm.ValueProp != null ? sm.ValueProp.GetValue(s, null) : null;
                        if (valObj == null) continue;
                        double val = Convert.ToDouble(valObj);
                        if (double.IsNaN(val) || double.IsInfinity(val)) continue;

                        string sType = (sm.SensorTypeProp != null ? (sm.SensorTypeProp.GetValue(s, null) ?? "") : "").ToString();
                        string sName = (sm.NameProp != null ? (sm.NameProp.GetValue(s, null) ?? "") : "").ToString().Trim();

                        if (sType == "Temperature")
                        {
                            if (val < 18.0 || val > 125.0) continue;
                            if (sName.IndexOf("Distance to TjMax", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            if (sName.IndexOf("Warning Temperature", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            if (sName.IndexOf("Critical Temperature", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            if (sName.IndexOf("Threshold", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            if (sName.IndexOf("Temperature Limit", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            string label = sName;
                            if (hwType.IndexOf("Storage", StringComparison.OrdinalIgnoreCase) >= 0 && !string.IsNullOrEmpty(hwName))
                                label = "SSD · " + sName;
                            else if (hwType.IndexOf("Gpu", StringComparison.OrdinalIgnoreCase) >= 0 && sName.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) < 0)
                                label = "GPU · " + sName;

                            snap.Temps.Add(new Dictionary<string, object>
                            {
                                { "name", label },
                                { "rawName", hwName + " / " + sName },
                                { "tempC", Math.Round(val, 1) },
                                { "throttle", 0 }
                            });
                        }
                        else if (sType == "Fan" && val >= 0 && val < 15000)
                        {
                            snap.Fans.Add(new Dictionary<string, object>
                            {
                                { "name", string.IsNullOrEmpty(sName) ? "Fan" : sName },
                                { "rpm", Math.Round(val, 0) }
                            });
                        }
                        else if (sType == "Clock" && val > 50 && val < 10000)
                        {
                            if (hwType.IndexOf("Gpu", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                (sName.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0 || snap.GpuClockMhz == 0))
                            {
                                if (val > snap.GpuClockMhz) snap.GpuClockMhz = Math.Round(val, 0);
                            }
                            else if (hwType.IndexOf("Cpu", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                     sName.IndexOf("Bus", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                if (val > snap.CpuClockMhz) snap.CpuClockMhz = Math.Round(val, 0);
                            }
                        }
                        else if (sType == "Power" && val > 0.05 && val < 500)
                        {
                            if (hwType.IndexOf("Cpu", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                if (sName.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                                    snap.CpuPowerW = Math.Round(val, 2);
                                else if (sName.IndexOf("Cores", StringComparison.OrdinalIgnoreCase) >= 0)
                                    snap.CpuCoresPowerW = Math.Round(val, 2);
                                else if (sName.IndexOf("Memory", StringComparison.OrdinalIgnoreCase) >= 0 || sName.IndexOf("DRAM", StringComparison.OrdinalIgnoreCase) >= 0)
                                    snap.DramPowerW = Math.Round(val, 2);
                                else if (sName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 || sName.IndexOf("PSYS", StringComparison.OrdinalIgnoreCase) >= 0)
                                    snap.PlatformPowerW = Math.Round(val, 2);
                            }
                            else if (hwType.IndexOf("Gpu", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                bool isInt = hwType.IndexOf("GpuIntel", StringComparison.OrdinalIgnoreCase) >= 0 && hwName.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) < 0;
                                if (hwType.IndexOf("GpuIntel", StringComparison.OrdinalIgnoreCase) >= 0 && (hwName.IndexOf("140T", StringComparison.OrdinalIgnoreCase) >= 0 || hwName.IndexOf("130T", StringComparison.OrdinalIgnoreCase) >= 0 || hwName.IndexOf("Iris", StringComparison.OrdinalIgnoreCase) >= 0 || hwName.IndexOf("UHD", StringComparison.OrdinalIgnoreCase) >= 0 || hwName.IndexOf("Intel(R) Graphics", StringComparison.OrdinalIgnoreCase) >= 0))
                                    isInt = true;
                                if (hwType.IndexOf("GpuAmd", StringComparison.OrdinalIgnoreCase) >= 0 && hwName.IndexOf("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) >= 0)
                                    isInt = true;
                                if (val > snap.GpuPowerW)
                                {
                                    snap.GpuPowerW = Math.Round(val, 2);
                                    snap.GpuPowerIsIntegrated = isInt;
                                    snap.GpuHwName = hwName;
                                }
                            }
                        }
                    }
                }

                var subHw = (hm.SubHardwareProp != null ? hm.SubHardwareProp.GetValue(hw, null) : null) as System.Collections.IEnumerable;
                if (subHw != null)
                {
                    foreach (var sh in subHw)
                        ReadHardwareNode(sh, snap, depth + 1);
                }
            }
            catch { }
        }

        public static void Shutdown()
        {
            lock (_lock)
            {
                try
                {
                    if (_computer != null && _methClose != null)
                        _methClose.Invoke(_computer, null);
                }
                catch { }
                _computer = null;
                _available = false;
            }
        }
    }
}
