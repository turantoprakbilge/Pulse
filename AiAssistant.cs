using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace PulseApp
{
    internal static class AiAssistant
    {
        private static readonly object _pathLock = new object();
        private static readonly object _procLock = new object();
        private static readonly object _workerLock = new object();
        private static readonly object _jsonLock = new object();
        private static readonly UTF8Encoding _utf8NoBom = new UTF8Encoding(false);
        private static string _cachedAgyPath = null;
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer() { MaxJsonLength = 32 * 1024 * 1024 };
        private static DateTime _settingsLastWriteUtc = DateTime.MinValue;
        private static string _cachedDefaultModel = "CLI default";
        private static Process _activeChatProc = null;
        private static HttpWebRequest _activeApiReq = null;
        private static volatile bool _chatCancelled = false;

        private const string AgyModelId = "gemini-helium-low";
        private const string AgyModelLabel = "Gemini Helium (Low)";
        private const string AgyMediumModelId = "gemini-helium-medium";
        private const string AgyMediumModelLabel = "Gemini Helium (Medium)";
        private const string ApiModelId = "gemini-api:gemini-4-helium-medium";
        private const string ApiModelLabel = "Gemini Helium (Medium) \u00B7 API Backup";
        private const string ApiEndpointModel = "gemini-4-helium";
        private const string ApiThinkingLevel = "medium";

        private static string NormalizeModel(string id)
        {
            string s = (id ?? "").Trim();
            if (string.Equals(s, ApiModelId, StringComparison.OrdinalIgnoreCase))
                return ApiModelId;
            if (string.Equals(s, AgyMediumModelId, StringComparison.OrdinalIgnoreCase))
                return AgyMediumModelId;
            return AgyModelId;
        }

        private static string ResolveGeminiApiKey()
        {
            string k = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (string.IsNullOrEmpty(k) || k.Trim().Length == 0)
            {
                try { k = Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User); }
                catch { k = null; }
            }
            return k == null ? "" : k.Trim();
        }

        private static bool HasGeminiApiKey()
        {
            return !string.IsNullOrEmpty(ResolveGeminiApiKey());
        }

        private static List<Dictionary<string, object>> GetAllowedModels()
        {
            return new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { { "id", AgyModelId }, { "label", AgyModelLabel } },
                new Dictionary<string, object> { { "id", AgyMediumModelId }, { "label", AgyMediumModelLabel } },
                new Dictionary<string, object> { { "id", ApiModelId }, { "label", ApiModelLabel } }
            };
        }

        // Persistent warm stream-json worker state (raw Win32 pipes avoid .NET Framework UTF-8 BOM on stdin)
        private static RawChildProcess _workerProc = null;
        private static string _workerModel = "";
        private static bool _workerWebEnabled = true;
        private static string _workerConvId = "";
        private static string _workerAddDir = "";
        private static int _workerTurnCount = 0;
        private static bool _workerBusy = false;
        private static bool _workerReady = false;
        private static readonly ManualResetEventSlim _workerInitEvent = new ManualResetEventSlim(false);
        private static string _workerInitError = null;
        private static readonly Queue<string> _workerPendingLines = new Queue<string>();

        private sealed class RawChildProcess : IDisposable
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct SECURITY_ATTRIBUTES
            {
                public int nLength;
                public IntPtr lpSecurityDescriptor;
                public bool bInheritHandle;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct STARTUPINFO
            {
                public int cb;
                public string lpReserved;
                public string lpDesktop;
                public string lpTitle;
                public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
                public short wShowWindow, cbReserved2;
                public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct PROCESS_INFORMATION
            {
                public IntPtr hProcess, hThread;
                public int dwProcessId, dwThreadId;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern bool CreateProcess(
                string lpApplicationName,
                StringBuilder lpCommandLine,
                IntPtr lpProcessAttributes,
                IntPtr lpThreadAttributes,
                bool bInheritHandles,
                uint dwCreationFlags,
                IntPtr lpEnvironment,
                string lpCurrentDirectory,
                ref STARTUPINFO lpStartupInfo,
                out PROCESS_INFORMATION lpProcessInformation);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr hObject);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

            private const uint HANDLE_FLAG_INHERIT = 1;
            private const int STARTF_USESTDHANDLES = 0x00000100;
            private const int STARTF_USESHOWWINDOW = 0x00000001;
            private const uint CREATE_NO_WINDOW = 0x08000000;
            private const uint STILL_ACTIVE = 259;

            private IntPtr _hProcess = IntPtr.Zero;
            private readonly object _stateLock = new object();
            public int Pid { get; private set; }
            public FileStream Stdin { get; private set; }
            public StreamReader Stdout { get; private set; }
            private FileStream _stderrStream;
            private bool _disposed = false;

            public static RawChildProcess Start(string exePath, string arguments)
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = true };
                SafeFileHandle inR = null, inW = null, outR = null, outW = null, errR = null, errW = null;
                try
                {
                    if (!CreatePipe(out inR, out inW, ref sa, 0)) throw new IOException("CreatePipe(stdin) failed: " + Marshal.GetLastWin32Error());
                    if (!CreatePipe(out outR, out outW, ref sa, 0)) throw new IOException("CreatePipe(stdout) failed: " + Marshal.GetLastWin32Error());
                    if (!CreatePipe(out errR, out errW, ref sa, 0)) throw new IOException("CreatePipe(stderr) failed: " + Marshal.GetLastWin32Error());
                    SetHandleInformation(inW, HANDLE_FLAG_INHERIT, 0);
                    SetHandleInformation(outR, HANDLE_FLAG_INHERIT, 0);
                    SetHandleInformation(errR, HANDLE_FLAG_INHERIT, 0);

                    var si = new STARTUPINFO();
                    si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
                    si.wShowWindow = 0;
                    si.hStdInput = inR.DangerousGetHandle();
                    si.hStdOutput = outW.DangerousGetHandle();
                    si.hStdError = errW.DangerousGetHandle();

                    var cmdLine = new StringBuilder(QuoteArg(exePath) + (string.IsNullOrEmpty(arguments) ? "" : " " + arguments));
                    PROCESS_INFORMATION pi;
                    if (!CreateProcess(exePath, cmdLine, IntPtr.Zero, IntPtr.Zero, true, CREATE_NO_WINDOW, IntPtr.Zero, null, ref si, out pi))
                        throw new InvalidOperationException("CreateProcess(agy.exe) failed: Win32 error " + Marshal.GetLastWin32Error());

                    CloseHandle(pi.hThread);
                    inR.Close(); inR = null;
                    outW.Close(); outW = null;
                    errW.Close(); errW = null;

                    var child = new RawChildProcess
                    {
                        _hProcess = pi.hProcess,
                        Pid = pi.dwProcessId,
                        Stdin = new FileStream(inW, FileAccess.Write, 4096, false),
                        Stdout = new StreamReader(new FileStream(outR, FileAccess.Read, 4096, false), _utf8NoBom),
                        _stderrStream = new FileStream(errR, FileAccess.Read, 4096, false)
                    };
                    inW = null; outR = null; errR = null;

                    // Drain stderr asynchronously so pipe buffer can never stall agy.exe
                    var errFs = child._stderrStream;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            byte[] buf = new byte[4096];
                            while (errFs.Read(buf, 0, buf.Length) > 0) { }
                        }
                        catch { }
                    });
                    return child;
                }
                catch
                {
                    if (inR != null) inR.Close();
                    if (inW != null) inW.Close();
                    if (outR != null) outR.Close();
                    if (outW != null) outW.Close();
                    if (errR != null) errR.Close();
                    if (errW != null) errW.Close();
                    throw;
                }
            }

            public bool HasExited
            {
                get
                {
                    lock (_stateLock)
                    {
                        if (_disposed || _hProcess == IntPtr.Zero) return true;
                        uint code;
                        if (!GetExitCodeProcess(_hProcess, out code)) return true;
                        return code != STILL_ACTIVE;
                    }
                }
            }

            public void KillTree()
            {
                int pid;
                IntPtr hp;
                lock (_stateLock)
                {
                    pid = Pid;
                    hp = _hProcess;
                }
                if (pid > 0)
                {
                    try
                    {
                        var tk = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + pid)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (tk != null) tk.WaitForExit(3000);
                    }
                    catch
                    {
                        try { if (hp != IntPtr.Zero) TerminateProcess(hp, 1); } catch { }
                    }
                }
                Dispose();
            }

            public void Dispose()
            {
                lock (_stateLock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    try { if (Stdin != null) Stdin.Dispose(); } catch { }
                    try { if (Stdout != null) Stdout.Dispose(); } catch { }
                    try { if (_stderrStream != null) _stderrStream.Dispose(); } catch { }
                    if (_hProcess != IntPtr.Zero) { CloseHandle(_hProcess); _hProcess = IntPtr.Zero; }
                }
            }
        }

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
                    KillProcessTree(_activeChatProc);
                    _activeChatProc = null;
                    cancelled = true;
                }
                if (_activeApiReq != null)
                {
                    _chatCancelled = true;
                    try { _activeApiReq.Abort(); } catch { }
                    _activeApiReq = null;
                    cancelled = true;
                }
            }
            lock (_workerLock)
            {
                if (_workerBusy && _workerProc != null)
                {
                    _chatCancelled = true;
                    _workerProc.KillTree();
                    ResetWorkerLocked();
                    cancelled = true;
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "cancelled", cancelled } };
        }

        public static void Shutdown()
        {
            lock (_procLock)
            {
                if (_activeChatProc != null)
                {
                    KillProcessTree(_activeChatProc);
                    _activeChatProc = null;
                }
                if (_activeApiReq != null)
                {
                    try { _activeApiReq.Abort(); } catch { }
                    _activeApiReq = null;
                }
            }
            lock (_workerLock)
            {
                KillWorkerLocked();
            }
        }

        private static void KillProcessTree(Process proc)
        {
            if (proc == null) return;
            try
            {
                if (proc.HasExited) return;
                int pid = proc.Id;
                var tk = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + pid)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (tk != null) tk.WaitForExit(3000);
            }
            catch
            {
                try { proc.Kill(); } catch { }
            }
            try { proc.Dispose(); } catch { }
        }

        private static void ResetWorkerLocked()
        {
            _workerProc = null;
            _workerConvId = "";
            _workerTurnCount = 0;
            _workerReady = false;
            _workerInitError = null;
            _workerPendingLines.Clear();
            _workerInitEvent.Set();
        }

        private static void KillWorkerLocked()
        {
            var p = _workerProc;
            _workerProc = null;
            _workerConvId = "";
            _workerTurnCount = 0;
            _workerReady = false;
            _workerInitError = null;
            _workerPendingLines.Clear();
            _workerInitEvent.Set();
            if (p != null) p.KillTree();
        }

        private static string SerializeJson(object obj)
        {
            lock (_jsonLock) { return _json.Serialize(obj); }
        }

        private static Dictionary<string, object> DeserializeJsonDict(string raw)
        {
            lock (_jsonLock) { return _json.Deserialize<Dictionary<string, object>>(raw); }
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
                    var d = DeserializeJsonDict(File.ReadAllText(settingsPath, Encoding.UTF8));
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
            bool available = (!string.IsNullOrEmpty(agyPath) && File.Exists(agyPath)) || HasGeminiApiKey();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "available", available },
                { "defaultModel", AgyModelId },
                { "models", GetAllowedModels() }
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
            bool agyOk = !string.IsNullOrEmpty(p) && File.Exists(p);
            bool apiOk = HasGeminiApiKey();
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "available", agyOk || apiOk },
                { "path", agyOk ? Path.GetFileName(p) : (apiOk ? "GEMINI_API_KEY" : "") },
                { "defaultModel", AgyModelId },
                { "engine", agyOk ? "Local Antigravity (Full + Web)" : (apiOk ? "Gemini API Backup (Helium Medium)" : "Unavailable") }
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

        private static string BuildPrompt(Dictionary<string, object> body, bool webEnabled, string conversationId, bool isWarmFollowUp)
        {
            string question = GetStr(body, "question", "").Trim();
            if (string.IsNullOrEmpty(question)) question = "Analyze the attached file(s).";

            string screenContext = "";
            object scObj;
            if (body != null && body.TryGetValue("screenContext", out scObj) && scObj != null)
                screenContext = SerializeJson(scObj);

            string snapshot = "";
            object snObj;
            if (body != null && body.TryGetValue("telemetrySnapshot", out snObj) && snObj != null)
                snapshot = snObj is string ? snObj.ToString() : SerializeJson(snObj);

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
            if (!isWarmFollowUp && string.IsNullOrEmpty(conversationId) && body != null && body.TryGetValue("history", out hObj) && hObj is System.Collections.IEnumerable && !(hObj is string))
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
                    histSb.AppendLine(role + ": " + Truncate(GetStr(d, "text", ""), 500));
                }
            }

            var pb = new StringBuilder();
            if (isWarmFollowUp)
            {
                // Keep follow-up prompts super lean for fast cache-hit responses
                if (!string.IsNullOrEmpty(screenContext))
                    pb.AppendLine("[Context: " + Truncate(screenContext, 260) + "]");
                if (!string.IsNullOrEmpty(snapshot))
                {
                    pb.AppendLine("[Live PC snapshot — use only if relevant to the question:]");
                    pb.AppendLine(Truncate(snapshot, 1400));
                }
                if (attachSb.Length > 0)
                {
                    pb.AppendLine("[Attached files — call read_file if needed:]");
                    pb.AppendLine(attachSb.ToString().TrimEnd());
                }
                pb.AppendLine();
                pb.AppendLine(Truncate(question, 2500));
                return Truncate(pb.ToString(), 5000);
            }

            string serverMeta = "Host=" + Environment.MachineName
                + " | OS=" + Program.GetRealOsVersion()
                + " | Cores=" + Environment.ProcessorCount;
            string mediaDir = GetChatMediaDir();

            pb.AppendLine("You are SysDeck Copilot inside the user's Windows hardware monitor.");
            if (webEnabled)
            {
                pb.AppendLine("Tools are enabled (web search, file reading, MCPs). Answer non-PC questions directly with a quick search when needed—ignore PC telemetry unless relevant. Cite web sources as clickable Markdown links `[Source](https://...)`. If generating/saving an image, save it into `" + mediaDir + "` and embed `![alt](file:///" + mediaDir.Replace('\\', '/') + "/<filename>)`.");
            }
            else
            {
                pb.AppendLine("Snapshot-only mode: answer concisely from the live PC snapshot and attached files without web search.");
            }
            pb.AppendLine("Format with crisp Markdown (no JSON). Be concise and direct.");
            pb.AppendLine();
            pb.AppendLine("HOST: " + serverMeta + (!string.IsNullOrEmpty(screenContext) ? " | UI=" + Truncate(screenContext, 260) : ""));
            if (!string.IsNullOrEmpty(snapshot))
            {
                pb.AppendLine("PC TELEMETRY (use only if relevant):");
                pb.AppendLine(Truncate(snapshot, 4500));
            }
            if (attachSb.Length > 0)
            {
                pb.AppendLine("ATTACHED FILES (call read_file on paths you need):");
                pb.AppendLine(attachSb.ToString().TrimEnd());
            }
            if (histSb.Length > 0)
            {
                pb.AppendLine("RECENT CHAT:");
                pb.AppendLine(histSb.ToString().TrimEnd());
            }
            pb.AppendLine();
            pb.AppendLine("USER REQUEST:");
            pb.AppendLine(Truncate(question, 2500));

            return Truncate(pb.ToString(), 11000);
        }

        private static Dictionary<string, object> ExtractJsonObject(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string cleaned = raw.Trim();
            cleaned = Regex.Replace(cleaned, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\s*```$", "");
            try
            {
                return DeserializeJsonDict(cleaned);
            }
            catch
            {
                int first = cleaned.IndexOf('{');
                int last = cleaned.LastIndexOf('}');
                if (first >= 0 && last > first)
                {
                    try { return DeserializeJsonDict(cleaned.Substring(first, last - first + 1)); }
                    catch { }
                }
            }
            return null;
        }

        private static string FormatToolPhase(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return "Running tool...";
            string t = toolName.ToLowerInvariant();
            if (t.Contains("search_web") || t.Contains("firecrawl_search")) return "Searching the web...";
            if (t.Contains("firecrawl_scrape") || t.Contains("read_url")) return "Reading web page...";
            if (t.Contains("read_file") || t.Contains("view_file")) return "Reading file...";
            if (t.Contains("write_file") || t.Contains("edit_file")) return "Writing file...";
            if (t.Contains("invoke_subagent") || t.Contains("image")) return "Generating / delegating...";
            if (t.Contains("run_command")) return "Running command...";
            return "Running " + toolName + "...";
        }

        private static bool IsWorkerAliveLocked()
        {
            if (_workerProc == null) return false;
            try { return !_workerProc.HasExited; }
            catch { return false; }
        }

        private static string BuildWorkerArgs(string model, bool webEnabled, string resumeConvId, string mediaDir)
        {
            var argSb = new StringBuilder();
            if (!string.IsNullOrEmpty(model) && IsSafeModelId(model))
                argSb.Append(QuoteArg("--model")).Append(' ').Append(QuoteArg(model)).Append(' ');
            if (webEnabled)
                argSb.Append(QuoteArg("--mode")).Append(' ').Append(QuoteArg("auto")).Append(' ');
            argSb.Append(QuoteArg("--input-format")).Append(' ').Append(QuoteArg("stream-json")).Append(' ');
            argSb.Append(QuoteArg("--output-format")).Append(' ').Append(QuoteArg("stream-json")).Append(' ');
            argSb.Append(QuoteArg("--disable-slash-commands")).Append(' ');
            argSb.Append(QuoteArg("--add-dir")).Append(' ').Append(QuoteArg(mediaDir)).Append(' ');
            if (IsSafeConversationId(resumeConvId))
                argSb.Append(QuoteArg("--conversation")).Append(' ').Append(QuoteArg(resumeConvId));
            return argSb.ToString().TrimEnd();
        }

        private static void StartWorkerInitLocked(string agyPath, string model, bool webEnabled, string resumeConvId, string mediaDir)
        {
            KillWorkerLocked();
            _workerInitEvent.Reset();
            _workerInitError = null;
            _workerReady = false;
            _workerModel = model ?? "";
            _workerWebEnabled = webEnabled;
            _workerAddDir = mediaDir;
            _workerConvId = resumeConvId ?? "";
            _workerTurnCount = 0;

            string args = BuildWorkerArgs(model, webEnabled, resumeConvId, mediaDir);
            var proc = RawChildProcess.Start(agyPath, args);
            var stdoutReader = proc.Stdout;
            _workerProc = proc;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    while (true)
                    {
                        string line = stdoutReader.ReadLine();
                        if (line == null)
                        {
                            lock (_workerLock)
                            {
                                if (_workerProc == proc)
                                {
                                    _workerInitError = "agy.exe exited before initializing.";
                                    _workerReady = false;
                                    _workerInitEvent.Set();
                                }
                            }
                            return;
                        }
                        string trimmed = line.Trim();
                        if (trimmed.Length == 0) continue;
                        var ev = ExtractJsonObject(trimmed);
                        if (ev != null && GetStr(ev, "event", "") == "init")
                        {
                            string cid = GetStr(ev, "conversation_id", "");
                            lock (_workerLock)
                            {
                                if (_workerProc == proc)
                                {
                                    if (!string.IsNullOrEmpty(cid)) _workerConvId = cid;
                                    _workerReady = true;
                                    _workerInitError = null;
                                    _workerInitEvent.Set();
                                }
                            }
                            return;
                        }
                        lock (_workerLock)
                        {
                            if (_workerProc == proc)
                                _workerPendingLines.Enqueue(trimmed);
                            else
                                return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (_workerLock)
                    {
                        if (_workerProc == proc)
                        {
                            _workerInitError = ex.Message;
                            _workerReady = false;
                            _workerInitEvent.Set();
                        }
                    }
                }
            });
        }

        private static bool NeedsWorkerRestartLocked(string model, bool webEnabled, string requestedConvId, string mediaDir)
        {
            if (!IsWorkerAliveLocked()) return true;
            if (!string.Equals(_workerModel, model ?? "", StringComparison.OrdinalIgnoreCase)) return true;
            if (_workerWebEnabled != webEnabled) return true;
            if (!string.Equals(_workerAddDir, mediaDir, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(requestedConvId))
            {
                // Fresh chat requested: reuse an unused warm worker, otherwise restart
                return _workerTurnCount > 0;
            }
            // Existing conversation requested: reuse if it matches the worker's conversation
            return !string.Equals(_workerConvId, requestedConvId, StringComparison.OrdinalIgnoreCase);
        }

        public static Dictionary<string, object> Warm(Dictionary<string, object> body)
        {
            string normModel = NormalizeModel(GetStr(body, "model", ""));
            if (normModel == ApiModelId)
                return new Dictionary<string, object> { { "ok", true }, { "status", HasGeminiApiKey() ? "api" : "unavailable" } };

            string agyPath = ResolveAgyPath();
            if (string.IsNullOrEmpty(agyPath))
                return new Dictionary<string, object> { { "ok", HasGeminiApiKey() }, { "status", HasGeminiApiKey() ? "api-fallback" : "unavailable" }, { "message", "agy.exe not found." } };

            string model = normModel;
            bool webEnabled = GetBool(body, "webEnabled", true);
            string requestedConvId = GetStr(body, "conversationId", "").Trim();
            if (!IsSafeConversationId(requestedConvId)) requestedConvId = "";
            string mediaDir = GetChatMediaDir();

            lock (_workerLock)
            {
                if (_workerBusy)
                    return new Dictionary<string, object> { { "ok", true }, { "status", "busy" } };
                if (!NeedsWorkerRestartLocked(model, webEnabled, requestedConvId, mediaDir))
                    return new Dictionary<string, object> { { "ok", true }, { "status", _workerReady ? "warm" : "warming" }, { "conversationId", _workerConvId } };
                try
                {
                    StartWorkerInitLocked(agyPath, model, webEnabled, requestedConvId, mediaDir);
                    return new Dictionary<string, object> { { "ok", true }, { "status", "warming" } };
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
                }
            }
        }

        private static Dictionary<string, object> RunWarmStreamTurn(
            Dictionary<string, object> body,
            string token,
            string model,
            string conversationId,
            bool webEnabled,
            int timeoutSec,
            Action<string, object> emit)
        {
            string agyPath = ResolveAgyPath();
            if (string.IsNullOrEmpty(agyPath))
                throw new InvalidOperationException("Local agy.exe not found. Install Google Antigravity CLI or add it to PATH.");

            string mediaDir = GetChatMediaDir();
            var sw = Stopwatch.StartNew();
            long firstTokenMs = -1;
            RawChildProcess proc;
            StreamReader stdoutReader;
            bool isWarmFollowUp;
            string initConvId;

            lock (_workerLock)
            {
                if (_workerBusy)
                    throw new InvalidOperationException("Antigravity is already answering a request. Click STOP first.");

                _chatCancelled = false;
                if (NeedsWorkerRestartLocked(model, webEnabled, conversationId, mediaDir))
                {
                    if (emit != null) emit("status", new Dictionary<string, object> { { "phase", "Starting local engine..." } });
                    StartWorkerInitLocked(agyPath, model, webEnabled, conversationId, mediaDir);
                }
                _workerBusy = true;
                proc = _workerProc;
                stdoutReader = proc.Stdout;
                isWarmFollowUp = (_workerTurnCount > 0 && !string.IsNullOrEmpty(conversationId) && string.Equals(_workerConvId, conversationId, StringComparison.OrdinalIgnoreCase));
            }

            try
            {
                bool readyNow;
                lock (_workerLock) { readyNow = _workerReady; }
                if (!readyNow)
                {
                    if (emit != null) emit("status", new Dictionary<string, object> { { "phase", "Warming Antigravity engine..." } });
                    if (!_workerInitEvent.Wait(20000))
                        throw new TimeoutException("Timed out initializing local agy.exe worker.");
                    lock (_workerLock)
                    {
                        if (!string.IsNullOrEmpty(_workerInitError))
                            throw new InvalidOperationException(_workerInitError);
                        if (_workerProc != proc || !IsWorkerAliveLocked())
                            throw new OperationCanceledException("Request cancelled.");
                    }
                }

                if (_chatCancelled)
                    throw new OperationCanceledException("Request cancelled.");

                lock (_workerLock)
                {
                    initConvId = _workerConvId;
                    isWarmFollowUp = (_workerTurnCount > 0 && !string.IsNullOrEmpty(initConvId));
                }

                string prompt = BuildPrompt(body, webEnabled, initConvId, isWarmFollowUp);
                var payload = new Dictionary<string, object>
                {
                    { "event", "user" },
                    { "message", new Dictionary<string, object> { { "role", "user" }, { "content", prompt } } }
                };
                byte[] lineBytes = _utf8NoBom.GetBytes(SerializeJson(payload) + "\n");
                proc.Stdin.Write(lineBytes, 0, lineBytes.Length);
                proc.Stdin.Flush();

                if (emit != null) emit("status", new Dictionary<string, object> { { "phase", "Thinking..." }, { "conversationId", initConvId } });

                var textBuf = new StringBuilder();
                string finalResponse = null;
                string returnedConv = initConvId;
                bool timedOut = false;

                using (var timeoutTimer = new System.Threading.Timer(_ =>
                {
                    timedOut = true;
                    lock (_workerLock)
                    {
                        if (_workerProc == proc)
                        {
                            KillWorkerLocked();
                        }
                    }
                }, null, (long)timeoutSec * 1000L, Timeout.Infinite))
                {
                    while (true)
                    {
                        if (_chatCancelled)
                            throw new OperationCanceledException("Request cancelled.");
                        if (timedOut)
                            throw new TimeoutException("Antigravity timed out after " + timeoutSec + "s.");

                        string trimmed = null;
                        lock (_workerLock)
                        {
                            if (_workerPendingLines.Count > 0)
                                trimmed = _workerPendingLines.Dequeue();
                        }
                        if (trimmed == null)
                        {
                            string raw = stdoutReader.ReadLine();
                            if (raw == null)
                            {
                                if (timedOut) throw new TimeoutException("Antigravity timed out after " + timeoutSec + "s.");
                                if (_chatCancelled) throw new OperationCanceledException("Request cancelled.");
                                throw new InvalidOperationException("Local agy.exe worker stopped unexpectedly.");
                            }
                            trimmed = raw.Trim();
                            if (trimmed.Length == 0) continue;
                        }

                        var ev = ExtractJsonObject(trimmed);
                        if (ev == null) continue;
                        string evType = GetStr(ev, "event", "");

                        if (evType == "step_update")
                        {
                            object suObj;
                            if (ev.TryGetValue("step_update", out suObj) && suObj is Dictionary<string, object>)
                            {
                                var su = (Dictionary<string, object>)suObj;
                                string suCid = GetStr(su, "conversation_id", "");
                                if (!string.IsNullOrEmpty(suCid)) returnedConv = suCid;

                                string stepType = GetStr(su, "step_type", "");
                                string state = GetStr(su, "state", "");
                                string delta = GetStr(su, "text_delta", "");

                                if (stepType == "tool" && state == "ACTIVE")
                                {
                                    string toolName = GetStr(su, "tool_name", "");
                                    if (emit != null) emit("status", new Dictionary<string, object> { { "phase", FormatToolPhase(toolName) }, { "tool", toolName }, { "conversationId", returnedConv } });
                                }
                                else if (stepType == "agent_response" && !string.IsNullOrEmpty(delta))
                                {
                                    if (firstTokenMs < 0) firstTokenMs = sw.ElapsedMilliseconds;
                                    textBuf.Append(delta);
                                    if (emit != null) emit("delta", new Dictionary<string, object> { { "text", delta } });
                                }
                            }
                        }
                        else if (evType == "result")
                        {
                            object resObj;
                            if (ev.TryGetValue("result", out resObj) && resObj is Dictionary<string, object>)
                            {
                                var resDict = (Dictionary<string, object>)resObj;
                                string rCid = GetStr(resDict, "conversation_id", "");
                                if (!string.IsNullOrEmpty(rCid)) returnedConv = rCid;
                                string status = GetStr(resDict, "status", "");
                                string errField = GetStr(resDict, "error", "");
                                if (string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(errField))
                                    throw new InvalidOperationException(string.IsNullOrEmpty(errField) ? "Local Antigravity returned an error." : errField);
                                finalResponse = GetStr(resDict, "response", "");
                            }
                            break;
                        }
                    }
                }

                sw.Stop();
                string rawAnswer = !string.IsNullOrWhiteSpace(finalResponse) ? finalResponse.Trim() : textBuf.ToString().Trim();
                List<Dictionary<string, object>> images;
                List<Dictionary<string, object>> sources;
                string answer = HarvestMediaAndSources(rawAnswer, token, out images, out sources).Trim();
                if (string.IsNullOrWhiteSpace(answer) && images.Count == 0)
                    throw new InvalidOperationException("Local Antigravity returned an empty response.");

                lock (_workerLock)
                {
                    if (_workerProc == proc)
                    {
                        _workerConvId = returnedConv;
                        _workerTurnCount++;
                    }
                }

                // Always use Stopwatch per-turn wall-clock ms (locale-safe & never cumulative across turns!)
                var resultPayload = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "answer", answer },
                    { "images", images },
                    { "sources", sources },
                    { "conversationId", returnedConv },
                    { "webEnabled", webEnabled },
                    { "model", string.IsNullOrEmpty(model) ? ReadDefaultModel() : model },
                    { "answeredAt", DateTime.UtcNow.ToString("o") },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "firstTokenMs", firstTokenMs >= 0 ? (object)firstTokenMs : null },
                    { "warm", isWarmFollowUp || readyNow },
                    { "engine", webEnabled ? "Local Antigravity (Full + Web)" : "Local Antigravity (Snapshot)" }
                };
                return resultPayload;
            }
            catch
            {
                lock (_workerLock)
                {
                    if (_workerProc == proc) KillWorkerLocked();
                }
                throw;
            }
            finally
            {
                lock (_workerLock) { _workerBusy = false; }
            }
        }

        private static void WriteSseEvent(Stream os, string eventName, object data)
        {
            string msg = "event: " + eventName + "\ndata: " + SerializeJson(data) + "\n\n";
            byte[] bytes = _utf8NoBom.GetBytes(msg);
            os.Write(bytes, 0, bytes.Length);
            os.Flush();
        }

        private static Dictionary<string, object> RunGeminiApiTurn(
            Dictionary<string, object> body,
            string token,
            string conversationId,
            bool webEnabled,
            int timeoutSec,
            bool isFallback,
            string fallbackReason,
            Action<string, object> emit)
        {
            string apiKey = ResolveGeminiApiKey();
            if (string.IsNullOrEmpty(apiKey))
                throw new InvalidOperationException("GEMINI_API_KEY environment variable is not set.");

            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }

            _chatCancelled = false;
            var sw = Stopwatch.StartNew();
            long firstTokenMs = -1;

            if (emit != null)
            {
                string phase = isFallback
                    ? "Falling back to Gemini API (Helium Medium)..."
                    : "Calling Gemini API (Helium Medium)...";
                emit("status", new Dictionary<string, object> { { "phase", phase }, { "conversationId", conversationId } });
            }

            string prompt = BuildPrompt(body, true, conversationId, false);
            var userParts = new List<object> { new Dictionary<string, object> { { "text", prompt } } };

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
                    try
                    {
                        var fi = new FileInfo(abs);
                        string mt = GetStr(d, "mimeType", "").Split(';')[0].Trim().ToLowerInvariant();
                        if ((mt.StartsWith("image/") || mt == "application/pdf" || mt.StartsWith("audio/")) && fi.Length <= 8L * 1024L * 1024L)
                        {
                            userParts.Add(new Dictionary<string, object>
                            {
                                { "inlineData", new Dictionary<string, object> { { "mimeType", mt }, { "data", Convert.ToBase64String(File.ReadAllBytes(abs)) } } }
                            });
                        }
                        else if (fi.Length <= 128L * 1024L)
                        {
                            userParts.Add(new Dictionary<string, object> { { "text", "\n--- Attached file: " + GetStr(d, "name", fn) + " ---\n" + File.ReadAllText(abs, Encoding.UTF8) } });
                        }
                    }
                    catch { }
                }
            }

            string qRaw = GetStr(body, "question", "").Trim();
            bool mapsMode = qRaw.StartsWith("/maps ", StringComparison.OrdinalIgnoreCase);
            var toolsList = mapsMode
                ? new List<object> { new Dictionary<string, object> { { "google_maps", new Dictionary<string, object>() } } }
                : new List<object>
                {
                    new Dictionary<string, object> { { "google_search", new Dictionary<string, object>() } },
                    new Dictionary<string, object> { { "url_context", new Dictionary<string, object>() } },
                    new Dictionary<string, object> { { "code_execution", new Dictionary<string, object>() } }
                };
            string sysText = mapsMode
                ? "You have Google Maps grounding enabled. Provide accurate real-world places, addresses, hours, and directions concisely in Markdown."
                : "You are SysDeck Copilot with live Google Search, URL Context (can read linked URLs), and Python Code Execution enabled. Use Google Search for live facts, drivers, hardware prices, or news; URL Context for links; Python Code Execution for calculations. Answer concisely in clean Markdown and cite sources.";
            var reqBody = new Dictionary<string, object>
            {
                { "contents", new List<object> { new Dictionary<string, object> { { "role", "user" }, { "parts", userParts } } } },
                { "systemInstruction", new Dictionary<string, object> { { "parts", new List<object> { new Dictionary<string, object> { { "text", sysText } } } } } },
                { "tools", toolsList },
                { "generationConfig", new Dictionary<string, object> { { "thinkingConfig", new Dictionary<string, object> { { "thinkingLevel", ApiThinkingLevel } } } } }
            };

            byte[] payloadBytes = _utf8NoBom.GetBytes(SerializeJson(reqBody));
            string url = "https://generativelanguage.googleapis.com/v1beta/models/" + ApiEndpointModel + ":streamGenerateContent?alt=sse";
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.Headers["x-goog-api-key"] = apiKey;
            req.Timeout = Math.Max(30, timeoutSec) * 1000;
            req.ReadWriteTimeout = req.Timeout;
            req.ContentLength = payloadBytes.Length;

            lock (_procLock) { _activeApiReq = req; }
            var textBuf = new StringBuilder();
            var groundingSources = new List<Dictionary<string, object>>();
            var seenGroundingUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string lastSearchQuery = "";
            System.Threading.Timer timeoutTimer = null;
            try
            {
                timeoutTimer = new System.Threading.Timer(_ => { try { req.Abort(); } catch { } }, null, req.Timeout, Timeout.Infinite);
                using (var rs = req.GetRequestStream()) rs.Write(payloadBytes, 0, payloadBytes.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var stream = resp.GetResponseStream())
                using (var reader = new StreamReader(stream, _utf8NoBom))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (_chatCancelled) throw new OperationCanceledException("Request cancelled.");
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        string json = line.Substring(5).Trim();
                        if (string.IsNullOrEmpty(json) || json == "[DONE]") continue;
                        var obj = ExtractJsonObject(json);
                        if (obj == null) continue;
                        object candsObj;
                        if (!obj.TryGetValue("candidates", out candsObj)) continue;
                        var cands = candsObj as System.Collections.ArrayList;
                        if (cands == null || cands.Count == 0) continue;
                        var cand = cands[0] as Dictionary<string, object>;
                        object gmObj;
                        if (cand != null && cand.TryGetValue("groundingMetadata", out gmObj) && gmObj is Dictionary<string, object>)
                        {
                            var gm = (Dictionary<string, object>)gmObj;
                            object wsqObj;
                            if (gm.TryGetValue("webSearchQueries", out wsqObj) && wsqObj is System.Collections.ArrayList)
                            {
                                var wsq = (System.Collections.ArrayList)wsqObj;
                                if (wsq.Count > 0 && wsq[0] != null)
                                {
                                    string sq = wsq[0].ToString().Trim();
                                    if (!string.IsNullOrEmpty(sq) && sq != lastSearchQuery)
                                    {
                                        lastSearchQuery = sq;
                                        if (emit != null) emit("status", new Dictionary<string, object> { { "phase", "Searching Google: " + Truncate(sq, 40) }, { "conversationId", conversationId } });
                                    }
                                }
                            }
                            object gChunksObj;
                            if (gm.TryGetValue("groundingChunks", out gChunksObj) && gChunksObj is System.Collections.ArrayList)
                            {
                                foreach (object gco in (System.Collections.ArrayList)gChunksObj)
                                {
                                    if (groundingSources.Count >= 12) break;
                                    var gc = gco as Dictionary<string, object>;
                                    if (gc == null) continue;
                                    object srcObj = null;
                                    if (!gc.TryGetValue("web", out srcObj)) gc.TryGetValue("maps", out srcObj);
                                    var src = srcObj as Dictionary<string, object>;
                                    if (src == null) continue;
                                    string uri = GetStr(src, "uri", "").Trim();
                                    string ttl = GetStr(src, "title", "").Trim();
                                    if (!string.IsNullOrEmpty(uri) && uri.StartsWith("http", StringComparison.OrdinalIgnoreCase) && seenGroundingUrls.Add(uri))
                                        groundingSources.Add(new Dictionary<string, object> { { "title", string.IsNullOrEmpty(ttl) ? uri : Truncate(ttl, 80) }, { "url", uri } });
                                }
                            }
                        }
                        object contentObj;
                        if (cand == null || !cand.TryGetValue("content", out contentObj)) continue;
                        var content = contentObj as Dictionary<string, object>;
                        object partsObj;
                        if (content == null || !content.TryGetValue("parts", out partsObj)) continue;
                        var parts = partsObj as System.Collections.ArrayList;
                        if (parts == null) continue;
                        foreach (object po in parts)
                        {
                            var part = po as Dictionary<string, object>;
                            if (part == null) continue;
                            object thObj;
                            if (part.TryGetValue("thought", out thObj) && thObj is bool && (bool)thObj) continue;
                            string delta = GetStr(part, "text", "");
                            if (string.IsNullOrEmpty(delta))
                            {
                                object ecObj;
                                if (part.TryGetValue("executableCode", out ecObj) && ecObj is Dictionary<string, object>)
                                {
                                    string code = GetStr((Dictionary<string, object>)ecObj, "code", "").Trim();
                                    if (!string.IsNullOrEmpty(code)) delta = "\n```python\n" + code + "\n```\n";
                                }
                                object erObj;
                                if (string.IsNullOrEmpty(delta) && part.TryGetValue("codeExecutionResult", out erObj) && erObj is Dictionary<string, object>)
                                {
                                    string outStr = GetStr((Dictionary<string, object>)erObj, "output", "").Trim();
                                    if (!string.IsNullOrEmpty(outStr)) delta = "\n```text\n# Output\n" + outStr + "\n```\n";
                                }
                            }
                            if (!string.IsNullOrEmpty(delta))
                            {
                                if (firstTokenMs < 0) firstTokenMs = sw.ElapsedMilliseconds;
                                textBuf.Append(delta);
                                if (emit != null) emit("delta", new Dictionary<string, object> { { "text", delta } });
                            }
                        }
                    }
                }
            }
            catch (WebException wex)
            {
                if (_chatCancelled) throw new OperationCanceledException("Request cancelled.");
                string msg = wex.Message;
                try
                {
                    if (wex.Response != null)
                    {
                        using (var es = wex.Response.GetResponseStream())
                        using (var er = new StreamReader(es, _utf8NoBom))
                        {
                            string raw = er.ReadToEnd();
                            var eo = ExtractJsonObject(raw);
                            object inner;
                            if (eo != null && eo.TryGetValue("error", out inner) && inner is Dictionary<string, object>)
                                msg = "Gemini API: " + GetStr((Dictionary<string, object>)inner, "message", raw);
                            else if (!string.IsNullOrEmpty(raw))
                                msg = raw;
                        }
                    }
                }
                catch { }
                throw new InvalidOperationException(Truncate(msg, 400));
            }
            finally
            {
                if (timeoutTimer != null) timeoutTimer.Dispose();
                lock (_procLock) { if (_activeApiReq == req) _activeApiReq = null; }
            }

            sw.Stop();
            List<Dictionary<string, object>> images;
            List<Dictionary<string, object>> sources;
            string answer = HarvestMediaAndSources(textBuf.ToString().Trim(), token, out images, out sources).Trim();
            foreach (var gs in groundingSources)
            {
                if (sources.Count >= 12) break;
                string gUrl = GetStr(gs, "url", "");
                bool exists = false;
                foreach (var ex in sources) { if (string.Equals(GetStr(ex, "url", ""), gUrl, StringComparison.OrdinalIgnoreCase)) { exists = true; break; } }
                if (!exists) sources.Add(gs);
            }
            if (string.IsNullOrWhiteSpace(answer))
                throw new InvalidOperationException("Gemini API returned an empty response.");

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "answer", answer },
                { "images", images },
                { "sources", sources },
                { "conversationId", conversationId },
                { "webEnabled", true },
                { "model", ApiModelId },
                { "answeredAt", DateTime.UtcNow.ToString("o") },
                { "durationMs", sw.ElapsedMilliseconds },
                { "firstTokenMs", firstTokenMs >= 0 ? (object)firstTokenMs : null },
                { "warm", true },
                { "fallback", isFallback },
                { "engine", isFallback ? "Gemini API (Helium Medium + Tools · fallback)" : "Gemini API (Helium Medium + Tools)" }
            };
        }

        private static Dictionary<string, object> ExecuteAskWithFallback(
            Dictionary<string, object> body,
            string token,
            string rawModel,
            string conversationId,
            bool webEnabled,
            Action<string, object> emit)
        {
            string chosenModel = NormalizeModel(rawModel);
            if (chosenModel == ApiModelId)
                return RunGeminiApiTurn(body, token, conversationId, false, 180, false, "", emit);

            try
            {
                return RunWarmStreamTurn(body, token, chosenModel, conversationId, webEnabled, 180, emit);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!_chatCancelled && HasGeminiApiKey())
                {
                    return RunGeminiApiTurn(body, token, conversationId, webEnabled, 180, true, ex.Message, emit);
                }
                throw;
            }
        }

        public static void AskStream(Dictionary<string, object> body, string token, HttpListenerResponse res)
        {
            res.StatusCode = 200;
            res.ContentType = "text/event-stream; charset=utf-8";
            res.SendChunked = true;
            res.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            res.Headers["X-Accel-Buffering"] = "no";

            var sw = Stopwatch.StartNew();
            object emitLock = new object();
            bool clientGone = false;

            using (var os = res.OutputStream)
            {
                Action<string, object> emit = (evt, payload) =>
                {
                    if (clientGone) return;
                    lock (emitLock)
                    {
                        if (clientGone) return;
                        try { WriteSseEvent(os, evt, payload); }
                        catch { clientGone = true; CancelActive(); }
                    }
                };

                try
                {
                    string question = GetStr(body, "question", "").Trim();
                    bool hasAttachments = false;
                    object attObj;
                    if (body != null && body.TryGetValue("attachments", out attObj) && attObj is System.Collections.ICollection)
                        hasAttachments = ((System.Collections.ICollection)attObj).Count > 0;

                    if (string.IsNullOrEmpty(question) && !hasAttachments)
                    {
                        emit("error", new Dictionary<string, object> { { "ok", false }, { "message", "Question or attachment required." }, { "durationMs", 0 } });
                        return;
                    }

                    string model = GetStr(body, "model", "").Trim();
                    string conversationId = GetStr(body, "conversationId", "").Trim();
                    if (!IsSafeConversationId(conversationId)) conversationId = "";
                    bool webEnabled = GetBool(body, "webEnabled", true);

                    var result = ExecuteAskWithFallback(body, token, model, conversationId, webEnabled, emit);
                    emit("done", result);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    emit("error", new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", ex.Message },
                        { "durationMs", sw.ElapsedMilliseconds }
                    });
                }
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

            string model = GetStr(body, "model", "").Trim();
            string conversationId = GetStr(body, "conversationId", "").Trim();
            if (!IsSafeConversationId(conversationId)) conversationId = "";
            bool webEnabled = GetBool(body, "webEnabled", true);

            var sw = Stopwatch.StartNew();
            try
            {
                return ExecuteAskWithFallback(body, token, model, conversationId, webEnabled, null);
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
