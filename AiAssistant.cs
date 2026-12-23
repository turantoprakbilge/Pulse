using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PulseApp
{
    internal static class AiAssistant
    {
        private static readonly object _pathLock = new object();
        private static string _cachedAgyPath = null;
        private static List<Dictionary<string, object>> _cachedModels = null;
        private static DateTime _modelsCachedAt = DateTime.MinValue;
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer() { MaxJsonLength = 8 * 1024 * 1024 };
        private static DateTime _settingsLastWriteUtc = DateTime.MinValue;
        private static string _cachedDefaultModel = "CLI default";

        private static string ReadDefaultModel()
        {
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string settingsPath = Path.Combine(profile, ".gemini", "antigravity-cli", "settings.json");
                if (File.Exists(settingsPath))
                {
                    DateTime lwt = File.GetLastWriteTimeUtc(settingsPath);
                    lock (_pathLock)
                    {
                        if (lwt == _settingsLastWriteUtc && !string.IsNullOrEmpty(_cachedDefaultModel))
                            return _cachedDefaultModel;
                    }
                    var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsPath, Encoding.UTF8));
                    object mv;
                    if (d != null && d.TryGetValue("model", out mv) && mv != null)
                    {
                        string ms = mv.ToString().Trim();
                        if (!string.IsNullOrEmpty(ms))
                        {
                            lock (_pathLock)
                            {
                                _settingsLastWriteUtc = lwt;
                                _cachedDefaultModel = ms;
                            }
                            return ms;
                        }
                    }
                    lock (_pathLock)
                    {
                        _settingsLastWriteUtc = lwt;
                        _cachedDefaultModel = "CLI default";
                    }
                }
            }
            catch { }
            return "CLI default";
        }

        private static bool IsSafeModelId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 80) return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.';
                if (!ok) return false;
            }
            return true;
        }

        public static Dictionary<string, object> GetModels()
        {
            string agyPath = ResolveAgyPath();
            string defaultModel = ReadDefaultModel();
            if (string.IsNullOrEmpty(agyPath) || !File.Exists(agyPath))
            {
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "available", false },
                    { "defaultModel", defaultModel },
                    { "models", new List<Dictionary<string, object>>() }
                };
            }

            lock (_pathLock)
            {
                if (_cachedModels != null && _cachedModels.Count > 0 && (DateTime.UtcNow - _modelsCachedAt).TotalMinutes < 5)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "available", true },
                        { "defaultModel", defaultModel },
                        { "models", _cachedModels }
                    };
                }
            }

            var list = new List<Dictionary<string, object>>();
            try
            {
                var psi = new ProcessStartInfo(agyPath, "models")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        var outSb = new StringBuilder();
                        var errSb = new StringBuilder();
                        proc.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                        proc.ErrorDataReceived += (s, e) => { if (e.Data != null) errSb.AppendLine(e.Data); };
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        if (proc.WaitForExit(15000)) proc.WaitForExit();
                        else { try { proc.Kill(); } catch { } }
                        string outText = outSb.ToString();
                        string[] lines = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (string raw in lines)
                        {
                            string line = raw.Trim();
                            int tab = line.IndexOf('\t');
                            if (tab <= 0) continue;
                            string id = line.Substring(0, tab).Trim();
                            string label = line.Substring(tab + 1).Trim();
                            if (IsSafeModelId(id) && !string.IsNullOrEmpty(label))
                            {
                                list.Add(new Dictionary<string, object> { { "id", id }, { "label", label } });
                            }
                        }
                    }
                }
            }
            catch { }

            if (list.Count > 0)
            {
                lock (_pathLock)
                {
                    _cachedModels = list;
                    _modelsCachedAt = DateTime.UtcNow;
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "available", true },
                { "defaultModel", defaultModel },
                { "models", list }
            };
        }

        private static string GetDefaultAgyPath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) return "";
            return Path.Combine(
                local,
                "Microsoft",
                "WinGet",
                "Packages",
                "Google.AntigravityCLI_Microsoft.Winget.Source_8wekyb3d8bbwe",
                "agy.exe"
            );
        }

        public static string ResolveAgyPath()
        {
            lock (_pathLock)
            {
                if (!string.IsNullOrEmpty(_cachedAgyPath) && File.Exists(_cachedAgyPath))
                    return _cachedAgyPath;

                string def = GetDefaultAgyPath();
                if (!string.IsNullOrEmpty(def) && File.Exists(def))
                {
                    _cachedAgyPath = def;
                    return _cachedAgyPath;
                }

                // Scan WinGet Packages folder for any Antigravity CLI version
                try
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string pkgs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                    if (Directory.Exists(pkgs))
                    {
                        string[] dirs = Directory.GetDirectories(pkgs, "Google.AntigravityCLI*");
                        foreach (string d in dirs)
                        {
                            string candidate = Path.Combine(d, "agy.exe");
                            if (File.Exists(candidate))
                            {
                                _cachedAgyPath = candidate;
                                return _cachedAgyPath;
                            }
                        }
                    }
                }
                catch { }

                // Fallback: where.exe agy
                try
                {
                    var psi = new ProcessStartInfo("where.exe", "agy")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p != null)
                        {
                            var outSb = new StringBuilder();
                            p.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                            p.ErrorDataReceived += (s, e) => { };
                            p.BeginOutputReadLine();
                            p.BeginErrorReadLine();
                            if (p.WaitForExit(4000)) p.WaitForExit();
                            else { try { p.Kill(); } catch { } }
                            string outText = outSb.ToString();
                            string[] lines = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (string line in lines)
                            {
                                string s = line.Trim();
                                if (!string.IsNullOrEmpty(s) && File.Exists(s))
                                {
                                    _cachedAgyPath = s;
                                    return _cachedAgyPath;
                                }
                            }
                        }
                    }
                }
                catch { }

                return null;
            }
        }

        public static Dictionary<string, object> GetStatus()
        {
            string p = ResolveAgyPath();
            bool ok = !string.IsNullOrEmpty(p) && File.Exists(p);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "available", ok },
                { "path", ok ? Path.GetFileName(p) : "" },
                { "defaultModel", ReadDefaultModel() },
                { "engine", "Local Antigravity (agy)" }
            };
        }

        private static string QuoteArg(string arg)
        {
            if (arg == null) return "\"\"";
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) == -1)
                return arg;

            var sb = new StringBuilder();
            sb.Append('"');
            int i = 0;
            while (i < arg.Length)
            {
                int backslashes = 0;
                while (i < arg.Length && arg[i] == '\\')
                {
                    backslashes++;
                    i++;
                }
                if (i == arg.Length)
                {
                    sb.Append('\\', backslashes * 2);
                    break;
                }
                if (arg[i] == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(arg[i]);
                }
                i++;
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= maxLen ? s : s.Substring(0, maxLen);
        }

        private static string BuildPrompt(Dictionary<string, object> body)
        {
            string question = "";
            object qObj;
            if (body != null && body.TryGetValue("question", out qObj) && qObj != null)
                question = qObj.ToString().Trim();

            string screenContext = "";
            object scObj;
            if (body != null && body.TryGetValue("screenContext", out scObj) && scObj != null)
                screenContext = _json.Serialize(scObj);

            string snapshot = "";
            object snObj;
            if (body != null && body.TryGetValue("telemetrySnapshot", out snObj) && snObj != null)
                snapshot = snObj is string ? snObj.ToString() : _json.Serialize(snObj);

            var histSb = new StringBuilder();
            object hObj;
            if (body != null && body.TryGetValue("history", out hObj) && hObj is System.Collections.IEnumerable && !(hObj is string))
            {
                var items = new List<Dictionary<string, object>>();
                foreach (object item in (System.Collections.IEnumerable)hObj)
                {
                    var d = item as Dictionary<string, object>;
                    if (d != null) items.Add(d);
                }
                int start = items.Count > 6 ? items.Count - 6 : 0;
                for (int i = start; i < items.Count; i++)
                {
                    var d = items[i];
                    object rObj, tObj;
                    string role = (d.TryGetValue("role", out rObj) && rObj != null && rObj.ToString() == "assistant") ? "ASSISTANT" : "USER";
                    string txt = (d.TryGetValue("text", out tObj) && tObj != null) ? tObj.ToString() : "";
                    histSb.AppendLine(role + ": " + Truncate(txt, 550));
                }
            }

            string serverMeta = "Host=" + Environment.MachineName
                + " | OS=" + Program.GetRealOsVersion()
                + " | LogicalCores=" + Environment.ProcessorCount
                + " | 64BitOS=" + Environment.Is64BitOperatingSystem;

            var pb = new StringBuilder();
            pb.AppendLine("You are SysDeck Copilot, a razor-sharp Windows laptop hardware & diagnostics assistant running 100% locally via Antigravity CLI (agy.exe).");
            pb.AppendLine("Answer the user's question clearly, concisely, and accurately using ONLY the live SysDeck telemetry snapshot below.");
            pb.AppendLine("If a metric or detail is missing from the snapshot, say so honestly instead of guessing. Format with crisp Markdown bullets and bold numbers/names. Do NOT output JSON.");
            pb.AppendLine("Suggest concrete, safe next actions the user can click inside SysDeck (e.g., Free RAM, Quiet Mode, ProBalance, Throttle, Check Driver Hub, Inspect Process) when relevant.");
            pb.AppendLine();
            pb.AppendLine("=== HOST ===");
            pb.AppendLine(serverMeta);
            if (!string.IsNullOrEmpty(screenContext))
            {
                pb.AppendLine("Screen Context: " + Truncate(screenContext, 600));
            }
            pb.AppendLine();
            pb.AppendLine("=== LIVE SYSDECK TELEMETRY ===");
            pb.AppendLine(Truncate(snapshot, 10000));
            if (histSb.Length > 0)
            {
                pb.AppendLine();
                pb.AppendLine("=== RECENT CHAT ===");
                pb.AppendLine(histSb.ToString().TrimEnd());
            }
            pb.AppendLine();
            pb.AppendLine("=== USER QUESTION ===");
            pb.AppendLine(Truncate(question, 1000));

            return Truncate(pb.ToString(), 14500);
        }

        private static string RunAgyPrompt(string prompt, int timeoutSec, string model)
        {
            string agyPath = ResolveAgyPath();
            if (string.IsNullOrEmpty(agyPath))
                throw new InvalidOperationException("Local agy.exe not found. Install Google Antigravity CLI or add it to PATH.");

            var argSb = new StringBuilder();
            argSb.Append(QuoteArg("-p")).Append(' ').Append(QuoteArg(prompt));
            if (!string.IsNullOrEmpty(model) && IsSafeModelId(model))
            {
                argSb.Append(' ').Append(QuoteArg("--model")).Append(' ').Append(QuoteArg(model));
            }
            argSb.Append(' ').Append(QuoteArg("--disable-slash-commands"))
                 .Append(' ').Append(QuoteArg("--output-format")).Append(' ').Append(QuoteArg("text"))
                 .Append(' ').Append(QuoteArg("--print-timeout")).Append(' ').Append(QuoteArg(timeoutSec + "s"));
            string args = argSb.ToString();

            var psi = new ProcessStartInfo(agyPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            using (var proc = new Process { StartInfo = psi })
            {
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                int waitMs = (timeoutSec + 15) * 1000;
                bool exited = proc.WaitForExit(waitMs);
                if (!exited)
                {
                    try { proc.Kill(); } catch { }
                    throw new TimeoutException("agy.exe timed out after " + (timeoutSec + 15) + "s.");
                }
                proc.WaitForExit();

                string outText;
                string errText;
                lock (stdout) outText = stdout.ToString().Trim();
                lock (stderr) errText = stderr.ToString().Trim();
                if (proc.ExitCode != 0 && string.IsNullOrEmpty(outText))
                {
                    throw new InvalidOperationException("agy.exe exited with code " + proc.ExitCode + ": " + Truncate(errText, 280));
                }
                return outText;
            }
        }

        public static Dictionary<string, object> Ask(Dictionary<string, object> body)
        {
            string question = "";
            object qObj;
            if (body != null && body.TryGetValue("question", out qObj) && qObj != null)
                question = qObj.ToString().Trim();

            if (string.IsNullOrEmpty(question))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", "Question cannot be empty." }
                };
            }

            string model = "";
            object mObj;
            if (body != null && body.TryGetValue("model", out mObj) && mObj != null)
            {
                string ms = mObj.ToString().Trim();
                if (!string.IsNullOrEmpty(ms) && ms != "default" && IsSafeModelId(ms))
                    model = ms;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                string prompt = BuildPrompt(body);
                string answer = RunAgyPrompt(prompt, 120, model);
                sw.Stop();

                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "Local Antigravity returned an empty response." }
                    };
                }

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "answer", answer },
                    { "model", string.IsNullOrEmpty(model) ? ReadDefaultModel() : model },
                    { "answeredAt", DateTime.UtcNow.ToString("o") },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "engine", "Local Antigravity (agy)" }
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", ex.Message },
                    { "durationMs", sw.ElapsedMilliseconds }
                };
            }
        }
    }
}
