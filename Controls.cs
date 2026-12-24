using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PulseApp
{
    // CoreAudio COM interop for instant master volume & mute control
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), ComImport]
    internal class MMDeviceEnumeratorCom { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out int pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, Guid pguidEventContext);
        int GetMute(out bool pbMute);
    }

    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);
    }

    internal static class Controls
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
        {
            public long IdleTime;
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public uint InterruptCount;
            public uint Reserved;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);

        [DllImport("ntdll.dll", PreserveSig = true)]
        private static extern int NtSuspendProcess(IntPtr processHandle);

        [DllImport("ntdll.dll", PreserveSig = true)]
        private static extern int NtResumeProcess(IntPtr processHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("user32.dll")]
        private static extern bool LockWorkStation();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint PROCESS_SUSPEND_RESUME = 0x0800;
        private const uint ES_CONTINUOUS = 0x80000000;
        private const uint ES_SYSTEM_REQUIRED = 0x00000001;
        private const uint ES_DISPLAY_REQUIRED = 0x00000002;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const int SC_MONITORPOWER = 0xF170;

        // Per-core CPU state
        private static readonly object _coreLock = new object();
        private static long[] _prevCoreIdle = null;
        private static long[] _prevCoreTotal = null;

        // Suspended PIDs tracked by Pulse
        private static readonly object _suspLock = new object();
        private static HashSet<int> _suspendedPids = new HashSet<int>();

        // Caffeine (Keep-Awake) state
        private static readonly object _cafLock = new object();
        private static bool _caffeineActive = false;
        private static DateTime _caffeineUntil = DateTime.MinValue;
        private static bool _caffeineIndefinite = false;
        private static System.Threading.Timer _cafTimer = null;

        // Duplicate scan state
        private static readonly object _dupLock = new object();
        private static bool _dupRunning = false;
        private static string _dupProgress = "Idle";
        private static Dictionary<string, object> _dupResult = null;

        // Ping cache
        private static readonly object _pingLock = new object();
        private static List<Dictionary<string, object>> _lastPings = new List<Dictionary<string, object>>();
        private static DateTime _lastPingAt = DateTime.MinValue;

        private static readonly bool _isElevated = ComputeIsElevated();

        private static bool ComputeIsElevated()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        public static bool IsElevated()
        {
            return _isElevated;
        }

        public static Dictionary<string, object> RelaunchElevated()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath)
                {
                    Verb = "runas",
                    UseShellExecute = true
                };
                Process.Start(psi);
                return new Dictionary<string, object> { { "ok", true }, { "message", "Relaunching SysDeck as Administrator..." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Elevation canceled: " + ex.Message } };
            }
        }

        // ---- Per-Core CPU Heatmap ----
        public static List<double> SamplePerCoreCpu()
        {
            int count = Math.Max(1, Environment.ProcessorCount);
            int structSize = Marshal.SizeOf(typeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
            int bufSize = structSize * count;
            IntPtr buf = Marshal.AllocHGlobal(bufSize);
            var result = new List<double>();
            try
            {
                int retLen;
                int status = NtQuerySystemInformation(8, buf, bufSize, out retLen);
                if (status != 0)
                {
                    for (int i = 0; i < count; i++) result.Add(0);
                    return result;
                }
                long[] idle = new long[count];
                long[] total = new long[count];
                for (int i = 0; i < count; i++)
                {
                    IntPtr ptr = new IntPtr(buf.ToInt64() + i * structSize);
                    var info = (SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION)Marshal.PtrToStructure(ptr, typeof(SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
                    idle[i] = info.IdleTime;
                    total[i] = info.KernelTime + info.UserTime;
                }

                lock (_coreLock)
                {
                    if (_prevCoreIdle == null || _prevCoreIdle.Length != count)
                    {
                        _prevCoreIdle = idle;
                        _prevCoreTotal = total;
                        for (int i = 0; i < count; i++) result.Add(0);
                        return result;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        long dIdle = idle[i] - _prevCoreIdle[i];
                        long dTot = total[i] - _prevCoreTotal[i];
                        double pct = dTot > 0 ? ((double)(dTot - dIdle) / dTot) * 100.0 : 0;
                        if (pct < 0) pct = 0;
                        if (pct > 100) pct = 100;
                        result.Add(Math.Round(pct, 1));
                    }
                    _prevCoreIdle = idle;
                    _prevCoreTotal = total;
                }
            }
            catch
            {
                result.Clear();
                for (int i = 0; i < count; i++) result.Add(0);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            return result;
        }

        // ---- Audio (CoreAudio COM) ----
        private static IAudioEndpointVolume GetVolumeInterface()
        {
            var enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom());
            IMMDevice dev;
            int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out dev); // eRender=0, eMultimedia=1
            if (hr != 0 || dev == null) return null;
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object obj;
            hr = dev.Activate(ref iid, 23, IntPtr.Zero, out obj);
            Marshal.ReleaseComObject(dev);
            Marshal.ReleaseComObject(enumerator);
            if (hr != 0) return null;
            return obj as IAudioEndpointVolume;
        }

        public static Dictionary<string, object> GetAudio()
        {
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return new Dictionary<string, object> { { "available", false } };
                float level;
                bool muted;
                vol.GetMasterVolumeLevelScalar(out level);
                vol.GetMute(out muted);
                Marshal.ReleaseComObject(vol);
                return new Dictionary<string, object>
                {
                    { "available", true },
                    { "volume", (int)Math.Round(level * 100f) },
                    { "muted", muted }
                };
            }
            catch
            {
                return new Dictionary<string, object> { { "available", false } };
            }
        }

        public static Dictionary<string, object> GetAudioTelemetry()
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice dev = null;
            object volObj = null;
            object meterObj = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom());
                int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out dev); // eRender=0, eMultimedia=1
                if (hr != 0 || dev == null)
                    return new Dictionary<string, object> { { "available", false }, { "volume", 0 }, { "muted", false }, { "peak", 0.0 } };

                float level = 0f;
                bool muted = false;
                Guid iidVol = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iidVol, 23, IntPtr.Zero, out volObj) == 0 && volObj is IAudioEndpointVolume)
                {
                    var vol = (IAudioEndpointVolume)volObj;
                    vol.GetMasterVolumeLevelScalar(out level);
                    vol.GetMute(out muted);
                }

                float peak = 0f;
                Guid iidMeter = typeof(IAudioMeterInformation).GUID;
                if (dev.Activate(ref iidMeter, 23, IntPtr.Zero, out meterObj) == 0 && meterObj is IAudioMeterInformation)
                {
                    var meter = (IAudioMeterInformation)meterObj;
                    meter.GetPeakValue(out peak);
                }

                return new Dictionary<string, object>
                {
                    { "available", true },
                    { "volume", (int)Math.Round(level * 100f) },
                    { "muted", muted },
                    { "peak", Math.Round(Math.Max(0.0, Math.Min(1.0, (double)peak)), 3) }
                };
            }
            catch
            {
                return new Dictionary<string, object> { { "available", false }, { "volume", 0 }, { "muted", false }, { "peak", 0.0 } };
            }
            finally
            {
                try { if (meterObj != null) Marshal.ReleaseComObject(meterObj); } catch { }
                try { if (volObj != null) Marshal.ReleaseComObject(volObj); } catch { }
                try { if (dev != null) Marshal.ReleaseComObject(dev); } catch { }
                try { if (enumerator != null) Marshal.ReleaseComObject(enumerator); } catch { }
            }
        }

        public static Dictionary<string, object> SetAudio(int? volumePct, bool? muted)
        {
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return new Dictionary<string, object> { { "ok", false }, { "message", "No audio output device." } };
                if (volumePct.HasValue)
                {
                    float f = Math.Max(0, Math.Min(100, volumePct.Value)) / 100f;
                    vol.SetMasterVolumeLevelScalar(f, Guid.Empty);
                }
                if (muted.HasValue)
                {
                    vol.SetMute(muted.Value, Guid.Empty);
                }
                Marshal.ReleaseComObject(vol);
                var state = GetAudio();
                state["ok"] = true;
                return state;
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        // ---- Brightness (WMI) ----
        public static Dictionary<string, object> GetBrightness()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                using (var col = searcher.Get())
                {
                    foreach (ManagementObject obj in col)
                    {
                        using (obj)
                        {
                            int b = Convert.ToInt32(obj["CurrentBrightness"]);
                            return new Dictionary<string, object> { { "available", true }, { "brightness", b } };
                        }
                    }
                }
            }
            catch { }
            return new Dictionary<string, object> { { "available", false }, { "brightness", 100 } };
        }

        public static Dictionary<string, object> SetBrightness(int level)
        {
            level = Math.Max(5, Math.Min(100, level));
            try
            {
                using (var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods"))
                using (var col = searcher.Get())
                {
                    foreach (ManagementObject obj in col)
                    {
                        using (obj)
                        {
                            obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)level });
                            return new Dictionary<string, object> { { "ok", true }, { "brightness", level } };
                        }
                    }
                }
                return new Dictionary<string, object> { { "ok", false }, { "message", "External monitor brightness not exposed via WMI." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        // ---- Keep-Awake (Caffeine) ----
        public static Dictionary<string, object> GetCaffeine()
        {
            lock (_cafLock)
            {
                if (_caffeineActive && !_caffeineIndefinite && DateTime.UtcNow >= _caffeineUntil)
                {
                    DisableCaffeineInternal();
                }
                int remSec = 0;
                if (_caffeineActive && !_caffeineIndefinite)
                {
                    remSec = Math.Max(0, (int)(_caffeineUntil - DateTime.UtcNow).TotalSeconds);
                }
                return new Dictionary<string, object>
                {
                    { "active", _caffeineActive },
                    { "indefinite", _caffeineIndefinite },
                    { "remainingSec", remSec }
                };
            }
        }

        private static void DisableCaffeineInternal()
        {
            _caffeineActive = false;
            _caffeineIndefinite = false;
            _caffeineUntil = DateTime.MinValue;
            SetThreadExecutionState(ES_CONTINUOUS);
            if (_cafTimer != null) { _cafTimer.Dispose(); _cafTimer = null; }
        }

        public static Dictionary<string, object> SetCaffeine(bool active, int minutes)
        {
            lock (_cafLock)
            {
                if (_cafTimer != null) { _cafTimer.Dispose(); _cafTimer = null; }
                if (!active)
                {
                    DisableCaffeineInternal();
                    var s = GetCaffeine(); s["ok"] = true; s["message"] = "Keep-Awake disabled."; return s;
                }
                _caffeineActive = true;
                SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
                if (minutes <= 0)
                {
                    _caffeineIndefinite = true;
                    _caffeineUntil = DateTime.MaxValue;
                }
                else
                {
                    _caffeineIndefinite = false;
                    _caffeineUntil = DateTime.UtcNow.AddMinutes(minutes);
                    _cafTimer = new System.Threading.Timer(_ =>
                    {
                        lock (_cafLock) DisableCaffeineInternal();
                    }, null, minutes * 60 * 1000, Timeout.Infinite);
                }
                var st = GetCaffeine();
                st["ok"] = true;
                st["message"] = minutes <= 0 ? "Keep-Awake ON (until you turn it off)." : "Keep-Awake ON for " + minutes + " min.";
                return st;
            }
        }

        // ---- Power Plans ----
        public static Dictionary<string, object> GetPowerPlans()
        {
            var plans = new List<Dictionary<string, object>>();
            try
            {
                var psi = new ProcessStartInfo("powercfg.exe", "/list")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        // Format: Power Scheme GUID: <guid>  (<name>) *
                        int idx = line.IndexOf(": ");
                        if (idx < 0 || line.IndexOf('(') < 0) continue;
                        string rest = line.Substring(idx + 2).Trim();
                        int sp = rest.IndexOf(' ');
                        if (sp < 0) continue;
                        string guid = rest.Substring(0, sp).Trim();
                        if (guid.Length < 30) continue;
                        int pOpen = rest.IndexOf('(');
                        int pClose = rest.LastIndexOf(')');
                        string name = (pOpen >= 0 && pClose > pOpen) ? rest.Substring(pOpen + 1, pClose - pOpen - 1) : guid;
                        bool active = line.TrimEnd().EndsWith("*");
                        plans.Add(new Dictionary<string, object>
                        {
                            { "guid", guid }, { "name", name }, { "active", active }
                        });
                    }
                }
            }
            catch { }
            return new Dictionary<string, object> { { "plans", plans } };
        }

        public static Dictionary<string, object> SetPowerPlan(string guid)
        {
            Guid g;
            if (!Guid.TryParse(guid, out g))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid power plan GUID." } };
            try
            {
                var psi = new ProcessStartInfo("powercfg.exe", "/setactive " + g.ToString())
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit(3000);
                    return new Dictionary<string, object> { { "ok", p.ExitCode == 0 }, { "message", p.ExitCode == 0 ? "Power plan switched." : "Could not switch power plan." } };
                }
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
        }

        // ---- System Power & Shortcuts ----
        public static Dictionary<string, object> SystemAction(string action)
        {
            try
            {
                switch (action)
                {
                    case "lock":
                        LockWorkStation();
                        return new Dictionary<string, object> { { "ok", true }, { "message", "PC locked." } };
                    case "monitor_off":
                        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(350); SendMessage(new IntPtr(0xFFFF), WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(2)); });
                        return new Dictionary<string, object> { { "ok", true }, { "message", "Turning display off..." } };
                    case "sleep":
                        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(400); Application.SetSuspendState(PowerState.Suspend, false, false); });
                        return new Dictionary<string, object> { { "ok", true }, { "message", "Entering sleep mode..." } };
                    case "taskmgr": Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); break;
                    case "devmgmt": Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true }); break;
                    case "services": Process.Start(new ProcessStartInfo("services.msc") { UseShellExecute = true }); break;
                    case "terminal": Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true }); break;
                    case "win_update": Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true }); break;
                    case "win_sound": Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); break;
                    case "win_startup": Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); break;
                    case "win_net": Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true }); break;
                    case "win_power": Process.Start(new ProcessStartInfo("ms-settings:powersleep") { UseShellExecute = true }); break;
                    case "battery_report":
                        string reportPath = Path.Combine(Path.GetTempPath(), "pulse-battery-report.html");
                        var psi = new ProcessStartInfo("powercfg.exe", "/batteryreport /output \"" + reportPath + "\"")
                        {
                            UseShellExecute = false, CreateNoWindow = true
                        };
                        using (var p = Process.Start(psi)) { p.WaitForExit(8000); }
                        if (File.Exists(reportPath))
                        {
                            Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
                            return new Dictionary<string, object> { { "ok", true }, { "message", "Battery health report generated & opened." } };
                        }
                        return new Dictionary<string, object> { { "ok", false }, { "message", "Battery report unavailable on this device." } };
                    default:
                        return new Dictionary<string, object> { { "ok", false }, { "message", "Unknown action: " + action } };
                }
                return new Dictionary<string, object> { { "ok", true }, { "message", "Launched " + action + "." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        // ---- RAM Working Set Optimizer ----
        public static Dictionary<string, object> OptimizeMemory()
        {
            long beforeBytes = 0;
            try
            {
                var mem = new Native.MEMORYSTATUSEX();
                Native.GlobalMemoryStatusEx(mem);
                beforeBytes = (long)(mem.ullTotalPhys - mem.ullAvailPhys);
            }
            catch { }

            int trimmed = 0;
            int myPid = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id <= 4 || p.Id == myPid) continue;
                    if (EmptyWorkingSet(p.Handle)) trimmed++;
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            Thread.Sleep(250);
            long afterBytes = beforeBytes;
            try
            {
                var mem2 = new Native.MEMORYSTATUSEX();
                Native.GlobalMemoryStatusEx(mem2);
                afterBytes = (long)(mem2.ullTotalPhys - mem2.ullAvailPhys);
            }
            catch { }
            long freed = Math.Max(0, beforeBytes - afterBytes);
            double freedMb = Math.Round(freed / (1024.0 * 1024.0), 0);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "trimmedCount", trimmed },
                { "freedMb", freedMb },
                { "message", string.Format("Trimmed {0} processes — reclaimed ~{1} MB working set.", trimmed, freedMb) }
            };
        }

        // ---- Live Ping / Latency Monitor ----
        public static List<Dictionary<string, object>> GetPings()
        {
            lock (_pingLock)
            {
                if ((DateTime.UtcNow - _lastPingAt).TotalSeconds < 2.2 && _lastPings.Count > 0)
                    return _lastPings;
            }
            var targets = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Cloudflare", "1.1.1.1"),
                new KeyValuePair<string, string>("Google DNS", "8.8.8.8")
            };
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var gw in ni.GetIPProperties().GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        {
                            targets.Insert(0, new KeyValuePair<string, string>("Gateway", gw.Address.ToString()));
                            break;
                        }
                    }
                    if (targets.Count >= 3) break;
                }
            }
            catch { }

            var results = new List<Dictionary<string, object>>();
            foreach (var t in targets)
            {
                long ms = -1;
                bool ok = false;
                try
                {
                    using (var ping = new Ping())
                    {
                        var reply = ping.Send(t.Value, 900);
                        if (reply != null && reply.Status == IPStatus.Success)
                        {
                            ms = reply.RoundtripTime;
                            ok = true;
                        }
                    }
                }
                catch { }
                results.Add(new Dictionary<string, object>
                {
                    { "label", t.Key }, { "host", t.Value }, { "ms", ms }, { "ok", ok }
                });
            }
            lock (_pingLock)
            {
                _lastPings = results;
                _lastPingAt = DateTime.UtcNow;
            }
            return results;
        }

        // ---- Advanced Process Controls ----
        public static bool IsSuspendedByPulse(int pid)
        {
            lock (_suspLock) return _suspendedPids.Contains(pid);
        }

        public static Dictionary<string, object> SetProcessPriority(int pid, string level)
        {
            try
            {
                ProcessPriorityClass cls;
                switch ((level ?? "").ToLowerInvariant())
                {
                    case "idle": cls = ProcessPriorityClass.Idle; break;
                    case "belownormal": cls = ProcessPriorityClass.BelowNormal; break;
                    case "normal": cls = ProcessPriorityClass.Normal; break;
                    case "abovenormal": cls = ProcessPriorityClass.AboveNormal; break;
                    case "high": cls = ProcessPriorityClass.High; break;
                    default: return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid priority level." } };
                }
                using (var p = Process.GetProcessById(pid))
                {
                    p.PriorityClass = cls;
                    return new Dictionary<string, object> { { "ok", true }, { "message", "Set " + p.ProcessName + " priority to " + cls + "." } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Failed (may need Admin): " + ex.Message } };
            }
        }

        public static Dictionary<string, object> SuspendResumeProcess(int pid, bool suspend)
        {
            if (pid <= 4 || pid == Process.GetCurrentProcess().Id)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Cannot suspend this process." } };

            IntPtr h = OpenProcess(PROCESS_SUSPEND_RESUME, false, pid);
            if (h == IntPtr.Zero)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Access denied (process may be elevated)." } };
            try
            {
                int st = suspend ? NtSuspendProcess(h) : NtResumeProcess(h);
                if (st == 0)
                {
                    lock (_suspLock)
                    {
                        if (suspend) _suspendedPids.Add(pid);
                        else _suspendedPids.Remove(pid);
                    }
                    return new Dictionary<string, object> { { "ok", true }, { "suspended", suspend }, { "message", suspend ? "Process frozen (PID " + pid + ")." : "Process resumed (PID " + pid + ")." } };
                }
                return new Dictionary<string, object> { { "ok", false }, { "message", "NT status 0x" + st.ToString("X") } };
            }
            finally { CloseHandle(h); }
        }

        public static Dictionary<string, object> KillProcessTree(int pid)
        {
            if (pid <= 4 || pid == Process.GetCurrentProcess().Id)
                return new Dictionary<string, object> { { "ok", false }, { "message", "Cannot terminate this process." } };
            try
            {
                var psi = new ProcessStartInfo("taskkill.exe", "/PID " + pid + " /T /F")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var errSb = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) errSb.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (p.WaitForExit(5000)) p.WaitForExit();
                    else { try { p.Kill(); } catch { } }
                    string err = errSb.ToString();
                    return new Dictionary<string, object>
                    {
                        { "ok", p.ExitCode == 0 },
                        { "message", p.ExitCode == 0 ? "Terminated process tree for PID " + pid + "." : (string.IsNullOrWhiteSpace(err) ? "Failed to kill tree." : err.Trim()) }
                    };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        public static Dictionary<string, object> GetProcessDetails(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    string path = "", prio = "Normal", started = "", cmdLine = "";
                    int parentPid = 0, handles = 0, threads = 0;
                    double wsMb = 0, privMb = 0;
                    try { path = p.MainModule.FileName; } catch { }
                    try { prio = p.PriorityClass.ToString(); } catch { }
                    try { started = p.StartTime.ToString("yyyy-MM-dd HH:mm:ss"); } catch { }
                    try { handles = p.HandleCount; } catch { }
                    try { threads = p.Threads.Count; } catch { }
                    try { wsMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1); } catch { }
                    try { privMb = Math.Round(p.PrivateMemorySize64 / (1024.0 * 1024.0), 1); } catch { }

                    try
                    {
                        using (var searcher = new ManagementObjectSearcher("SELECT CommandLine, ParentProcessId FROM Win32_Process WHERE ProcessId = " + pid))
                        using (var col = searcher.Get())
                        {
                            foreach (ManagementObject obj in col)
                            {
                                using (obj)
                                {
                                    cmdLine = obj["CommandLine"] != null ? obj["CommandLine"].ToString() : "";
                                    parentPid = obj["ParentProcessId"] != null ? Convert.ToInt32(obj["ParentProcessId"]) : 0;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }

                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "pid", pid },
                        { "name", p.ProcessName },
                        { "title", p.MainWindowTitle ?? "" },
                        { "path", path },
                        { "cmdLine", cmdLine },
                        { "parentPid", parentPid },
                        { "priority", prio },
                        { "started", started },
                        { "handles", handles },
                        { "threads", threads },
                        { "workingSetMb", wsMb },
                        { "privateMb", privMb },
                        { "suspended", IsSuspendedByPulse(pid) }
                    };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        // ---- Startup Apps Manager ----
        private static bool IsStartupApproved(RegistryKey hive, string subPath, string name)
        {
            try
            {
                using (var key = hive.OpenSubKey(subPath))
                {
                    if (key == null) return true;
                    byte[] val = key.GetValue(name) as byte[];
                    if (val == null || val.Length < 1) return true;
                    return val[0] != 0x03 && val[0] != 0x01; // 0x02 / 0x06 enabled, 0x03 disabled
                }
            }
            catch { return true; }
        }

        public static Dictionary<string, object> GetStartupApps()
        {
            var items = new List<Dictionary<string, object>>();
            ReadRunKey(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU", "Current User", items);
            ReadRunKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM", "All Users", items);

            // User Startup folder
            try
            {
                string folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (Directory.Exists(folder))
                {
                    foreach (var f in Directory.GetFiles(folder))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext == ".ini") continue;
                        bool disabled = ext == ".pulsedisabled";
                        items.Add(new Dictionary<string, object>
                        {
                            { "name", disabled ? Path.GetFileNameWithoutExtension(f) : Path.GetFileName(f) },
                            { "command", f },
                            { "scope", "FOLDER" },
                            { "scopeLabel", "Startup Folder" },
                            { "enabled", !disabled },
                            { "keyName", f }
                        });
                    }
                }
            }
            catch { }

            return new Dictionary<string, object> { { "items", items.OrderBy(i => i["name"].ToString(), StringComparer.OrdinalIgnoreCase).ToList() } };
        }

        private static void ReadRunKey(RegistryKey hive, string runPath, string approvedPath, string scope, string label, List<Dictionary<string, object>> items)
        {
            try
            {
                using (var key = hive.OpenSubKey(runPath))
                {
                    if (key == null) return;
                    foreach (var name in key.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        string cmd = (key.GetValue(name) ?? "").ToString();
                        bool enabled = IsStartupApproved(hive, approvedPath, name);
                        items.Add(new Dictionary<string, object>
                        {
                            { "name", name },
                            { "command", cmd },
                            { "scope", scope },
                            { "scopeLabel", label },
                            { "enabled", enabled },
                            { "keyName", name }
                        });
                    }
                }
            }
            catch { }
        }

        public static Dictionary<string, object> ToggleStartupApp(string scope, string keyName, bool enable)
        {
            try
            {
                if (scope == "FOLDER")
                {
                    string startupDir = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Startup));
                    if (!startupDir.EndsWith(Path.DirectorySeparatorChar.ToString())) startupDir += Path.DirectorySeparatorChar;
                    string fullKey = string.IsNullOrEmpty(keyName) ? "" : Path.GetFullPath(keyName);
                    if (string.IsNullOrEmpty(fullKey) || !fullKey.StartsWith(startupDir, StringComparison.OrdinalIgnoreCase))
                        return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid startup folder entry path." } };
                    string parentDir = Path.GetDirectoryName(fullKey) ?? "";
                    if (!parentDir.EndsWith(Path.DirectorySeparatorChar.ToString())) parentDir += Path.DirectorySeparatorChar;
                    if (!string.Equals(parentDir, startupDir, StringComparison.OrdinalIgnoreCase))
                        return new Dictionary<string, object> { { "ok", false }, { "message", "Startup folder entry must be directly inside the Startup folder." } };

                    if (enable && fullKey.EndsWith(".pulsedisabled", StringComparison.OrdinalIgnoreCase))
                    {
                        string orig = fullKey.Substring(0, fullKey.Length - ".pulsedisabled".Length);
                        File.Move(fullKey, orig);
                    }
                    else if (!enable && File.Exists(fullKey))
                    {
                        File.Move(fullKey, fullKey + ".pulsedisabled");
                    }
                    return new Dictionary<string, object> { { "ok", true }, { "message", enable ? "Startup shortcut enabled." : "Startup shortcut disabled." } };
                }

                RegistryKey hive = scope == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                string approvedPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
                using (var key = hive.CreateSubKey(approvedPath))
                {
                    if (key == null) return new Dictionary<string, object> { { "ok", false }, { "message", "Cannot open StartupApproved key." } };
                    byte[] data = new byte[12];
                    data[0] = (byte)(enable ? 0x02 : 0x03);
                    if (!enable)
                    {
                        long ft = DateTime.UtcNow.ToFileTimeUtc();
                        BitConverter.GetBytes(ft).CopyTo(data, 4);
                    }
                    key.SetValue(keyName, data, RegistryValueKind.Binary);
                }
                return new Dictionary<string, object> { { "ok", true }, { "message", (enable ? "Enabled " : "Disabled ") + keyName + " at startup." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", "Failed (HKLM entries need Admin): " + ex.Message } };
            }
        }

        // ---- Windows Services Controller ----
        public static Dictionary<string, object> GetServices(string filter, string stateFilter)
        {
            var items = new List<Dictionary<string, object>>();
            try
            {
                foreach (var sc in ServiceController.GetServices())
                {
                    try
                    {
                        string st = sc.Status.ToString();
                        if (!string.IsNullOrEmpty(stateFilter) && stateFilter != "ALL" && !st.Equals(stateFilter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.IsNullOrEmpty(filter))
                        {
                            if (sc.ServiceName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                                sc.DisplayName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                        }
                        string startType = "";
                        try { startType = sc.StartType.ToString(); } catch { }
                        items.Add(new Dictionary<string, object>
                        {
                            { "name", sc.ServiceName },
                            { "displayName", sc.DisplayName },
                            { "status", st },
                            { "startType", startType },
                            { "canStop", sc.CanStop }
                        });
                    }
                    catch { }
                    finally { try { sc.Dispose(); } catch { } }
                }
            }
            catch { }
            var ordered = items
                .OrderBy(i => i["status"].ToString() == "Running" ? 0 : 1)
                .ThenBy(i => i["displayName"].ToString(), StringComparer.OrdinalIgnoreCase)
                .Take(200)
                .ToList();
            return new Dictionary<string, object> { { "isAdmin", IsElevated() }, { "items", ordered } };
        }

        public static Dictionary<string, object> ControlService(string name, string action)
        {
            try
            {
                using (var sc = new ServiceController(name))
                {
                    if (action == "start")
                    {
                        if (sc.Status == ServiceControllerStatus.Running)
                            return new Dictionary<string, object> { { "ok", true }, { "message", name + " is already running." } };
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                        return new Dictionary<string, object> { { "ok", true }, { "message", "Started " + sc.DisplayName + "." } };
                    }
                    if (action == "stop")
                    {
                        if (sc.Status == ServiceControllerStatus.Stopped)
                            return new Dictionary<string, object> { { "ok", true }, { "message", name + " is already stopped." } };
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                        return new Dictionary<string, object> { { "ok", true }, { "message", "Stopped " + sc.DisplayName + "." } };
                    }
                    if (action == "restart")
                    {
                        if (sc.Status == ServiceControllerStatus.Running)
                        {
                            sc.Stop();
                            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                        }
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                        return new Dictionary<string, object> { { "ok", true }, { "message", "Restarted " + sc.DisplayName + "." } };
                    }
                }
                return new Dictionary<string, object> { { "ok", false }, { "message", "Unknown service action." } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", (IsElevated() ? "" : "Needs Administrator — click 'Run as Admin' in sidebar. ") + ex.Message } };
            }
        }

        // ---- Duplicate File Finder ----
        public static void StartDuplicateScan(string rootPath)
        {
            lock (_dupLock)
            {
                if (_dupRunning) return;
                _dupRunning = true;
                _dupProgress = "Grouping files by size...";
                _dupResult = null;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    var bySize = new Dictionary<long, List<string>>();
                    var stack = new Stack<string>();
                    stack.Push(Path.GetFullPath(rootPath).TrimEnd('\\'));
                    int scanned = 0;

                    while (stack.Count > 0 && sw.ElapsedMilliseconds < 25000)
                    {
                        string cur = stack.Pop();
                        try
                        {
                            foreach (var f in Directory.GetFiles(cur))
                            {
                                try
                                {
                                    var fi = new FileInfo(f);
                                    if (fi.Length < 4096) continue; // skip tiny <4KB files
                                    List<string> list;
                                    if (!bySize.TryGetValue(fi.Length, out list))
                                    {
                                        list = new List<string>();
                                        bySize[fi.Length] = list;
                                    }
                                    list.Add(fi.FullName);
                                    scanned++;
                                }
                                catch { }
                            }
                        }
                        catch { }
                        try
                        {
                            foreach (var d in Directory.GetDirectories(cur))
                            {
                                try
                                {
                                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                                    stack.Push(d);
                                }
                                catch { }
                            }
                        }
                        catch { }
                    }

                    var candidates = bySize.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Key * (kv.Value.Count - 1)).ToList();
                    lock (_dupLock) _dupProgress = "Hashing " + candidates.Count + " potential duplicate size groups...";

                    var dupGroups = new List<Dictionary<string, object>>();
                    long wastedBytes = 0;

                    foreach (var kv in candidates)
                    {
                        if (sw.ElapsedMilliseconds > 30000) break;
                        var byHash = new Dictionary<string, List<string>>();
                        foreach (var path in kv.Value)
                        {
                            try
                            {
                                string hash = ComputeQuickHash(path, kv.Key);
                                List<string> g;
                                if (!byHash.TryGetValue(hash, out g)) { g = new List<string>(); byHash[hash] = g; }
                                g.Add(path);
                            }
                            catch { }
                        }
                        foreach (var hg in byHash.Where(x => x.Value.Count >= 2))
                        {
                            long waste = kv.Key * (hg.Value.Count - 1);
                            wastedBytes += waste;
                            dupGroups.Add(new Dictionary<string, object>
                            {
                                { "sizeBytes", kv.Key },
                                { "sizeText", FormatBytesStatic(kv.Key) },
                                { "wasteBytes", waste },
                                { "wasteText", FormatBytesStatic(waste) },
                                { "files", hg.Value }
                            });
                        }
                    }

                    dupGroups = dupGroups.OrderByDescending(g => (long)g["wasteBytes"]).Take(40).ToList();
                    lock (_dupLock)
                    {
                        _dupResult = new Dictionary<string, object>
                        {
                            { "root", rootPath },
                            { "scannedFiles", scanned },
                            { "groupCount", dupGroups.Count },
                            { "wastedBytes", wastedBytes },
                            { "wastedText", FormatBytesStatic(wastedBytes) },
                            { "elapsedMs", sw.ElapsedMilliseconds },
                            { "groups", dupGroups }
                        };
                        _dupRunning = false;
                        _dupProgress = "Done";
                    }
                }
                catch (Exception ex)
                {
                    lock (_dupLock) { _dupRunning = false; _dupProgress = "Error: " + ex.Message; }
                }
            });
        }

        public static Dictionary<string, object> GetDuplicateStatus()
        {
            lock (_dupLock)
            {
                return new Dictionary<string, object>
                {
                    { "running", _dupRunning },
                    { "progress", _dupProgress },
                    { "result", _dupResult }
                };
            }
        }

        private static string ComputeQuickHash(string path, long size)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (size <= 1024 * 1024)
                {
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                }
                byte[] sample = new byte[128 * 1024];
                int n1 = fs.Read(sample, 0, 65536);
                fs.Seek(-65536, SeekOrigin.End);
                int n2 = fs.Read(sample, 65536, 65536);
                return BitConverter.ToString(sha.ComputeHash(sample, 0, n1 + n2)).Replace("-", "") + "_" + size;
            }
        }

        private static string FormatBytesStatic(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.0") + " MB";
            return (mb / 1024.0).ToString("0.00") + " GB";
        }
    }
}
