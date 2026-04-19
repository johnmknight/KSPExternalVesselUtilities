using System;
using System.IO;
using System.Net;
using System.Threading;
using UnityEngine;

namespace KSPEVU.Http
{
    /// <summary>
    /// Minimal HttpListener serving two folders:
    ///   /vessel/&lt;hash&gt;.glb  → cache folder (glTF files)
    ///   /viewer/...           → bundled viewer HTML + lib
    ///   /                     → redirect to /viewer/
    ///
    /// Tries to bind to <c>http://+:{port}/</c> (all interfaces) so
    /// LAN consumers can fetch. On Windows that usually requires a
    /// netsh http urlacl reservation; if the bind fails we fall back
    /// to <c>http://localhost:{port}/</c> (loopback-only) and log a
    /// helpful note. The web viewer either way runs on the same
    /// machine as KSP, so localhost-only is fine for solo use.
    /// </summary>
    public class ModelServer : IDisposable
    {
        private readonly int _port;
        private readonly string _cacheDir;
        private readonly string _viewerDir;

        private HttpListener _listener;
        private Thread _worker;
        private volatile bool _stopRequested;

        public ModelServer(int port, string cacheDir, string viewerDir)
        {
            _port = port;
            _cacheDir = cacheDir;
            _viewerDir = viewerDir;
        }

        /// <summary>
        /// Start the listener on a background thread. Idempotent — a
        /// second call while running is a no-op.
        /// </summary>
        public void Start()
        {
            if (_listener != null) return;

            _listener = new HttpListener();

            // First try to bind on all interfaces so LAN browsers can
            // reach us. If the process doesn't have permission, fall
            // back to localhost-only which always works without admin.
            try
            {
                _listener.Prefixes.Add($"http://+:{_port}/");
                _listener.Start();
                Debug.Log($"{KSPEVUPlugin.LogPrefix} HTTP listener bound to http://+:{_port}/ (LAN-accessible)");
            }
            catch (HttpListenerException ex)
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} could not bind wildcard prefix (" +
                    $"{ex.Message}). Falling back to localhost-only. " +
                    $"For LAN access, run: netsh http add urlacl url=http://+:{_port}/ user=Everyone");
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{_port}/");
                try
                {
                    _listener.Start();
                    Debug.Log($"{KSPEVUPlugin.LogPrefix} HTTP listener bound to http://localhost:{_port}/");
                }
                catch (Exception ex2)
                {
                    Debug.LogError($"{KSPEVUPlugin.LogPrefix} HTTP listener failed to start: {ex2.Message}");
                    _listener = null;
                    return;
                }
            }

            _stopRequested = false;
            _worker = new Thread(AcceptLoop) { IsBackground = true, Name = "KSPEVU-HTTP" };
            _worker.Start();
        }

        public void Dispose()
        {
            _stopRequested = true;
            try
            {
                if (_listener != null && _listener.IsListening) _listener.Stop();
            }
            catch { /* ignore */ }
            try
            {
                if (_worker != null && _worker.IsAlive)
                    _worker.Join(TimeSpan.FromMilliseconds(500));
            }
            catch { /* ignore */ }
            _listener = null;
            _worker = null;
        }

        // ─── Accept loop (background thread) ───────────────────────

        private void AcceptLoop()
        {
            while (!_stopRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch
                {
                    // Thrown when Stop() is called — exit the loop.
                    break;
                }
                try
                {
                    Handle(ctx);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"{KSPEVUPlugin.LogPrefix} HTTP handler error: {ex.GetType().Name}: {ex.Message}");
                    SafeClose(ctx.Response, 500, "internal error");
                }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            string path = req.Url.AbsolutePath ?? "/";

            // Basic CORS — viewer may be opened from file:// or a
            // different host, and we're serving our own data freely.
            // Allow PUT for the overrides endpoint plus the standard
            // GET; the OPTIONS pre-flight is handled below.
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, PUT, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type";

            // Pre-flight CORS for the PUT /overrides endpoint.
            if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            if (path == "/" || path == "")
            {
                res.StatusCode = 302;
                res.Headers["Location"] = "/viewer/";
                res.Close();
                return;
            }

            if (path.StartsWith("/vessel/", StringComparison.OrdinalIgnoreCase))
            {
                ServeFromDir(res, _cacheDir, path.Substring("/vessel/".Length));
                return;
            }

            // Per-design shroud-visibility overrides. Keyed by the
            // structural hash so two builds of the same design share
            // overrides. File lives next to the .glb in the cache:
            //   <cacheDir>/<hash>.overrides.json
            //
            // GET returns {} if missing (so the viewer always gets a
            // valid JSON object); PUT writes the body atomically
            // (write to tmp + rename) so a partial write can never
            // leave a malformed file on disk.
            if (path.StartsWith("/overrides/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = path.Substring("/overrides/".Length);
                HandleOverrides(req, res, rest);
                return;
            }

            if (path.StartsWith("/viewer", StringComparison.OrdinalIgnoreCase))
            {
                // Strip the /viewer prefix. Rooting at the viewer dir.
                string rel = path.Length > "/viewer".Length
                    ? path.Substring("/viewer".Length).TrimStart('/')
                    : "";
                if (string.IsNullOrEmpty(rel)) rel = "index.html";
                ServeFromDir(res, _viewerDir, rel);
                return;
            }

            SafeClose(res, 404, "not found");
        }

        // ─── Overrides endpoint ────────────────────────────────────

        // Validate hash filename, then GET (reads file or returns {})
        // or PUT (writes body atomically). Anything else => 405.
        private void HandleOverrides(HttpListenerRequest req, HttpListenerResponse res, string fileRel)
        {
            // Expected filename: <hash>.json. Hash is hex
            // (alphanumeric only) and 64 chars (SHA-256). Reject
            // anything that doesn't match - keeps path-traversal and
            // garbage requests from creating odd files in the cache.
            if (string.IsNullOrEmpty(fileRel) ||
                !fileRel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                SafeClose(res, 400, "expected /overrides/<hash>.json");
                return;
            }
            string hash = fileRel.Substring(0, fileRel.Length - ".json".Length);
            if (!IsHexHash(hash))
            {
                SafeClose(res, 400, "invalid hash");
                return;
            }

            string fullPath = Path.Combine(_cacheDir, hash + ".overrides.json");

            if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                ServeOverridesGet(res, fullPath);
                return;
            }
            if (string.Equals(req.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
            {
                ServeOverridesPut(req, res, fullPath);
                return;
            }
            SafeClose(res, 405, "method not allowed");
        }

        private static void ServeOverridesGet(HttpListenerResponse res, string path)
        {
            try
            {
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                res.Headers["Cache-Control"] = "no-cache";

                if (!File.Exists(path))
                {
                    // Treat missing as "no overrides yet" - return
                    // an empty object so the viewer never has to
                    // distinguish absent-vs-empty.
                    byte[] empty = System.Text.Encoding.UTF8.GetBytes("{}");
                    res.ContentLength64 = empty.Length;
                    res.OutputStream.Write(empty, 0, empty.Length);
                    res.Close();
                    return;
                }

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    res.ContentLength64 = fs.Length;
                    fs.CopyTo(res.OutputStream);
                }
                res.Close();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} overrides GET failed for '{path}': {ex.Message}");
                try { res.Close(); } catch { }
            }
        }

        // Cap bodies at 64KB - way more than any realistic override
        // file (< 100 names typically). Bigger requests are rejected
        // outright so a runaway viewer can't fill the cache directory.
        private const int OVERRIDES_MAX_BYTES = 64 * 1024;

        private static void ServeOverridesPut(
            HttpListenerRequest req,
            HttpListenerResponse res,
            string path)
        {
            try
            {
                if (req.ContentLength64 > OVERRIDES_MAX_BYTES)
                {
                    SafeClose(res, 413, "override file too large");
                    return;
                }

                // Read body fully into memory. Cap it ourselves in case
                // ContentLength64 is -1 (chunked transfer).
                byte[] buffer = new byte[OVERRIDES_MAX_BYTES + 1];
                int total = 0;
                int n;
                while ((n = req.InputStream.Read(buffer, total, buffer.Length - total)) > 0)
                {
                    total += n;
                    if (total > OVERRIDES_MAX_BYTES)
                    {
                        SafeClose(res, 413, "override file too large");
                        return;
                    }
                }

                // Sanity: body must be valid JSON object. We don't
                // parse it (no JSON dep available in the plugin
                // context), but we do require it to start with '{'
                // and end with '}' after trimming whitespace.
                string asText = System.Text.Encoding.UTF8.GetString(buffer, 0, total).Trim();
                if (asText.Length < 2 || asText[0] != '{' || asText[asText.Length - 1] != '}')
                {
                    SafeClose(res, 400, "body must be a JSON object");
                    return;
                }

                // Atomic write: tmp + rename. A crash mid-write
                // leaves the previous file intact instead of a
                // truncated one.
                string tmpPath = path + ".tmp";
                File.WriteAllBytes(tmpPath, System.Text.Encoding.UTF8.GetBytes(asText));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmpPath, path);

                res.StatusCode = 204; // no content
                res.Close();
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} overrides PUT failed for '{path}': {ex.Message}");
                SafeClose(res, 500, "write failed");
            }
        }

        // Cheap allow-list. Hash is exactly 64 lowercase hex chars
        // (SHA-256 hex digest).
        private static bool IsHexHash(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok) return false;
            }
            return true;
        }

        // ─── Static file serving ──────────────────────────────────

        private static void ServeFromDir(HttpListenerResponse res, string baseDir, string relPath)
        {
            // Resolve + normalise to block path-traversal (../) attacks.
            string full = Path.GetFullPath(Path.Combine(baseDir, relPath));
            string baseFull = Path.GetFullPath(baseDir);
            if (!full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
            {
                SafeClose(res, 403, "forbidden");
                return;
            }

            if (!File.Exists(full))
            {
                SafeClose(res, 404, "not found");
                return;
            }

            try
            {
                res.StatusCode = 200;
                res.ContentType = GuessContentType(full);
                res.Headers["Cache-Control"] = "no-cache";

                // Stream file to response so big glTF blobs don't need
                // to fit in RAM twice.
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    res.ContentLength64 = fs.Length;
                    fs.CopyTo(res.OutputStream);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} HTTP serve failed for '{full}': {ex.Message}");
            }
            finally
            {
                try { res.Close(); } catch { }
            }
        }

        private static void SafeClose(HttpListenerResponse res, int status, string body)
        {
            try
            {
                res.StatusCode = status;
                byte[] b = System.Text.Encoding.UTF8.GetBytes(body);
                res.ContentLength64 = b.Length;
                res.OutputStream.Write(b, 0, b.Length);
                res.Close();
            }
            catch { /* response may already be closed */ }
        }

        private static string GuessContentType(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".html":
                case ".htm": return "text/html; charset=utf-8";
                case ".js":  return "application/javascript; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".glb": return "model/gltf-binary";
                case ".gltf": return "model/gltf+json";
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                default: return "application/octet-stream";
            }
        }
    }
}
