using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

namespace PulseApp
{
    internal static class FunAndPerf
    {
        private static readonly object _benchLock = new object();
        private static bool _benchRunning = false;
        private static string _benchStatus = "Idle";
        private static Dictionary<string, object> _benchResult = null;
        private static readonly object _modeLock = new object();
        private static string _turboMode = "normal"; // normal | turbo | quiet
        private static string _savedPowerGuid = null;
        private static int? _savedBrightness = null;

        private static readonly object _speechLock = new object();
        private static SpeechSynthesizer _synth = null;

        public static string CurrentMode { get { return _turboMode; } }

        // ---- Hardware Deep Specs ----
        public static Dictionary<string, object> GetHardwareSpecs()
        {
            var gpus = new List<string>();
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            string name = (o["Name"] ?? "").ToString().Trim();
                            if (!string.IsNullOrEmpty(name)) gpus.Add(name);
                        }
                    }
                }
            }
            catch { }

            string ramInfo = "Unavailable";
            try
            {
                var sticks = new List<string>();
                double totalGb = 0;
                using (var s = new ManagementObjectSearcher("SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer FROM Win32_PhysicalMemory"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            ulong cap = o["Capacity"] != null ? Convert.ToUInt64(o["Capacity"]) : 0;
                            double gb = Math.Round(cap / (1024.0 * 1024.0 * 1024.0), 0);
                            totalGb += gb;
                            object cfgSpd = o["ConfiguredClockSpeed"] ?? o["Speed"];
                            string spd = cfgSpd != null && Convert.ToInt32(cfgSpd) > 0 ? cfgSpd.ToString() + " MT/s" : "";
                            sticks.Add(gb + " GB" + (string.IsNullOrEmpty(spd) ? "" : " @ " + spd));
                        }
                    }
                }
                if (sticks.Count > 0)
                {
                    var grouped = sticks.GroupBy(x => x).Select(g => g.Count() > 1 ? (g.Count() + " × " + g.Key) : g.Key).ToList();
                    ramInfo = string.Join(" + ", grouped) + (sticks.Count > 1 ? (" (" + totalGb + " GB total)") : "");
                }
            }
            catch { }

            string board = "Unavailable";
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            board = ((o["Manufacturer"] ?? "") + " " + (o["Product"] ?? "")).Trim();
                            break;
                        }
                    }
                }
            }
            catch { }

            string model = "";
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        using (o)
                        {
                            model = ((o["Manufacturer"] ?? "") + " " + (o["Model"] ?? "")).Trim();
                            break;
                        }
                    }
                }
            }
            catch { }

            return new Dictionary<string, object>
            {
                { "gpus", gpus },
                { "ramDetail", ramInfo },
                { "board", board },
                { "model", model },
                { "mode", _turboMode },
                { "os64", Environment.Is64BitOperatingSystem }
            };
        }

        // ---- Performance Modes: Turbo / Quiet / Normal ----
        public static Dictionary<string, object> SetMode(string mode)
        {
            mode = (mode ?? "normal").ToLowerInvariant();
            if (mode != "turbo" && mode != "quiet" && mode != "normal")
                return new Dictionary<string, object> { { "ok", false }, { "mode", _turboMode }, { "message", "Unknown performance mode: " + mode } };

            lock (_modeLock)
            {
                var notes = new List<string>();
                try
                {
                    if (mode == "turbo")
                    {
                        var plans = (List<Dictionary<string, object>>)Controls.GetPowerPlans()["plans"];
                        var active = plans.FirstOrDefault(p => (bool)p["active"]);
                        if (active != null && _savedPowerGuid == null) _savedPowerGuid = active["guid"].ToString();
                        var best = plans.FirstOrDefault(p => p["name"].ToString().IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                             p["name"].ToString().IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                             p["name"].ToString().IndexOf("Best", StringComparison.OrdinalIgnoreCase) >= 0);
                        if (best != null)
                        {
                            var pr = Controls.SetPowerPlan(best["guid"].ToString());
                            if (pr.ContainsKey("ok") && (bool)pr["ok"]) notes.Add("Plan: " + best["name"]);
                        }
                        if (_savedBrightness.HasValue)
                        {
                            var rb = Controls.SetBrightness(_savedBrightness.Value);
                            if (rb.ContainsKey("ok") && (bool)rb["ok"]) notes.Add("Brightness " + _savedBrightness.Value + "%");
                            _savedBrightness = null;
                        }
                        if (CpuControl.SetOverlayKey("performance")) notes.Add("Windows Mode: Best Performance");
                        else notes.Add("Windows Mode unchanged");
                        Controls.SetCaffeine(true, 120);
                        notes.Add("Keep-Awake 2h");
                        var opt = Controls.OptimizeMemory();
                        notes.Add("Freed ~" + opt["freedMb"] + " MB RAM");
                        _turboMode = "turbo";
                        return new Dictionary<string, object> { { "ok", true }, { "mode", _turboMode }, { "message", "TURBO MODE ON (" + string.Join(" · ", notes) + ")" } };
                    }
                    if (mode == "quiet")
                    {
                        if (CpuControl.SetOverlayKey("efficiency")) notes.Add("Windows Mode: Best Efficiency");
                        else notes.Add("Windows Mode unchanged");
                        Controls.SetCaffeine(false, 0);
                        var curBri = Controls.GetBrightness();
                        if (!_savedBrightness.HasValue && curBri != null && curBri.ContainsKey("available") && (bool)curBri["available"])
                        {
                            int bv = Convert.ToInt32(curBri["brightness"]);
                            if (bv > 40) _savedBrightness = bv;
                        }
                        var b = Controls.SetBrightness(40);
                        if (b.ContainsKey("ok") && (bool)b["ok"]) notes.Add("Brightness 40%");
                        var opt = Controls.OptimizeMemory();
                        notes.Add("Freed ~" + opt["freedMb"] + " MB RAM");
                        _turboMode = "quiet";
                        return new Dictionary<string, object> { { "ok", true }, { "mode", _turboMode }, { "message", "QUIET / FOCUS MODE ON (" + string.Join(" · ", notes) + ")" } };
                    }
                    // Normal / Balanced
                    Controls.SetCaffeine(false, 0);
                    notes.Add("Keep-Awake off");
                    if (!string.IsNullOrEmpty(_savedPowerGuid))
                    {
                        var pr = Controls.SetPowerPlan(_savedPowerGuid);
                        if (pr.ContainsKey("ok") && (bool)pr["ok"]) notes.Add("Power plan restored");
                        _savedPowerGuid = null;
                    }
                    if (CpuControl.SetOverlayKey("balanced")) notes.Add("Windows Mode: Balanced");
                    else notes.Add("Windows Mode unchanged");
                    if (_savedBrightness.HasValue)
                    {
                        var rb = Controls.SetBrightness(_savedBrightness.Value);
                        if (rb.ContainsKey("ok") && (bool)rb["ok"]) notes.Add("Brightness " + _savedBrightness.Value + "%");
                        _savedBrightness = null;
                    }
                    _turboMode = "normal";
                    return new Dictionary<string, object> { { "ok", true }, { "mode", _turboMode }, { "message", "BALANCED / NORMAL MODE (" + string.Join(" · ", notes) + ")" } };
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "mode", _turboMode }, { "message", ex.Message } };
                }
            }
        }

        // ---- DNS Speed Race ----
        public static Dictionary<string, object> RunDnsRace()
        {
            var servers = new[]
            {
                new { name = "Cloudflare", ip = "1.1.1.1" },
                new { name = "Google DNS", ip = "8.8.8.8" },
                new { name = "Quad9", ip = "9.9.9.9" },
                new { name = "OpenDNS", ip = "208.67.222.222" },
                new { name = "AdGuard DNS", ip = "94.140.14.14" }
            };
            var results = new List<Dictionary<string, object>>();
            var lockObj = new object();
            Parallel.ForEach(servers, s =>
            {
                var samples = new List<long>();
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        using (var ping = new Ping())
                        {
                            var rep = ping.Send(s.ip, 800);
                            if (rep != null && rep.Status == IPStatus.Success) samples.Add(rep.RoundtripTime);
                        }
                    }
                    catch { }
                }
                double avg = samples.Count > 0 ? Math.Round(samples.Average(), 1) : -1;
                long min = samples.Count > 0 ? samples.Min() : -1;
                lock (lockObj)
                {
                    results.Add(new Dictionary<string, object>
                    {
                        { "name", s.name }, { "ip", s.ip }, { "avgMs", avg }, { "minMs", min }, { "ok", samples.Count > 0 }, { "replies", samples.Count }
                    });
                }
            });
            var ordered = results.OrderBy(r => (bool)r["ok"] ? 0 : 1).ThenBy(r => (double)r["avgMs"]).ToList();
            return new Dictionary<string, object> { { "results", ordered } };
        }

        // ---- Real Hardware Benchmark Suite ----
        public static Dictionary<string, object> StartBenchmark(string kind)
        {
            lock (_benchLock)
            {
                if (_benchRunning) return new Dictionary<string, object> { { "ok", false }, { "message", "A benchmark is already running." } };
                _benchRunning = true;
                _benchStatus = "Running " + kind + " benchmark...";
                _benchResult = null;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var res = new Dictionary<string, object> { { "kind", kind }, { "timestamp", DateTime.Now.ToString("HH:mm:ss") } };

                    if (kind == "cpu" || kind == "all")
                    {
                        lock (_benchLock) _benchStatus = "Running CPU single-core compute test...";
                        double singleMs = RunCpuWorkload(1);
                        int singleScore = (int)Math.Round(1000000.0 / Math.Max(1.0, singleMs));

                        lock (_benchLock) _benchStatus = "Running CPU multi-core test (" + Environment.ProcessorCount + " threads)...";
                        double multiMs = RunCpuWorkload(Environment.ProcessorCount);
                        int multiScore = (int)Math.Round((Environment.ProcessorCount * 1000000.0) / Math.Max(1.0, multiMs));

                        res["cpuSingleMs"] = Math.Round(singleMs, 1);
                        res["cpuSingleScore"] = singleScore;
                        res["cpuMultiMs"] = Math.Round(multiMs, 1);
                        res["cpuMultiScore"] = multiScore;
                        res["cpuScaling"] = Math.Round(multiScore / (double)Math.Max(1, singleScore), 2);
                    }

                    if (kind == "ram" || kind == "all")
                    {
                        lock (_benchLock) _benchStatus = "Measuring RAM sequential bandwidth...";
                        double ramGbps = RunRamBenchmark();
                        res["ramGbps"] = Math.Round(ramGbps, 2);
                    }

                    if (kind == "disk" || kind == "all")
                    {
                        lock (_benchLock) _benchStatus = "Measuring Disk sequential write/read (64 MB)...";
                        double[] wr = RunDiskBenchmark();
                        res["diskWriteMbps"] = Math.Round(wr[0], 1);
                        res["diskReadMbps"] = Math.Round(wr[1], 1);
                    }

                    lock (_benchLock)
                    {
                        _benchResult = res;
                        _benchStatus = "Done";
                        _benchRunning = false;
                    }
                }
                catch (Exception ex)
                {
                    lock (_benchLock)
                    {
                        _benchStatus = "Error: " + ex.Message;
                        _benchRunning = false;
                    }
                }
            });
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> GetBenchmarkStatus()
        {
            lock (_benchLock)
            {
                return new Dictionary<string, object>
                {
                    { "running", _benchRunning },
                    { "status", _benchStatus },
                    { "result", _benchResult }
                };
            }
        }

        private static double RunCpuWorkload(int threads)
        {
            // Prime counting + trig workload per thread
            var sw = Stopwatch.StartNew();
            long sink = 0;
            object l = new object();
            Parallel.For(0, threads, t =>
            {
                int count = 0;
                int limit = 160000;
                for (int n = 2; n <= limit; n++)
                {
                    bool prime = true;
                    int r = (int)Math.Sqrt(n);
                    for (int d = 2; d <= r; d++)
                    {
                        if (n % d == 0) { prime = false; break; }
                    }
                    if (prime) count++;
                }
                lock (l) sink += count;
            });
            sw.Stop();
            if (sink < 0) Console.Write(sink);
            return sw.Elapsed.TotalMilliseconds;
        }

        private static double RunRamBenchmark()
        {
            int sizeBytes = 64 * 1024 * 1024; // 64 MB buffer
            byte[] src = new byte[sizeBytes];
            byte[] dst = new byte[sizeBytes];
            for (int i = 0; i < sizeBytes; i += 4096) src[i] = 42;
            int reps = 16;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < reps; i++)
            {
                Buffer.BlockCopy(src, 0, dst, 0, sizeBytes);
            }
            sw.Stop();
            double totalGb = (double)sizeBytes * reps / (1024.0 * 1024.0 * 1024.0);
            return totalGb / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        }

        private static double[] RunDiskBenchmark()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "pulse-bench-" + Guid.NewGuid().ToString("N") + ".bin");
            int chunk = 1024 * 1024; // 1 MB
            int chunks = 64; // 64 MB
            byte[] buf = new byte[chunk];
            new Random(7).NextBytes(buf);
            double writeMbps = 0, readMbps = 0;
            try
            {
                var swW = Stopwatch.StartNew();
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, chunk, FileOptions.WriteThrough))
                {
                    for (int i = 0; i < chunks; i++) fs.Write(buf, 0, chunk);
                    fs.Flush(true);
                }
                swW.Stop();
                writeMbps = chunks / Math.Max(0.001, swW.Elapsed.TotalSeconds);

                var swR = Stopwatch.StartNew();
                using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.None, chunk, FileOptions.SequentialScan))
                {
                    for (int i = 0; i < chunks; i++) fs.Read(buf, 0, chunk);
                }
                swR.Stop();
                readMbps = chunks / Math.Max(0.001, swR.Elapsed.TotalSeconds);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            return new double[] { writeMbps, readMbps };
        }

        // ---- Voice Synthesizer (Make your PC speak!) ----
        public static Dictionary<string, object> SpeakText(string text, int rate, string voiceName)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new Dictionary<string, object> { { "ok", false }, { "message", "Type something for your PC to say." } };
            if (text.Length > 400) text = text.Substring(0, 400);
            rate = Math.Max(-8, Math.Min(8, rate));

            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_speechLock)
                {
                    try
                    {
                        if (_synth == null) _synth = new SpeechSynthesizer();
                        _synth.SpeakAsyncCancelAll();
                        _synth.Rate = rate;
                        if (!string.IsNullOrEmpty(voiceName))
                        {
                            try { _synth.SelectVoice(voiceName); } catch { }
                        }
                        else
                        {
                            try
                            {
                                var eng = _synth.GetInstalledVoices()
                                    .Where(v => v.Enabled && v.VoiceInfo.Culture != null && v.VoiceInfo.Culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                                    .OrderBy(v => v.VoiceInfo.Culture.Name.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                                    .FirstOrDefault();
                                if (eng != null) _synth.SelectVoice(eng.VoiceInfo.Name);
                            }
                            catch { }
                        }
                        _synth.SpeakAsync(text);
                    }
                    catch { }
                }
            });
            return new Dictionary<string, object> { { "ok", true }, { "message", "Speaking aloud..." } };
        }

        public static Dictionary<string, object> GetVoices()
        {
            var voices = new List<string>();
            try
            {
                using (var s = new SpeechSynthesizer())
                {
                    var installed = s.GetInstalledVoices()
                        .Where(v => v.Enabled)
                        .OrderBy(v => (v.VoiceInfo.Culture != null && v.VoiceInfo.Culture.Name.Equals("en-US", StringComparison.OrdinalIgnoreCase)) ? 0
                                    : (v.VoiceInfo.Culture != null && v.VoiceInfo.Culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ? 1 : 2)
                        .ThenBy(v => v.VoiceInfo.Name);
                    foreach (var v in installed)
                    {
                        voices.Add(v.VoiceInfo.Name);
                    }
                }
            }
            catch { }
            return new Dictionary<string, object> { { "voices", voices } };
        }

        public static Dictionary<string, object> StopSpeech()
        {
            lock (_speechLock)
            {
                try { if (_synth != null) _synth.SpeakAsyncCancelAll(); } catch { }
            }
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> SystemBeep(string kind)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (kind == "fanfare")
                    {
                        Console.Beep(523, 100); Console.Beep(659, 100); Console.Beep(784, 120); Console.Beep(1046, 220);
                    }
                    else if (kind == "coin")
                    {
                        Console.Beep(988, 70); Console.Beep(1319, 200);
                    }
                    else if (kind == "laser")
                    {
                        for (int f = 1400; f >= 300; f -= 180) Console.Beep(f, 25);
                    }
                    else if (kind == "alert")
                    {
                        Console.Beep(880, 90); Thread.Sleep(50); Console.Beep(880, 90);
                    }
                    else
                    {
                        System.Media.SystemSounds.Asterisk.Play();
                    }
                }
                catch { }
            });
            return new Dictionary<string, object> { { "ok", true } };
        }
    }
}
