using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PulseApp
{
    internal static class CpuControl
    {
        // ---- powrprof.dll P/Invoke (locale-independent, universal across Windows 10/11 laptops) ----
        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveOverlayScheme(ref Guid overlaySchemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint dcValueIndex);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static readonly Guid SUB_PROCESSOR   = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        private static readonly Guid PROCTHROTTLEMIN = new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c");
        private static readonly Guid PROCTHROTTLEMAX = new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec");
        private static readonly Guid PERFEPP         = new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
        private static readonly Guid PERFBOOSTMODE   = new Guid("be337238-0d82-4146-a960-4f3749d470c7");
        private static readonly Guid CPMINCORES      = new Guid("0cc5b647-c1df-4637-891a-dec35c318583");
        private static readonly Guid SYSCOOLPOL      = new Guid("94d3a615-a899-4ac5-ae2b-e4d8f634367f");

        private static readonly Guid OVERLAY_EFFICIENCY  = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        private static readonly Guid OVERLAY_BALANCED    = new Guid("00000000-0000-0000-0000-000000000000");
        private static readonly Guid OVERLAY_PERFORMANCE = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");

        private static readonly object _lock = new object();
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private static readonly string BackupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsePro");
        private static readonly string BackupPath = Path.Combine(BackupDir, "cpu-backup.json");

        private static readonly Dictionary<string, Guid> SettingMap = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
        {
            { "minState", PROCTHROTTLEMIN },
            { "maxState", PROCTHROTTLEMAX },
            { "epp", PERFEPP },
            { "boostMode", PERFBOOSTMODE },
            { "minCores", CPMINCORES },
            { "cooling", SYSCOOLPOL }
        };

        private static string OverlayGuidToKey(Guid g)
        {
            if (g == OVERLAY_EFFICIENCY) return "efficiency";
            if (g == OVERLAY_PERFORMANCE) return "performance";
            if (g == OVERLAY_BALANCED) return "balanced";
            return "unknown";
        }

        private static string OverlayKeyToLabel(string key)
        {
            switch (key)
            {
                case "efficiency": return "Best Power Efficiency";
                case "performance": return "Best Performance";
                case "balanced": return "Balanced";
                default: return "Custom";
            }
        }

        private static bool TryKeyToOverlayGuid(string key, out Guid g)
        {
            string k = (key ?? "").ToLowerInvariant();
            if (k == "efficiency" || k == "eco" || k == "battery") { g = OVERLAY_EFFICIENCY; return true; }
            if (k == "balanced" || k == "normal") { g = OVERLAY_BALANCED; return true; }
            if (k == "performance" || k == "turbo" || k == "best") { g = OVERLAY_PERFORMANCE; return true; }
            g = OVERLAY_BALANCED;
            return false;
        }

        private static bool GetActiveScheme(out Guid scheme)
        {
            scheme = Guid.Empty;
            IntPtr ptr = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero) return false;
                scheme = (Guid)Marshal.PtrToStructure(ptr, typeof(Guid));
                return true;
            }
            catch { return false; }
            finally
            {
                if (ptr != IntPtr.Zero) LocalFree(ptr);
            }
        }

        private static string ReadRegistryOverlay(bool ac)
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"))
                {
                    if (key == null) return "balanced";
                    object val = key.GetValue(ac ? "ActiveOverlayAcPowerScheme" : "ActiveOverlayDcPowerScheme");
                    if (val == null) return "balanced";
                    Guid g;
                    if (Guid.TryParse(val.ToString(), out g)) return OverlayGuidToKey(g);
                }
            }
            catch { }
            return "balanced";
        }

        private static int ReadIndex(Guid scheme, Guid setting, bool ac)
        {
            try
            {
                Guid s = scheme;
                Guid sub = SUB_PROCESSOR;
                Guid st = setting;
                uint val;
                uint rc = ac
                    ? PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref st, out val)
                    : PowerReadDCValueIndex(IntPtr.Zero, ref s, ref sub, ref st, out val);
                if (rc == 0) return (int)val;
            }
            catch { }
            return -1;
        }

        private static bool WriteIndex(Guid scheme, Guid setting, bool ac, uint val)
        {
            Guid s = scheme;
            Guid sub = SUB_PROCESSOR;
            Guid st = setting;
            uint rc = ac
                ? PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref st, val)
                : PowerWriteDCValueIndex(IntPtr.Zero, ref s, ref sub, ref st, val);
            return rc == 0;
        }

        private static void ApplyActiveScheme(Guid scheme)
        {
            Guid s = scheme;
            PowerSetActiveScheme(IntPtr.Zero, ref s);
        }

        private static Dictionary<string, object> ReadProfile(Guid scheme, bool ac)
        {
            return new Dictionary<string, object>
            {
                { "minState", ReadIndex(scheme, PROCTHROTTLEMIN, ac) },
                { "maxState", ReadIndex(scheme, PROCTHROTTLEMAX, ac) },
                { "epp", ReadIndex(scheme, PERFEPP, ac) },
                { "boostMode", ReadIndex(scheme, PERFBOOSTMODE, ac) },
                { "minCores", ReadIndex(scheme, CPMINCORES, ac) },
                { "cooling", ReadIndex(scheme, SYSCOOLPOL, ac) },
                { "overlay", ReadRegistryOverlay(ac) }
            };
        }

        public static string GetCurrentOverlayKey()
        {
            try
            {
                Guid act;
                if (PowerGetActualOverlayScheme(out act) == 0) return OverlayGuidToKey(act);
            }
            catch { }
            bool onAc = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
            return ReadRegistryOverlay(onAc);
        }

        public static bool SetOverlayKey(string key)
        {
            Guid g;
            if (!TryKeyToOverlayGuid(key, out g)) return false;
            try
            {
                return PowerSetActiveOverlayScheme(ref g) == 0;
            }
            catch { return false; }
        }

        // ---- Safe backup snapshot before Pulse's first mutation ----
        private static void EnsureBackupSaved(Guid scheme)
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(BackupPath)) return;
                    Directory.CreateDirectory(BackupDir);
                    var snap = new Dictionary<string, object>
                    {
                        { "savedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                        { "scheme", scheme.ToString() },
                        { "ac", ReadProfile(scheme, true) },
                        { "dc", ReadProfile(scheme, false) }
                    };
                    File.WriteAllText(BackupPath, _json.Serialize(snap));
                }
                catch { }
            }
        }

        // ---- Detect vendor performance app (read-only whitelist; never pokes private drivers/IPC) ----
        public static Dictionary<string, object> DetectOemApp()
        {
            var candidates = new[]
            {
                new { id = "honor", name = "HONOR PC Manager", path = @"C:\Program Files\HONOR\PCManager\PCManager.exe", hotkey = "Fn + P", note = "Controls HONOR firmware Turbo / Smart mode (requires AC power & battery >20%)." },
                new { id = "huawei", name = "Huawei PC Manager", path = @"C:\Program Files\Huawei\PCManager\PCManager.exe", hotkey = "Fn + P", note = "Controls Huawei firmware Performance / Balanced mode (requires AC power)." },
                new { id = "ghelper", name = "G-Helper", path = @"C:\Program Files\G-Helper\GHelper.exe", hotkey = "Fn + F5", note = "Vendor thermal/power mode utility for ASUS laptops." },
                new { id = "armoury", name = "ASUS Armoury Crate", path = @"C:\Program Files\ASUS\Armoury Crate Service\ArmouryCrate.exe", hotkey = "Fn + F5", note = "Controls ASUS firmware Silent / Performance / Turbo profiles." },
                new { id = "dell", name = "Dell Power Manager", path = @"C:\Program Files\Dell\Power Manager\DPMApp.exe", hotkey = "", note = "Controls Dell thermal management profiles." }
            };
            foreach (var c in candidates)
            {
                if (File.Exists(c.path))
                {
                    return new Dictionary<string, object>
                    {
                        { "found", true },
                        { "id", c.id },
                        { "name", c.name },
                        { "hotkey", c.hotkey },
                        { "note", c.note }
                    };
                }
            }
            return new Dictionary<string, object> { { "found", false } };
        }

        public static Dictionary<string, object> OpenOemApp()
        {
            var info = DetectOemApp();
            if (!(bool)info["found"])
                return new Dictionary<string, object> { { "ok", false }, { "message", "No vendor performance utility detected." } };

            string id = info["id"].ToString();
            string path = null;
            switch (id)
            {
                case "honor": path = @"C:\Program Files\HONOR\PCManager\PCManager.exe"; break;
                case "huawei": path = @"C:\Program Files\Huawei\PCManager\PCManager.exe"; break;
                case "ghelper": path = @"C:\Program Files\G-Helper\GHelper.exe"; break;
                case "armoury": path = @"C:\Program Files\ASUS\Armoury Crate Service\ArmouryCrate.exe"; break;
                case "dell": path = @"C:\Program Files\Dell\Power Manager\DPMApp.exe"; break;
            }
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Vendor app path no longer available." } };

            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return new Dictionary<string, object> { { "ok", true }, { "message", "Opened " + info["name"] + "." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Failed to open " + info["name"] + ": " + ex.Message } };
            }
        }

        public static Dictionary<string, object> GetState()
        {
            Guid scheme;
            if (!GetActiveScheme(out scheme))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not read active Windows power scheme." } };

            bool onAc = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
            string configuredOverlay = GetCurrentOverlayKey();
            string effectiveOverlay = configuredOverlay;
            try
            {
                Guid eff;
                if (PowerGetEffectiveOverlayScheme(out eff) == 0) effectiveOverlay = OverlayGuidToKey(eff);
            }
            catch { }

            var ac = ReadProfile(scheme, true);
            var dc = ReadProfile(scheme, false);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "onAc", onAc },
                { "schemeGuid", scheme.ToString() },
                { "configuredOverlay", configuredOverlay },
                { "configuredOverlayLabel", OverlayKeyToLabel(configuredOverlay) },
                { "effectiveOverlay", effectiveOverlay },
                { "effectiveOverlayLabel", OverlayKeyToLabel(effectiveOverlay) },
                { "energySaverActive", effectiveOverlay != configuredOverlay },
                { "hasBackup", File.Exists(BackupPath) },
                { "ac", ac },
                { "dc", dc },
                { "oem", DetectOemApp() }
            };
        }

        public static Dictionary<string, object> SetOverlay(string key)
        {
            Guid scheme;
            if (GetActiveScheme(out scheme)) EnsureBackupSaved(scheme);

            if (!SetOverlayKey(key))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Windows rejected power mode change." } };

            var st = GetState();
            string k = (key ?? "").ToLowerInvariant();
            string normalized;
            Guid dummy;
            if (TryKeyToOverlayGuid(k, out dummy)) normalized = OverlayGuidToKey(dummy);
            else normalized = k;
            st["message"] = "Windows Power Mode set to " + OverlayKeyToLabel(normalized) + (st.ContainsKey("energySaverActive") && (bool)st["energySaverActive"] ? " (Energy Saver is currently overriding effective mode)." : ".");
            return st;
        }

        public static Dictionary<string, object> SetSetting(string target, string key, int value)
        {
            Guid scheme;
            if (!GetActiveScheme(out scheme))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not read active power scheme." } };

            Guid settingGuid;
            if (!SettingMap.TryGetValue(key ?? "", out settingGuid))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Unknown CPU setting: " + key } };

            bool ac = string.Equals(target, "ac", StringComparison.OrdinalIgnoreCase);
            int clamped = value;
            string label = key;

            if (key.Equals("minState", StringComparison.OrdinalIgnoreCase))
            {
                clamped = Math.Max(0, Math.Min(100, value));
                int curMax = ReadIndex(scheme, PROCTHROTTLEMAX, ac);
                if (curMax >= 10 && clamped > curMax) clamped = curMax;
                label = "Min CPU State";
            }
            else if (key.Equals("maxState", StringComparison.OrdinalIgnoreCase))
            {
                clamped = Math.Max(10, Math.Min(100, value));
                int curMin = ReadIndex(scheme, PROCTHROTTLEMIN, ac);
                if (curMin >= 0 && curMin > clamped) WriteIndex(scheme, PROCTHROTTLEMIN, ac, (uint)clamped);
                label = "Max CPU State";
            }
            else if (key.Equals("epp", StringComparison.OrdinalIgnoreCase))
            {
                clamped = Math.Max(0, Math.Min(100, value));
                label = "Energy Perf Preference";
            }
            else if (key.Equals("minCores", StringComparison.OrdinalIgnoreCase))
            {
                clamped = Math.Max(0, Math.Min(100, value));
                label = "Core Parking Min Cores";
            }
            else if (key.Equals("boostMode", StringComparison.OrdinalIgnoreCase))
            {
                clamped = Math.Max(0, Math.Min(6, value));
                label = "Boost Mode";
            }
            else if (key.Equals("cooling", StringComparison.OrdinalIgnoreCase))
            {
                clamped = value == 1 ? 1 : 0;
                label = "Cooling Policy";
            }

            EnsureBackupSaved(scheme);
            if (!WriteIndex(scheme, settingGuid, ac, (uint)clamped))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Windows refused to update " + label + " on this device." } };

            ApplyActiveScheme(scheme);
            var st = GetState();
            st["message"] = string.Format("{0} ({1}) updated to {2}.", label, ac ? "Plugged-in" : "Battery", clamped);
            return st;
        }

        public static Dictionary<string, object> ApplyPreset(string target, string preset)
        {
            Guid scheme;
            if (!GetActiveScheme(out scheme))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not read active power scheme." } };

            EnsureBackupSaved(scheme);
            bool ac = string.Equals(target, "ac", StringComparison.OrdinalIgnoreCase);
            bool onAc = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
            string p = (preset ?? "balanced").ToLowerInvariant();

            uint minS = 5, maxS = 100, epp = ac ? 14u : 42u, boost = 1, cores = ac ? 75u : 25u, cool = ac ? 1u : 0u;
            string ov = "balanced";
            string label = "Balanced";

            if (p == "eco" || p == "quiet")
            {
                minS = 5; maxS = 70; epp = 75; boost = 0; cores = 15; cool = 0;
                ov = "efficiency"; label = "Eco / Cool";
            }
            else if (p == "max" || p == "turbo" || p == "performance")
            {
                minS = 5; maxS = 100; epp = 0; boost = 2; cores = 100; cool = 1;
                ov = "performance"; label = "Max Speed";
            }

            // Apply overlay BEFORE writing processor indices because Windows 11
            // asynchronously overwrites PERFEPP when changing overlay schemes.
            bool overlayOk = true;
            if (ac == onAc)
            {
                string prevOv = GetCurrentOverlayKey();
                overlayOk = SetOverlayKey(ov);
                if (overlayOk && !string.Equals(prevOv, ov, StringComparison.OrdinalIgnoreCase))
                    System.Threading.Thread.Sleep(350);
            }

            int okCount = 0;
            if (WriteIndex(scheme, PROCTHROTTLEMIN, ac, minS)) okCount++;
            if (WriteIndex(scheme, PROCTHROTTLEMAX, ac, maxS)) okCount++;
            if (WriteIndex(scheme, PERFEPP, ac, epp)) okCount++;
            if (WriteIndex(scheme, PERFBOOSTMODE, ac, boost)) okCount++;
            if (WriteIndex(scheme, CPMINCORES, ac, cores)) okCount++;
            if (WriteIndex(scheme, SYSCOOLPOL, ac, cool)) okCount++;
            ApplyActiveScheme(scheme);

            // Guard against late async overlay write clobbering PERFEPP
            if (ReadIndex(scheme, PERFEPP, ac) != (int)epp)
            {
                WriteIndex(scheme, PERFEPP, ac, epp);
                ApplyActiveScheme(scheme);
            }

            var st = GetState();
            if (okCount == 0 && (!overlayOk || ac != onAc))
            {
                st["ok"] = false;
                st["message"] = "Windows refused to apply " + label + " settings on this device.";
            }
            else if (okCount < 6)
            {
                st["message"] = string.Format("Applied {0} CPU profile to {1} ({2}/6 settings accepted).", label, ac ? "Plugged-in" : "Battery", okCount);
            }
            else
            {
                st["message"] = string.Format("Applied {0} CPU profile to {1}.", label, ac ? "Plugged-in" : "Battery");
            }
            return st;
        }

        public static Dictionary<string, object> RestoreBackup()
        {
            Guid scheme;
            if (!GetActiveScheme(out scheme))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Could not read active power scheme." } };

            lock (_lock)
            {
                if (!File.Exists(BackupPath))
                    return new Dictionary<string, object> { { "ok", false }, { "message", "No saved original CPU snapshot found yet." } };

                try
                {
                    var snap = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(BackupPath));
                    // Restore overlay first and let Windows finish applying it before restoring PERFEPP.
                    bool onAc = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
                    var side = snap.ContainsKey(onAc ? "ac" : "dc") ? snap[onAc ? "ac" : "dc"] as Dictionary<string, object> : null;
                    if (side != null && side.ContainsKey("overlay") && side["overlay"] != null)
                    {
                        string prevOv = GetCurrentOverlayKey();
                        string targetOv = side["overlay"].ToString();
                        if (SetOverlayKey(targetOv) && !string.Equals(prevOv, targetOv, StringComparison.OrdinalIgnoreCase))
                            System.Threading.Thread.Sleep(350);
                    }

                    RestoreSide(scheme, snap.ContainsKey("ac") ? snap["ac"] as Dictionary<string, object> : null, true);
                    RestoreSide(scheme, snap.ContainsKey("dc") ? snap["dc"] as Dictionary<string, object> : null, false);
                    ApplyActiveScheme(scheme);
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Restore failed: " + ex.Message } };
                }
            }

            var st = GetState();
            st["message"] = "Restored original Windows CPU settings.";
            return st;
        }

        private static void RestoreSide(Guid scheme, Dictionary<string, object> d, bool ac)
        {
            if (d == null) return;
            foreach (var kv in SettingMap)
            {
                object raw;
                if (d.TryGetValue(kv.Key, out raw) && raw != null)
                {
                    int v;
                    if (int.TryParse(raw.ToString(), out v) && v >= 0)
                        WriteIndex(scheme, kv.Value, ac, (uint)v);
                }
            }
        }
    }
}
