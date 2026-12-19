using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;

namespace PulseApp
{
    internal static class SpeedTest
    {
        private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pulse");
        private static readonly string HistoryPath = Path.Combine(DataDir, "speedtest-history.json");
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        private static readonly object _lock = new object();
        private static bool _histLoaded = false;
        private static volatile bool _cancel = false;
        private static bool _running = false;

        // Live state
        private static string _state = "idle"; // idle | ping | download | upload | done | cancelled | error
        private static string _phaseLabel = "Ready";
        private static double _progressPct = 0.0;
        private static double _liveMbps = 0.0;
        private static double _pingMs = 0.0;
        private static double _jitterMs = 0.0;
        private static double _downMbps = 0.0;
        private static double _upMbps = 0.0;
        private static double _peakDownMbps = 0.0;
        private static double _peakUpMbps = 0.0;
        private static long _bytesDown = 0;
        private static long _bytesUp = 0;
        private static string _quality = "";
        private static string _server = "Cloudflare Edge";
        private static string _error = "";
        private static List<Dictionary<string, object>> _samples = new List<Dictionary<string, object>>();
        private static List<Dictionary<string, object>> _history = new List<Dictionary<string, object>>();

        // Pre-generated incompressible upload payload (2 MB)
        private static byte[] _uploadPayload = null;

        private const string CfDownBase = "https://speed.cloudflare.com/__down";
        private const string CfUpUrl = "https://speed.cloudflare.com/__up";
        private const string FallbackDownUrl = "https://proof.ovh.net/files/10Mb.dat";

        private static void EnsureHistoryLoaded()
        {
            lock (_lock)
            {
                if (_histLoaded) return;
                _histLoaded = true;
                try
                {
                    if (!File.Exists(HistoryPath)) return;
                    var list = _json.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(HistoryPath));
                    if (list != null) _history = list.Take(10).ToList();
                }
                catch { }
            }
        }

        private static void SaveHistory()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(HistoryPath, _json.Serialize(_history));
            }
            catch { }
        }

        private static byte[] GetUploadPayload()
        {
            lock (_lock)
            {
                if (_uploadPayload == null)
                {
                    var buf = new byte[2 * 1024 * 1024];
                    var rng = new Random(1337);
                    rng.NextBytes(buf);
                    _uploadPayload = buf;
                }
                return _uploadPayload;
            }
        }

        public static Dictionary<string, object> Start()
        {
            EnsureHistoryLoaded();
            lock (_lock)
            {
                if (_running)
                    return new Dictionary<string, object> { { "ok", true }, { "alreadyRunning", true } };

                _running = true;
                _cancel = false;
                _state = "ping";
                _phaseLabel = "Measuring latency & jitter...";
                _progressPct = 3.0;
                _liveMbps = 0.0;
                _pingMs = 0.0;
                _jitterMs = 0.0;
                _downMbps = 0.0;
                _upMbps = 0.0;
                _peakDownMbps = 0.0;
                _peakUpMbps = 0.0;
                _bytesDown = 0;
                _bytesUp = 0;
                _quality = "";
                _server = "Cloudflare Edge";
                _error = "";
                _samples = new List<Dictionary<string, object>>();
            }

            var t = new Thread(RunTestWorker);
            t.IsBackground = true;
            t.Name = "PulseSpeedTest";
            t.Start();

            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> Cancel()
        {
            _cancel = true;
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static Dictionary<string, object> GetStatus()
        {
            EnsureHistoryLoaded();
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    { "running", _running },
                    { "state", _state },
                    { "phaseLabel", _phaseLabel },
                    { "progressPct", Math.Round(_progressPct, 1) },
                    { "liveMbps", Math.Round(_liveMbps, 2) },
                    { "pingMs", Math.Round(_pingMs, 1) },
                    { "jitterMs", Math.Round(_jitterMs, 1) },
                    { "downMbps", Math.Round(_downMbps, 2) },
                    { "upMbps", Math.Round(_upMbps, 2) },
                    { "peakDownMbps", Math.Round(_peakDownMbps, 2) },
                    { "peakUpMbps", Math.Round(_peakUpMbps, 2) },
                    { "downMbTransferred", Math.Round(_bytesDown / (1024.0 * 1024.0), 1) },
                    { "upMbTransferred", Math.Round(_bytesUp / (1024.0 * 1024.0), 1) },
                    { "quality", _quality },
                    { "server", _server },
                    { "error", _error },
                    { "samples", new List<Dictionary<string, object>>(_samples) },
                    { "history", new List<Dictionary<string, object>>(_history) }
                };
            }
        }

        private static void RunTestWorker()
        {
            try
            {
                try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
                if (ServicePointManager.DefaultConnectionLimit < 16)
                    ServicePointManager.DefaultConnectionLimit = 16;
                ServicePointManager.Expect100Continue = false;

                // 1. Latency & Jitter (1 warmup + 6 keep-alive probes)
                string downBase = CfDownBase;
                string popCode = "";
                var rtts = MeasureLatency(CfDownBase + "?bytes=0", out popCode);
                if (rtts.Count == 0 && !_cancel)
                {
                    downBase = "";
                    rtts = MeasureLatency(FallbackDownUrl, out popCode);
                }

                if (_cancel) { FinishCancelled(); return; }
                if (rtts.Count == 0)
                    throw new Exception("Could not reach speed test servers. Check your internet connection.");

                rtts.Sort();
                double medianPing = rtts[rtts.Count / 2];
                double jitterSum = 0.0;
                int jitterPairs = 0;
                for (int i = 1; i < rtts.Count; i++)
                {
                    jitterSum += Math.Abs(rtts[i] - rtts[i - 1]);
                    jitterPairs++;
                }
                double jitter = jitterPairs > 0 ? (jitterSum / jitterPairs) : 0.0;

                lock (_lock)
                {
                    _pingMs = medianPing;
                    _jitterMs = jitter;
                    _server = !string.IsNullOrEmpty(popCode)
                        ? ("Cloudflare Edge (" + popCode + ")")
                        : (downBase.Length > 0 ? "Cloudflare Edge" : "OVH Fallback");
                    _state = "download";
                    _phaseLabel = "Testing download speed (4 streams)...";
                    _progressPct = 18.0;
                }

                // 2. Multi-stream Download (4 streams, 0.7s warmup discarded, ~6.5s steady state)
                double downMbps = RunDownloadPhase(downBase.Length > 0 ? (CfDownBase + "?bytes=25000000") : FallbackDownUrl);
                if (_cancel) { FinishCancelled(); return; }
                if (downMbps <= 0.01 && downBase.Length > 0)
                {
                    lock (_lock) { _server = "OVH Fallback"; _phaseLabel = "Retrying download on fallback server..."; }
                    downMbps = RunDownloadPhase(FallbackDownUrl);
                }
                if (_cancel) { FinishCancelled(); return; }

                lock (_lock)
                {
                    _downMbps = downMbps;
                    _liveMbps = 0.0;
                    _state = "upload";
                    _phaseLabel = "Testing upload speed (3 streams)...";
                    _progressPct = 58.0;
                }

                // 3. Multi-stream Upload (3 streams, 0.7s warmup discarded, ~6.0s steady state)
                double upMbps = RunUploadPhase(CfUpUrl);
                if (_cancel) { FinishCancelled(); return; }

                string qual = GradeConnection(medianPing, jitter, downMbps, upMbps);
                lock (_lock)
                {
                    _upMbps = upMbps;
                    _liveMbps = 0.0;
                    _quality = qual;
                    _progressPct = 100.0;
                    _state = "done";
                    _phaseLabel = "Complete";
                    _running = false;

                    _history.Insert(0, new Dictionary<string, object>
                    {
                        { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) },
                        { "pingMs", Math.Round(medianPing, 1) },
                        { "jitterMs", Math.Round(jitter, 1) },
                        { "downMbps", Math.Round(downMbps, 2) },
                        { "upMbps", Math.Round(upMbps, 2) },
                        { "quality", qual },
                        { "server", _server }
                    });
                    if (_history.Count > 10) _history = _history.Take(10).ToList();
                    SaveHistory();
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _running = false;
                    _state = "error";
                    _phaseLabel = "Test failed";
                    _error = ex.Message;
                }
            }
        }

        private static void FinishCancelled()
        {
            lock (_lock)
            {
                _running = false;
                _state = "cancelled";
                _phaseLabel = "Cancelled";
                _liveMbps = 0.0;
            }
        }

        private static List<double> MeasureLatency(string url, out string popCode)
        {
            popCode = "";
            var rtts = new List<double>();
            bool isTiny = url.Contains("bytes=0");
            for (int i = 0; i < 7 && !_cancel; i++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") + "t=" + Environment.TickCount + "_" + i);
                    req.Method = isTiny ? "GET" : "HEAD";
                    req.KeepAlive = true;
                    req.Timeout = 5000;
                    req.ReadWriteTimeout = 5000;
                    req.Proxy = null;
                    req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);

                    var sw = Stopwatch.StartNew();
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        if (string.IsNullOrEmpty(popCode))
                        {
                            string ray = resp.Headers["CF-Ray"];
                            if (!string.IsNullOrEmpty(ray))
                            {
                                int dash = ray.LastIndexOf('-');
                                if (dash >= 0 && dash + 1 < ray.Length) popCode = ray.Substring(dash + 1).Trim().ToUpperInvariant();
                            }
                        }
                        if (isTiny)
                        {
                            using (var rs = resp.GetResponseStream())
                            {
                                byte[] tmp = new byte[256];
                                while (rs.Read(tmp, 0, tmp.Length) > 0) { }
                            }
                        }
                    }
                    sw.Stop();
                    // Discard first probe (DNS + TLS handshake warmup)
                    if (i >= 1) rtts.Add(sw.Elapsed.TotalMilliseconds);
                    lock (_lock) { _progressPct = 3.0 + ((i + 1) / 7.0) * 14.0; }
                }
                catch { }
            }
            return rtts;
        }

        private static double RunDownloadPhase(string baseUrl)
        {
            const int threads = 4;
            const double warmupSec = 0.7;
            const double totalSec = 7.2;

            long totalBytes = 0;
            long measuredBytes = 0;
            bool inMeasure = false;
            var phaseSw = Stopwatch.StartNew();
            double measureStartSec = 0.0;
            volatile_flag doneFlag = new volatile_flag();
            var workers = new List<Thread>();

            for (int tIdx = 0; tIdx < threads; tIdx++)
            {
                int localIdx = tIdx;
                var w = new Thread(() =>
                {
                    byte[] buf = new byte[65536];
                    int seq = 0;
                    while (!_cancel && !doneFlag.Value)
                    {
                        try
                        {
                            string sep = baseUrl.Contains("?") ? "&" : "?";
                            var req = (HttpWebRequest)WebRequest.Create(baseUrl + sep + "r=" + localIdx + "_" + (seq++) + "_" + Environment.TickCount);
                            req.Method = "GET";
                            req.KeepAlive = true;
                            req.Timeout = 8000;
                            req.ReadWriteTimeout = 8000;
                            req.Proxy = null;
                            req.AutomaticDecompression = DecompressionMethods.None;

                            using (var resp = (HttpWebResponse)req.GetResponse())
                            using (var rs = resp.GetResponseStream())
                            {
                                while (!_cancel && !doneFlag.Value)
                                {
                                    int n = rs.Read(buf, 0, buf.Length);
                                    if (n <= 0) break;
                                    Interlocked.Add(ref totalBytes, n);
                                    if (Volatile.Read(ref inMeasure))
                                        Interlocked.Add(ref measuredBytes, n);
                                }
                            }
                        }
                        catch
                        {
                            Thread.Sleep(60);
                        }
                    }
                });
                w.IsBackground = true;
                workers.Add(w);
                w.Start();
            }

            long lastSampleBytes = 0;
            double lastSampleSec = 0.0;
            double peakMbps = 0.0;
            var windowMbps = new List<double>();

            while (!_cancel && phaseSw.Elapsed.TotalSeconds < totalSec)
            {
                Thread.Sleep(180);
                double elapsed = phaseSw.Elapsed.TotalSeconds;
                long curTot = Interlocked.Read(ref totalBytes);

                if (!inMeasure && elapsed >= warmupSec)
                {
                    measureStartSec = elapsed;
                    Volatile.Write(ref inMeasure, true);
                }

                double dt = elapsed - lastSampleSec;
                long db = curTot - lastSampleBytes;
                if (dt > 0.05)
                {
                    double instMbps = (db * 8.0) / (dt * 1000000.0);
                    if (inMeasure)
                    {
                        windowMbps.Add(instMbps);
                        if (instMbps > peakMbps) peakMbps = instMbps;
                    }
                    lock (_lock)
                    {
                        _liveMbps = instMbps;
                        _bytesDown = curTot;
                        _peakDownMbps = peakMbps;
                        _progressPct = 18.0 + Math.Min(1.0, elapsed / totalSec) * 39.0;
                        _samples.Add(new Dictionary<string, object> { { "phase", "down" }, { "mbps", Math.Round(instMbps, 2) } });
                        if (_samples.Count > 120) _samples.RemoveAt(0);
                    }
                }
                lastSampleBytes = curTot;
                lastSampleSec = elapsed;
            }

            doneFlag.Value = true;
            foreach (var w in workers) { try { w.Join(800); } catch { } }

            double finalElapsed = Math.Max(0.2, phaseSw.Elapsed.TotalSeconds - measureStartSec);
            double steadyMbps = (Interlocked.Read(ref measuredBytes) * 8.0) / (finalElapsed * 1000000.0);
            if (steadyMbps <= 0.05 && totalBytes > 0)
                steadyMbps = (totalBytes * 8.0) / (Math.Max(0.2, phaseSw.Elapsed.TotalSeconds) * 1000000.0);

            return steadyMbps;
        }

        private static double RunUploadPhase(string url)
        {
            const int threads = 3;
            const double warmupSec = 0.7;
            const double totalSec = 6.7;
            byte[] payload = GetUploadPayload();

            long totalBytes = 0;
            long measuredBytes = 0;
            bool inMeasure = false;
            var phaseSw = Stopwatch.StartNew();
            double measureStartSec = 0.0;
            volatile_flag doneFlag = new volatile_flag();
            var workers = new List<Thread>();

            for (int tIdx = 0; tIdx < threads; tIdx++)
            {
                var w = new Thread(() =>
                {
                    const int chunk = 32768;
                    while (!_cancel && !doneFlag.Value)
                    {
                        try
                        {
                            var req = (HttpWebRequest)WebRequest.Create(url);
                            req.Method = "POST";
                            req.ContentType = "application/octet-stream";
                            req.ContentLength = payload.Length;
                            req.KeepAlive = true;
                            req.AllowWriteStreamBuffering = false;
                            req.Timeout = 10000;
                            req.ReadWriteTimeout = 10000;
                            req.Proxy = null;

                            using (var ws = req.GetRequestStream())
                            {
                                int offset = 0;
                                while (!_cancel && !doneFlag.Value && offset < payload.Length)
                                {
                                    int toWrite = Math.Min(chunk, payload.Length - offset);
                                    ws.Write(payload, offset, toWrite);
                                    offset += toWrite;
                                    Interlocked.Add(ref totalBytes, toWrite);
                                    if (Volatile.Read(ref inMeasure))
                                        Interlocked.Add(ref measuredBytes, toWrite);
                                }
                            }
                            if (!_cancel && !doneFlag.Value)
                            {
                                try { using (var resp = (HttpWebResponse)req.GetResponse()) { } } catch { }
                            }
                        }
                        catch
                        {
                            Thread.Sleep(60);
                        }
                    }
                });
                w.IsBackground = true;
                workers.Add(w);
                w.Start();
            }

            long lastSampleBytes = 0;
            double lastSampleSec = 0.0;
            double peakMbps = 0.0;

            while (!_cancel && phaseSw.Elapsed.TotalSeconds < totalSec)
            {
                Thread.Sleep(180);
                double elapsed = phaseSw.Elapsed.TotalSeconds;
                long curTot = Interlocked.Read(ref totalBytes);

                if (!inMeasure && elapsed >= warmupSec)
                {
                    measureStartSec = elapsed;
                    Volatile.Write(ref inMeasure, true);
                }

                double dt = elapsed - lastSampleSec;
                long db = curTot - lastSampleBytes;
                if (dt > 0.05)
                {
                    double instMbps = (db * 8.0) / (dt * 1000000.0);
                    if (inMeasure && instMbps > peakMbps) peakMbps = instMbps;
                    lock (_lock)
                    {
                        _liveMbps = instMbps;
                        _bytesUp = curTot;
                        _peakUpMbps = peakMbps;
                        _progressPct = 58.0 + Math.Min(1.0, elapsed / totalSec) * 41.0;
                        _samples.Add(new Dictionary<string, object> { { "phase", "up" }, { "mbps", Math.Round(instMbps, 2) } });
                        if (_samples.Count > 120) _samples.RemoveAt(0);
                    }
                }
                lastSampleBytes = curTot;
                lastSampleSec = elapsed;
            }

            doneFlag.Value = true;
            foreach (var w in workers) { try { w.Join(800); } catch { } }

            double finalElapsed = Math.Max(0.2, phaseSw.Elapsed.TotalSeconds - measureStartSec);
            double steadyMbps = (Interlocked.Read(ref measuredBytes) * 8.0) / (finalElapsed * 1000000.0);
            if (steadyMbps <= 0.05 && totalBytes > 0)
                steadyMbps = (totalBytes * 8.0) / (Math.Max(0.2, phaseSw.Elapsed.TotalSeconds) * 1000000.0);

            return steadyMbps;
        }

        private class volatile_flag { public volatile bool Value; }

        private static string GradeConnection(double ping, double jitter, double down, double up)
        {
            if (down >= 250 && up >= 50 && ping < 30 && jitter < 10) return "Ultra Fast · 4K/8K";
            if (down >= 100 && up >= 20 && ping < 45) return "Fast · 4K & Gaming";
            if (down >= 25 && up >= 5) return "Good · HD & Calls";
            if (down >= 10) return "Moderate · Browsing";
            return "Slow Connection";
        }
    }
}
