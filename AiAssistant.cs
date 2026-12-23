using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace PulseApp
{
    internal static class AiAssistant
    {
        private static readonly object _pathLock = new object();
        private static readonly object _procLock = new object();
        private static string _cachedAgyPath = null;
        private static List<Dictionary<string, object>> _cachedModels = null;
        private static DateTime _modelsCachedAt = DateTime.MinValue;
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer() { MaxJsonLength = 32 * 1024 * 1024 };
        private static DateTime _settingsLastWriteUtc = DateTime.MinValue;
        private static string _cachedDefaultModel = "CLI default";
        private static Process _activeChatProc = null;
        private static volatile bool _chatCancelled = false;

        private const int MaxUploadBytes = 15 * 1024 * 1024;

        private static readonly HashSet<string> AllowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp",
            ".pdf", ".txt", ".md", ".csv", ".json", ".log", ".xml", ".yaml", ".yml",
            ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt",
            ".mp3", ".wav", ".m4a", ".ogg", ".mp4", ".webm",
            ".js", ".ts", ".jsx", ".tsx", ".py", ".cs", ".sql", ".html", ".css"
        };

        private static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
        };

        private static readonly Dictionary<string, string> MimeToExt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "image/png", ".png" },
            { "image/jpeg", ".jpg" },
            { "image/webp", ".webp" },
            { "image/gif", ".gif" },
            { "image/bmp", ".bmp" },
            { "application/pdf", ".pdf" },
            { "text/plain", ".txt" },
            { "text/markdown", ".md" },
            { "text/csv", ".csv" },
            { "application/json", ".json" },
            { "audio/mpeg", ".mp3" },
            { "audio/wav", ".wav" },
            { "audio/mp4", ".m4a" },
            { "audio/ogg", ".ogg" },
            { "video/mp4", ".mp4" },
            { "video/webm", ".webm" }
        };

        private static readonly Dictionary<string, string> ExtToMime = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".png", "image/png" },
            { ".jpg", "image/jpeg" },
            { ".jpeg", "image/jpeg" },
            { ".webp", "image/webp" },
            { ".gif", "image/gif" },
            { ".bmp", "image/bmp" },
            { ".pdf", "application/pdf" },
            { ".txt", "text/plain; charset=utf-8" },
            { ".md", "text/markdown; charset=utf-8" },
            { ".csv", "text/csv; charset=utf-8" },
            { ".json", "application/json; charset=utf-8" },
            { ".log", "text/plain; charset=utf-8" },
            { ".mp3", "audio/mpeg" },
            { ".wav", "audio/wav" },
            { ".m4a", "audio/mp4" },
            { ".ogg", "audio/ogg" },
            { ".mp4", "video/mp4" },
            { ".webm", "video/webm" }
        };

        public static string GetChatMediaDir()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            string dir = Path.Combine(local, "SysDeck", "chat-media");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

        private static string GetSafeMediaPath(string filename)
        {
            if (string.IsNullOrEmpty(filename)) return null;
            string clean = Path.GetFileName(filename);
            if (clean != filename || clean.Contains("..") || !Regex.IsMatch(clean, @"^[a-zA-Z0-9._-]+$"))
                return null;
            string root = Path.GetFullPath(GetChatMediaDir());
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString())) root += Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(root, clean));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }

        private static string BuildMediaUrl(string filename, string token)
        {
            string enc = Uri.EscapeDataString(filename);
            if (string.IsNullOrEmpty(token)) return "/api/ai/media/" + enc;
            return "/api/ai/media/" + enc + "?t=" + Uri.EscapeDataString(token);
        }

        private static string SanitizeStem(string name)
        {
            if (string.IsNullOrEmpty(name)) return "file";
            string s = Regex.Replace(name, @"[^a-zA-Z0-9_-]+", "-").Trim('-');
            if (s.Length > 32) s = s.Substring(0, 32);
            return string.IsNullOrEmpty(s) ? "file" : s;
        }

        public static Dictionary<string, object> SaveAttachment(Dictionary<string, object> body, string token)
        {
            try
            {
                string rawName = Path.GetFileName(GetStr(body, "name", "attachment"));
                string mimeType = GetStr(body, "mimeType", "").Trim().ToLowerInvariant();
                string dataBase64 = GetStr(body, "dataBase64", "").Trim();
                string dataUrl = GetStr(body, "dataUrl", "").Trim();

                if (string.IsNullOrEmpty(dataBase64) && !string.IsNullOrEmpty(dataUrl))
                {
                    Match dm = Regex.Match(dataUrl, @"^data:([^;,]+)?(?:;charset=[^;,]+)?;base64,(.+)$", RegexOptions.IgnoreCase);
                    if (!dm.Success)
                    {
                        return new Dictionary<string, object> { { "ok", false }, { "message", "Invalid attachment data URL." } };
                    }
                    if (!string.IsNullOrEmpty(dm.Groups[1].Value))
                        mimeType = dm.Groups[1].Value.ToLowerInvariant();
                    dataBase64 = dm.Groups[2].Value;
                }

                if (string.IsNullOrEmpty(dataBase64))
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Empty attachment payload." } };

                byte[] bytes = Convert.FromBase64String(dataBase64);
                if (bytes.Length == 0)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Attachment is empty." } };
                if (bytes.Length > MaxUploadBytes)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Attachment too large (max 15 MB)." } };

                string ext = Path.GetExtension(rawName);
                if (string.IsNullOrEmpty(ext) || !AllowedExts.Contains(ext))
                {
                    string mapped;
                    if (!string.IsNullOrEmpty(mimeType) && MimeToExt.TryGetValue(mimeType, out mapped))
                        ext = mapped;
                    else
                        ext = "";
                }
                if (string.IsNullOrEmpty(ext) || !AllowedExts.Contains(ext))
                    return new Dictionary<string, object> { { "ok", false }, { "message", "Unsupported file type: " + rawName } };

                string stem = SanitizeStem(Path.GetFileNameWithoutExtension(rawName));
                string filename = DateTime.UtcNow.Ticks.ToString("x") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-" + stem + ext.ToLowerInvariant();
                string fullPath = Path.Combine(GetChatMediaDir(), filename);
                File.WriteAllBytes(fullPath, bytes);

                string outMime;
                if (!ExtToMime.TryGetValue(ext, out outMime)) outMime = string.IsNullOrEmpty(mimeType) ? "application/octet-stream" : mimeType;

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", filename },
                    { "name", rawName },
                    { "filename", filename },
                    { "mimeType", outMime },
                    { "size", bytes.Length },
                    { "isImage", ImageExts.Contains(ext) },
                    { "url", BuildMediaUrl(filename, token) }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        public static bool TryServeMedia(HttpListenerResponse res, string filename)
        {
            string full = GetSafeMediaPath(filename);
            if (string.IsNullOrEmpty(full) || !File.Exists(full))
            {
                res.StatusCode = 404;
                res.Close();
                return false;
            }
            string ext = Path.GetExtension(full);
            string mime;
            if (!ExtToMime.TryGetValue(ext, out mime)) mime = "application/octet-stream";
            byte[] data = File.ReadAllBytes(full);
            res.StatusCode = 200;
            res.ContentType = mime;
            res.Headers["Cache-Control"] = "private, max-age=3600";
            res.ContentLength64 = data.Length;
            using (var os = res.OutputStream) os.Write(data, 0, data.Length);
            return true;
        }

        private static bool IsAllowedImageHarvestSource(string absPath)
        {
            try
            {
                string resolved = Path.GetFullPath(absPath).ToLowerInvariant();
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] roots = new[]
                {
                    GetChatMediaDir(),
                    Path.Combine(home, ".gemini", "antigravity-cli", "brain"),
                    Path.Combine(home, ".gemini", "antigravity", "brain")
                };
                for (int i = 0; i < roots.Length; i++)
                {
                    string r = Path.GetFullPath(roots[i]).ToLowerInvariant();
                    if (!r.EndsWith(Path.DirectorySeparatorChar.ToString())) r += Path.DirectorySeparatorChar;
                    if (resolved.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        private static string CaptureLocalImageToMediaUrl(string rawTarget, string token, out string filename)
        {
            filename = null;
            try
            {
                string target = (rawTarget ?? "").Trim();
                if (string.IsNullOrEmpty(target) || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("/api/ai/media/", StringComparison.OrdinalIgnoreCase))
                    return null;

                if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    target = Regex.Replace(target, @"^file:///?", "", RegexOptions.IgnoreCase);
                    target = Uri.UnescapeDataString(target);
                    if (Regex.IsMatch(target, @"^/[a-zA-Z]:")) target = target.Substring(1);
                    target = target.Replace('/', Path.DirectorySeparatorChar);
                }
                else if (Regex.IsMatch(target, @"^/?[a-zA-Z]:[\\/]"))
                {
                    if (target.StartsWith("/")) target = target.Substring(1);
                    target = target.Replace('/', Path.DirectorySeparatorChar);
                }
                else
                {
                    string cand = Path.Combine(GetChatMediaDir(), Path.GetFileName(target));
                    if (!File.Exists(cand)) return null;
                    target = cand;
                }

                string ext = Path.GetExtension(target);
                if (!ImageExts.Contains(ext) || !File.Exists(target) || !IsAllowedImageHarvestSource(target))
                    return null;

                string mediaRoot = Path.GetFullPath(GetChatMediaDir()).ToLowerInvariant();
                if (!mediaRoot.EndsWith(Path.DirectorySeparatorChar.ToString())) mediaRoot += Path.DirectorySeparatorChar;
                if (Path.GetFullPath(target).ToLowerInvariant().StartsWith(mediaRoot, StringComparison.OrdinalIgnoreCase))
                {
                    filename = Path.GetFileName(target);
                }
                else
                {
                    string stem = SanitizeStem(Path.GetFileNameWithoutExtension(target));
                    filename = "gen-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-" + stem + ext.ToLowerInvariant();
                    File.Copy(target, Path.Combine(GetChatMediaDir(), filename), true);
                }
                return BuildMediaUrl(filename, token);
            }
            catch
            {
                return null;
            }
        }

        private static string HarvestMediaAndSources(string markdown, string token, out List<Dictionary<string, object>> images, out List<Dictionary<string, object>> sources)
        {
            images = new List<Dictionary<string, object>>();
            sources = new List<Dictionary<string, object>>();
            var seenImg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSrc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var imgList = images;
            string md = Regex.Replace(markdown ?? "", @"!\[([^\]]*)\]\(([^)\s]+)(?:\s+""[^""]*"")?\)", m =>
            {
                string alt = m.Groups[1].Value;
                string tgt = m.Groups[2].Value.Trim('<', '>');
                if (tgt.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || tgt.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || tgt.StartsWith("/api/ai/media/", StringComparison.OrdinalIgnoreCase))
                {
                    if (seenImg.Add(tgt))
                        imgList.Add(new Dictionary<string, object> { { "alt", string.IsNullOrEmpty(alt) ? "Image" : alt }, { "url", tgt } });
                    return m.Value;
                }
                string fn;
                string mapped = CaptureLocalImageToMediaUrl(tgt, token, out fn);
                if (!string.IsNullOrEmpty(mapped))
                {
                    if (seenImg.Add(mapped))
                        imgList.Add(new Dictionary<string, object> { { "alt", string.IsNullOrEmpty(alt) ? fn : alt }, { "url", mapped }, { "filename", fn } });
                    return "![" + (string.IsNullOrEmpty(alt) ? fn : alt) + "](" + mapped + ")";
                }
                return m.Value;
            });

            // Convert links pointing at generated local images into inline images
            md = Regex.Replace(md, @"(?<!!)\[([^\]]*)\]\((file:///[^)\s]+|[a-zA-Z]:[\\/][^)\s]+)\)", m =>
            {
                string label = m.Groups[1].Value;
                string tgt = m.Groups[2].Value;
                string fn;
                string mapped = CaptureLocalImageToMediaUrl(tgt, token, out fn);
                if (!string.IsNullOrEmpty(mapped))
                {
                    if (seenImg.Add(mapped))
                        imgList.Add(new Dictionary<string, object> { { "alt", string.IsNullOrEmpty(label) ? fn : label }, { "url", mapped }, { "filename", fn } });
                    return "![" + (string.IsNullOrEmpty(label) ? fn : label) + "](" + mapped + ")";
                }
                return m.Value;
            });

            MatchCollection srcMatches = Regex.Matches(md, @"(?<!!)\[([^\]]+)\]\((https?://[^\s)]+)\)");
            foreach (Match sm in srcMatches)
            {
                if (sources.Count >= 12) break;
                string url = sm.Groups[2].Value;
                if (seenSrc.Add(url))
                {
                    sources.Add(new Dictionary<string, object>
                    {
                        { "title", Truncate(sm.Groups[1].Value, 80) },
                        { "url", url }
                    });
                }
            }
            return md;
        }

        public static Dictionary<string, object> CancelActive()
        {
            bool cancelled = false;
            lock (_procLock)
            {
                if (_activeChatProc != null)
                {
                    _chatCancelled = true;
                    try
                    {
                        int pid = _activeChatProc.Id;
                        var tk = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + pid)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (tk != null) tk.WaitForExit(3000);
                    }
                    catch
                    {
                        try { _activeChatProc.Kill(); } catch { }
                    }
                    _activeChatProc = null;
                    cancelled = true;
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "cancelled", cancelled } };
        }

        private static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return v.ToString();
            return def;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                bool b;
                if (bool.TryParse(v.ToString(), out b)) return b;
            }
            return def;
        }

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

        private static bool IsSafeConversationId(string id)
        {
            return !string.IsNullOrEmpty(id) && Regex.IsMatch(id, @"^[a-zA-Z0-9-]{8,64}$");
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
                        proc.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                        proc.ErrorDataReceived += (s, e) => { };
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        if (proc.WaitForExit(15000)) proc.WaitForExit();
                        else { try { proc.Kill(); } catch { } }
                        string[] lines = outSb.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (string raw in lines)
                        {
                            string line = raw.Trim();
                            int tab = line.IndexOf('\t');
                            if (tab <= 0) continue;
                            string id = line.Substring(0, tab).Trim();
                            string label = line.Substring(tab + 1).Trim();
                            if (IsSafeModelId(id) && !string.IsNullOrEmpty(label))
                                list.Add(new Dictionary<string, object> { { "id", id }, { "label", label } });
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
                            string[] lines = outSb.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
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
                { "engine", "Local Antigravity (Full + Web)" }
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

        private static string BuildPrompt(Dictionary<string, object> body, bool webEnabled, string conversationId, string token)
        {
            string question = GetStr(body, "question", "").Trim();
            if (string.IsNullOrEmpty(question)) question = "Analyze the attached file(s).";

            string screenContext = "";
            object scObj;
            if (body != null && body.TryGetValue("screenContext", out scObj) && scObj != null)
                screenContext = _json.Serialize(scObj);

            string snapshot = "";
            object snObj;
            if (body != null && body.TryGetValue("telemetrySnapshot", out snObj) && snObj != null)
                snapshot = snObj is string ? snObj.ToString() : _json.Serialize(snObj);

            var attachSb = new StringBuilder();
            object aObj;
            if (body != null && body.TryGetValue("attachments", out aObj) && aObj is System.Collections.IEnumerable && !(aObj is string))
            {
                foreach (object item in (System.Collections.IEnumerable)aObj)
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string fn = GetStr(d, "filename", "");
                    string abs = GetSafeMediaPath(fn);
                    if (string.IsNullOrEmpty(abs) || !File.Exists(abs)) continue;
                    string nm = GetStr(d, "name", fn);
                    string mt = GetStr(d, "mimeType", "file");
                    attachSb.AppendLine("- " + nm + " (" + mt + "): " + abs);
                }
            }

            var histSb = new StringBuilder();
            object hObj;
            if (string.IsNullOrEmpty(conversationId) && body != null && body.TryGetValue("history", out hObj) && hObj is System.Collections.IEnumerable && !(hObj is string))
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
                    string role = GetStr(d, "role", "user") == "assistant" ? "ASSISTANT" : "USER";
                    histSb.AppendLine(role + ": " + Truncate(GetStr(d, "text", ""), 550));
                }
            }

            string serverMeta = "Host=" + Environment.MachineName
                + " | OS=" + Program.GetRealOsVersion()
                + " | LogicalCores=" + Environment.ProcessorCount
                + " | 64BitOS=" + Environment.Is64BitOperatingSystem;
            string mediaDir = GetChatMediaDir();

            var pb = new StringBuilder();
            pb.AppendLine("You are SysDeck Copilot, powered by the full local Antigravity engine (`agy.exe`) on the user's Windows PC.");
            if (webEnabled)
            {
                pb.AppendLine("You have the FULL local Antigravity Desktop toolset enabled:");
                pb.AppendLine("- Live web search (`search_web`) — use it freely to research driver updates, Event Log IDs, laptop BIOS/firmware notes, power tweaks, benchmarks, prices, or any external question.");
                pb.AppendLine("- All configured MCP servers & plugins (e.g., `firecrawl`, `levels-fyi`, `gmail`, `gdrive`, `playwright-brave-ext`, `local-ai`, `gemini-api`).");
                pb.AppendLine("- Multimodal file reading (`read_file` works on images, PDFs, logs, CSVs, docs, audio, video).");
                pb.AppendLine("- File creation (`write_file`) and image generation (`invoke_subagent` with `TypeName: \"image-generator\"`). Save or copy any generated/exported image into `" + mediaDir + "` and embed it using Markdown `![alt](file:///" + mediaDir.Replace('\\', '/') + "/<filename>)`.");
                pb.AppendLine("- Always cite web sources as clickable Markdown links `[Source](https://...)`.");
            }
            else
            {
                pb.AppendLine("Snapshot-only mode is ON: answer concisely from the live SysDeck telemetry snapshot and any attached files.");
            }
            pb.AppendLine("Use the live telemetry snapshot as primary context for this PC's state. Format with crisp Markdown (headings, bullets, tables, code blocks, links, inline images). Do NOT output JSON.");
            pb.AppendLine();
            pb.AppendLine("=== HOST ===");
            pb.AppendLine(serverMeta);
            if (!string.IsNullOrEmpty(screenContext))
                pb.AppendLine("Screen Context: " + Truncate(screenContext, 600));
            pb.AppendLine();
            pb.AppendLine(string.IsNullOrEmpty(conversationId) ? "=== LIVE SYSDECK TELEMETRY ===" : "=== UPDATED LIVE SYSDECK TELEMETRY ===");
            pb.AppendLine(Truncate(snapshot, string.IsNullOrEmpty(conversationId) ? 9500 : 6500));
            if (attachSb.Length > 0)
            {
                pb.AppendLine();
                pb.AppendLine("=== ATTACHED USER FILES (call read_file on each path you need to inspect) ===");
                pb.AppendLine(attachSb.ToString().TrimEnd());
            }
            if (histSb.Length > 0)
            {
                pb.AppendLine();
                pb.AppendLine("=== RECENT CHAT ===");
                pb.AppendLine(histSb.ToString().TrimEnd());
            }
            pb.AppendLine();
            pb.AppendLine("=== USER REQUEST ===");
            pb.AppendLine(Truncate(question, 2000));

            return Truncate(pb.ToString(), 17500);
        }

        private static Dictionary<string, object> ExtractJsonObject(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string cleaned = raw.Trim();
            cleaned = Regex.Replace(cleaned, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\s*```$", "");
            try
            {
                return _json.Deserialize<Dictionary<string, object>>(cleaned);
            }
            catch
            {
                int first = cleaned.IndexOf('{');
                int last = cleaned.LastIndexOf('}');
                if (first >= 0 && last > first)
                {
                    try { return _json.Deserialize<Dictionary<string, object>>(cleaned.Substring(first, last - first + 1)); }
                    catch { }
                }
            }
            return null;
        }

        private static Dictionary<string, object> RunAgyChat(string prompt, int timeoutSec, string model, string conversationId, bool webEnabled)
        {
            string agyPath = ResolveAgyPath();
            if (string.IsNullOrEmpty(agyPath))
                throw new InvalidOperationException("Local agy.exe not found. Install Google Antigravity CLI or add it to PATH.");

            var argSb = new StringBuilder();
            if (!string.IsNullOrEmpty(model) && IsSafeModelId(model))
                argSb.Append(QuoteArg("--model")).Append(' ').Append(QuoteArg(model)).Append(' ');
            if (webEnabled)
                argSb.Append(QuoteArg("--mode")).Append(' ').Append(QuoteArg("auto")).Append(' ');
            argSb.Append(QuoteArg("--output-format")).Append(' ').Append(QuoteArg("json")).Append(' ');
            argSb.Append(QuoteArg("--disable-slash-commands")).Append(' ');
            argSb.Append(QuoteArg("--add-dir")).Append(' ').Append(QuoteArg(GetChatMediaDir())).Append(' ');
            argSb.Append(QuoteArg("--print-timeout")).Append(' ').Append(QuoteArg(timeoutSec + "s")).Append(' ');
            if (IsSafeConversationId(conversationId))
                argSb.Append(QuoteArg("--conversation")).Append(' ').Append(QuoteArg(conversationId)).Append(' ');
            // CRITICAL: keep -p <prompt> LAST
            argSb.Append(QuoteArg("-p")).Append(' ').Append(QuoteArg(prompt));

            var psi = new ProcessStartInfo(agyPath, argSb.ToString())
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            _chatCancelled = false;
            using (var proc = new Process { StartInfo = psi })
            {
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                proc.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

                proc.Start();
                lock (_procLock) { _activeChatProc = proc; }
                try
                {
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
                }
                finally
                {
                    lock (_procLock)
                    {
                        if (_activeChatProc == proc) _activeChatProc = null;
                    }
                }

                if (_chatCancelled)
                    throw new OperationCanceledException("Request cancelled.");

                string outText;
                string errText;
                lock (stdout) outText = stdout.ToString().Trim();
                lock (stderr) errText = stderr.ToString().Trim();

                if (proc.ExitCode != 0 && string.IsNullOrEmpty(outText))
                    throw new InvalidOperationException("agy.exe exited with code " + proc.ExitCode + ": " + Truncate(errText, 280));

                var parsed = ExtractJsonObject(outText);
                if (parsed != null)
                {
                    string errField = GetStr(parsed, "error", "");
                    if (!string.IsNullOrEmpty(errField))
                        throw new InvalidOperationException(errField);
                    return parsed;
                }
                return new Dictionary<string, object>
                {
                    { "response", outText },
                    { "conversation_id", conversationId ?? "" }
                };
            }
        }

        public static Dictionary<string, object> Ask(Dictionary<string, object> body, string token)
        {
            string question = GetStr(body, "question", "").Trim();
            bool hasAttachments = false;
            object attObj;
            if (body != null && body.TryGetValue("attachments", out attObj) && attObj is System.Collections.ICollection)
                hasAttachments = ((System.Collections.ICollection)attObj).Count > 0;

            if (string.IsNullOrEmpty(question) && !hasAttachments)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", "Question or attachment required." }
                };
            }

            string model = "";
            string ms = GetStr(body, "model", "").Trim();
            if (!string.IsNullOrEmpty(ms) && ms != "default" && IsSafeModelId(ms))
                model = ms;

            string conversationId = GetStr(body, "conversationId", "").Trim();
            if (!IsSafeConversationId(conversationId)) conversationId = "";
            bool webEnabled = GetBool(body, "webEnabled", true);

            var sw = Stopwatch.StartNew();
            try
            {
                string prompt = BuildPrompt(body, webEnabled, conversationId, token);
                var parsed = RunAgyChat(prompt, 180, model, conversationId, webEnabled);
                sw.Stop();

                string rawAnswer = GetStr(parsed, "response", "").Trim();
                List<Dictionary<string, object>> images;
                List<Dictionary<string, object>> sources;
                string answer = HarvestMediaAndSources(rawAnswer, token, out images, out sources).Trim();
                if (string.IsNullOrWhiteSpace(answer) && images.Count == 0)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "Local Antigravity returned an empty response." }
                    };
                }

                string returnedConv = GetStr(parsed, "conversation_id", conversationId);
                long durMs = sw.ElapsedMilliseconds;
                object durSec;
                if (parsed.TryGetValue("duration_seconds", out durSec) && durSec != null)
                {
                    double ds;
                    if (double.TryParse(durSec.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out ds) && ds > 0)
                        durMs = (long)Math.Round(ds * 1000.0);
                }

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "answer", answer },
                    { "images", images },
                    { "sources", sources },
                    { "conversationId", returnedConv },
                    { "webEnabled", webEnabled },
                    { "model", string.IsNullOrEmpty(model) ? ReadDefaultModel() : model },
                    { "answeredAt", DateTime.UtcNow.ToString("o") },
                    { "durationMs", durMs },
                    { "engine", webEnabled ? "Local Antigravity (Full + Web)" : "Local Antigravity (Snapshot)" }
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
