using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace KokomiCollector
{
    public sealed class HttpServer
    {
        private readonly CollectorApp _app;
        private readonly HttpListener _listener;
        public readonly int Port;
        private readonly byte[] _indexHtml;
        private readonly string _pageVersion;
        private readonly byte[] _iconIco;
        private readonly byte[] _iconPng;
        private volatile bool _stopped = false;
        private static readonly Regex MD5_RE = new Regex(@"^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TOK_RE = new Regex(@"^[0-9a-f]{24}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private HttpServer(CollectorApp app, HttpListener listener, int port)
        {
            _app = app;
            _listener = listener;
            Port = port;
            byte[] rawHtml = ReadResource("index.html");
            _iconIco = ReadResource("icon.ico");
            _iconPng = ReadResource("icon.png");
            _pageVersion = Md5Short(rawHtml);
            string htmlStr = Encoding.UTF8.GetString(rawHtml);
            htmlStr = htmlStr.Replace("<body data-ver=\"\">", "<body data-ver=\"" + _pageVersion + "\">");
            htmlStr = htmlStr.Replace("?v=round", "?v=" + _pageVersion);
            _indexHtml = new UTF8Encoding(false).GetBytes(htmlStr);
        }

        private static byte[] ReadResource(string name)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return new byte[0];
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private static string Md5Short(byte[] data)
        {
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(data);
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool ProbeSelf(int port)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/status");
                req.Proxy = null;
                req.Timeout = 800;
                req.ReadWriteTimeout = 800;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    if ((int)resp.StatusCode != 200) return false;
                    string body = sr.ReadToEnd();
                    return body.IndexOf("\"counts\"", StringComparison.Ordinal) >= 0 && body.IndexOf("\"collector\"", StringComparison.Ordinal) >= 0;
                }
            }
            catch { return false; }
        }

        public static HttpServer StartWithFallback(CollectorApp app, int preferredPort, out bool alreadyRunning)
        {
            alreadyRunning = false;
            for (int p = preferredPort; p <= preferredPort + 35; p++)
            {
                var hl = new HttpListener();
                hl.Prefixes.Add("http://127.0.0.1:" + p + "/");
                try
                {
                    hl.Start();
                    return new HttpServer(app, hl, p);
                }
                catch
                {
                    try { hl.Close(); } catch { }
                    if (ProbeSelf(p))
                    {
                        alreadyRunning = true;
                        return null;
                    }
                }
            }
            throw new InvalidOperationException("端口 " + preferredPort + "～" + (preferredPort + 35) + " 均被占用，无法启动服务");
        }

        public void RunAcceptLoop()
        {
            while (!_stopped && _listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(delegate { HandleContext(ctx); });
                }
                catch (HttpListenerException)
                {
                    if (_stopped) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!_stopped) Logger.Error("http", ex.Message);
                }
            }
        }

        public void Stop()
        {
            _stopped = true;
            try { _listener.Stop(); _listener.Close(); } catch { }
        }

        private bool IsTrusted(HttpListenerRequest req, bool isPost)
        {
            string host = req.Headers["Host"] ?? "";
            if (host != ("127.0.0.1:" + Port) && host != ("localhost:" + Port)) return false;
            string origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && origin != ("http://127.0.0.1:" + Port) && origin != ("http://localhost:" + Port))
                return false;
            if (isPost)
            {
                string path = req.Url.AbsolutePath;
                string ctype = req.ContentType ?? "";
                if ((path == "/api/inspect" || path == "/api/cards/upload") && ctype.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (req.ContentLength64 > 0 && !ctype.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        private static void SendBytes(HttpListenerResponse resp, int code, byte[] data, string contentType, string cacheControl, string contentDisposition)
        {
            resp.StatusCode = code;
            resp.ContentType = contentType;
            resp.Headers["Cache-Control"] = string.IsNullOrEmpty(cacheControl) ? "no-store" : cacheControl;
            if (!string.IsNullOrEmpty(contentDisposition))
                resp.Headers["Content-Disposition"] = contentDisposition;
            resp.ContentLength64 = data.Length;
            using (var os = resp.OutputStream)
                os.Write(data, 0, data.Length);
        }

        private static void SendJson(HttpListenerResponse resp, int code, object obj)
        {
            byte[] b = new UTF8Encoding(false).GetBytes(JsonUtil.Serialize(obj));
            SendBytes(resp, code, b, "application/json; charset=utf-8", "no-store", null);
        }

        private static void SendFile(HttpListenerResponse resp, string path, string contentType, string downloadName, bool cleanup)
        {
            try
            {
                var fi = new FileInfo(path);
                resp.StatusCode = 200;
                resp.ContentType = contentType;
                resp.Headers["Cache-Control"] = "no-store";
                resp.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(downloadName);
                resp.ContentLength64 = fi.Length;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var os = resp.OutputStream)
                    fs.CopyTo(os, 262144);
            }
            finally
            {
                if (cleanup) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
            }
        }

        private static Dictionary<string, string> ParseQuery(Uri url)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            string q = url.Query;
            if (string.IsNullOrEmpty(q)) return d;
            if (q[0] == '?') q = q.Substring(1);
            string[] parts = q.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                int eq = parts[i].IndexOf('=');
                if (eq >= 0)
                {
                    string k = Uri.UnescapeDataString(parts[i].Substring(0, eq).Replace('+', ' '));
                    string v = Uri.UnescapeDataString(parts[i].Substring(eq + 1).Replace('+', ' '));
                    d[k] = v;
                }
                else d[Uri.UnescapeDataString(parts[i].Replace('+', ' '))] = "";
            }
            return d;
        }

        private static string QGet(Dictionary<string, string> q, string k, string defVal)
        {
            string v;
            return q.TryGetValue(k, out v) && v != null ? v : defVal;
        }

        private static int QInt(Dictionary<string, string> q, string k, int defVal)
        {
            int n;
            return int.TryParse(QGet(q, k, ""), out n) ? n : defVal;
        }

        private static long QLong(Dictionary<string, string> q, string k, long defVal)
        {
            long n;
            return long.TryParse(QGet(q, k, ""), out n) ? n : defVal;
        }

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                string raw = sr.ReadToEnd();
                if (string.IsNullOrEmpty(raw)) return new Dictionary<string, object>();
                return JsonUtil.ParseDict(raw) ?? new Dictionary<string, object>();
            }
        }

        private static byte[] ReadRawBody(HttpListenerRequest req, long maxBytes)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                long total = 0;
                int r;
                while ((r = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += r;
                    if (total > maxBytes) throw new InvalidOperationException("文件太大");
                    ms.Write(buf, 0, r);
                }
                return ms.ToArray();
            }
        }

        private void HandleContext(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            try
            {
                bool isPost = string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);
                if (!IsTrusted(req, isPost)) { SendJson(resp, 403, new Dictionary<string, object> { { "error", "forbidden" } }); return; }

                string path = req.Url.AbsolutePath;
                var q = ParseQuery(req.Url);

                if (!isPost) HandleGet(path, q, resp);
                else HandlePost(path, q, req, resp);
            }
            catch (HttpListenerException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                Logger.Error("http", req.HttpMethod + " " + req.Url.PathAndQuery + " -> " + ex.Message);
                try { SendJson(resp, 500, new Dictionary<string, object> { { "error", ex.Message } }); } catch { }
            }
            finally
            {
                try { resp.Close(); } catch { }
            }
        }

        private void HandleGet(string path, Dictionary<string, string> q, HttpListenerResponse resp)
        {
            if (path == "/" || path == "/index.html")
            {
                SendBytes(resp, 200, _indexHtml, "text/html; charset=utf-8", "no-store", null);
                return;
            }
            if (path == "/favicon.ico")
            {
                SendBytes(resp, 200, _iconIco, "image/x-icon", "private, max-age=3600", null);
                return;
            }
            if (path == "/icon.png")
            {
                SendBytes(resp, 200, _iconPng, "image/png", "private, max-age=3600", null);
                return;
            }
            if (path == "/api/status")
            {
                SendJson(resp, 200, _app.BuildStatus(_pageVersion));
                return;
            }
            if (path == "/api/settings")
            {
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "settings", _app.Settings.PublicCopy() } });
                return;
            }
            if (path == "/api/list")
            {
                string view = QGet(q, "view", "yes");
                int lim = Math.Min(1000, Math.Max(1, QInt(q, "limit", 200)));
                int off = Math.Max(0, QInt(q, "offset", 0));
                if (view == "all")
                    SendJson(resp, 200, _app.Store.QueryMessages(QGet(q, "q", "").Trim(), QGet(q, "chat", ""), lim, off));
                else
                    SendJson(resp, 200, _app.Store.QueryPrompts(view, QGet(q, "q", "").Trim(), QGet(q, "chat", ""),
                        QLong(q, "since", 0), QGet(q, "sort", "new"), lim, off, QGet(q, "full", "") == "1",
                        QLong(q, "jump", 0), QLong(q, "newer", 0), QGet(q, "pic", "")));
                return;
            }
            if (path == "/api/prompts")
            {
                SendJson(resp, 200, _app.Store.ListPrompts(
                    QGet(q, "q", "").Trim(), QGet(q, "chat", ""),
                    QGet(q, "fav", "") == "1", QGet(q, "show", "yes"),
                    Math.Min(10000, Math.Max(1, QInt(q, "limit", 500)))));
                return;
            }
            if (path == "/api/messages")
            {
                SendJson(resp, 200, _app.Store.RecentMessages(QInt(q, "limit", 300), QGet(q, "chat", "")));
                return;
            }
            if (path == "/api/detail")
            {
                var d = _app.Store.Detail(QLong(q, "id", 0));
                if (d == null) SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } });
                else SendJson(resp, 200, d);
                return;
            }
            if (path == "/api/filters")
            {
                SendJson(resp, 200, new Dictionary<string, object> { { "chats", _app.Store.ChatsWithPrompts() } });
                return;
            }
            if (path == "/api/image")
            {
                string md5 = QGet(q, "md5", "").ToLowerInvariant();
                if (!MD5_RE.IsMatch(md5)) { SendJson(resp, 400, new Dictionary<string, object> { { "error", "bad md5" } }); return; }
                string fp = _app.Linker.ShownPath(md5, QGet(q, "p", "") == "1") ?? _app.Images.ShownPath(md5, QGet(q, "p", "") == "1");
                if (string.IsNullOrEmpty(fp) || !File.Exists(fp)) { SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } }); return; }
                string ext = Path.GetExtension(fp).ToLowerInvariant();
                string ctype = ext == ".png" ? "image/png" : ext == ".gif" ? "image/gif" : ext == ".webp" ? "image/webp" : ext == ".bmp" ? "image/bmp" : "image/jpeg";
                SendBytes(resp, 200, File.ReadAllBytes(fp), ctype, "private, max-age=86400", null);
                return;
            }
            if (path == "/api/thumb")
            {
                int size = Math.Max(64, Math.Min(1200, QInt(q, "s", 160)));
                string md5 = QGet(q, "md5", "").ToLowerInvariant();
                string file = QGet(q, "file", "");
                string src = null, key = null;
                if (MD5_RE.IsMatch(md5))
                {
                    bool plain = QGet(q, "p", "") == "1";
                    src = _app.Linker.ShownPath(md5, plain) ?? _app.Images.ShownPath(md5, plain);
                    key = md5 + (plain ? "_p" : "");
                }
                else if (!string.IsNullOrEmpty(file))
                {
                    src = _app.Images.PreviewPathOf(file);
                    if (!string.IsNullOrEmpty(src)) key = "pv_" + Md5Short(Encoding.UTF8.GetBytes(file));
                }
                if (string.IsNullOrEmpty(src)) { SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } }); return; }
                string ctype;
                byte[] bytes = _app.Images.GetOrMakeThumb(src, key, size, out ctype);
                if (bytes == null) { SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } }); return; }
                SendBytes(resp, 200, bytes, ctype, "private, max-age=86400", null);
                return;
            }
            if (path == "/api/preview-image")
            {
                string fp = _app.Images.PreviewPathOf(QGet(q, "file", QGet(q, "key", "")));
                if (string.IsNullOrEmpty(fp) || !File.Exists(fp)) { SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } }); return; }
                SendBytes(resp, 200, File.ReadAllBytes(fp), "image/png", "private, max-age=86400", null);
                return;
            }
            if (path == "/api/meta")
            {
                string md5 = QGet(q, "md5", "").ToLowerInvariant();
                bool plain = QGet(q, "p", "") == "1";
                string fp = !string.IsNullOrEmpty(md5)
                    ? (MD5_RE.IsMatch(md5) ? (_app.Linker.ShownPath(md5, plain) ?? _app.Images.ShownPath(md5, plain)) : null)
                    : _app.Images.PreviewPathOf(QGet(q, "file", QGet(q, "key", "")));
                if (string.IsNullOrEmpty(fp) || !File.Exists(fp))
                {
                    SendJson(resp, 404, new Dictionary<string, object> { { "ok", false }, { "message", "找不到这张图" } });
                    return;
                }
                var m = ImageService.MetaReply(File.ReadAllBytes(fp));
                m["mix"] = !string.IsNullOrEmpty(md5) ? _app.Store.GetImgMeta(md5).Mix : 0;
                SendJson(resp, 200, m);
                return;
            }
            if (path == "/api/inspect-image")
            {
                byte[] png = _app.Images.GetDroppedImage(QGet(q, "k", ""));
                if (png == null) SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } });
                else SendBytes(resp, 200, png, "image/png", "no-store", null);
                return;
            }
            if (path == "/api/ai/usage") { SendJson(resp, 200, _app.Store.AiUsage()); return; }
            if (path == "/api/ai/agent-status")
            {
                string kind = QGet(q, "kind", QGet(q, "backend", "claude_code"));
                bool fresh = QGet(q, "fresh", "") == "1" || QGet(q, "fresh", "").Equals("true", StringComparison.OrdinalIgnoreCase);
                var st = _app.Ai.AgentStatus(kind, fresh);
                if (!st.ContainsKey("ok")) st["ok"] = true;
                SendJson(resp, 200, st);
                return;
            }
            if (path == "/api/ai/models")
            {
                string kind = QGet(q, "backend", QGet(q, "kind", _app.Settings.GetStr("ai_backend", "claude_code")));
                bool fresh = QGet(q, "fresh", "") == "1" || QGet(q, "fresh", "").Equals("true", StringComparison.OrdinalIgnoreCase);
                SendJson(resp, 200, _app.Ai.AgentModels(kind, fresh));
                return;
            }
            if (path == "/api/nai/usage") { SendJson(resp, 200, _app.Store.NaiUsage()); return; }
            if (path == "/api/stats/collect") { SendJson(resp, 200, _app.Store.CollectStats()); return; }
            if (path == "/api/update/check")
            {
                _app.Updater.CheckNow();
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "update", _app.Updater.Status() } });
                return;
            }
            if (path == "/api/export")
            {
                HandleExport(QGet(q, "fmt", "md"), QGet(q, "fav", "") == "1", resp);
                return;
            }
            SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } });
        }

        private void HandleExport(string fmt, bool favOnly, HttpListenerResponse resp)
        {
            if (fmt == "txt")
            {
                string name;
                byte[] body = Transfer.ExportTxt(_app.Store, favOnly, out name);
                SendBytes(resp, 200, body, "text/plain; charset=utf-8", "no-store", "attachment; filename*=UTF-8''" + Uri.EscapeDataString(name));
                return;
            }
            if (fmt == "xlsx")
            {
                string name;
                string tmp = Transfer.ExportExcel(_app.Store, _app.DataDir, _app.Images, favOnly, out name);
                SendFile(resp, tmp, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name, true);
                return;
            }
            if (fmt == "cards")
            {
                string name;
                string tmp = Transfer.ExportCardsPackage(_app.Store, _app.DataDir, _app.Images, favOnly, out name);
                SendFile(resp, tmp, "application/zip", name, true);
                return;
            }
            var rows = _app.Store.ListPrompts("", "", favOnly, "yes", 100000);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (fmt == "json")
            {
                byte[] body = new UTF8Encoding(false).GetBytes(JsonUtil.Serialize(rows));
                SendBytes(resp, 200, body, "application/json; charset=utf-8", "no-store", "attachment; filename*=UTF-8''" + Uri.EscapeDataString("提示词_" + stamp + ".json"));
                return;
            }
            if (fmt == "csv")
            {
                var sb = new StringBuilder();
                sb.Append("时间,群,发送者,标题,概括,关键词,备注,提示词原文,收藏,出现次数\r\n");
                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    long ts = JsonUtil.GetLong(r, "ts", JsonUtil.GetLong(r, "captured_at", 0));
                    var tags = r["tags"] as List<string>;
                    string[] cols = new string[] {
                        ts > 0 ? JsonUtil.UnixToLocal(ts).ToString("yyyy-MM-dd HH:mm") : "",
                        JsonUtil.GetStr(r, "chat"), JsonUtil.GetStr(r, "sender"), JsonUtil.GetStr(r, "title"),
                        JsonUtil.GetStr(r, "summary"), tags != null ? string.Join("、", tags.ToArray()) : "",
                        JsonUtil.GetStr(r, "note"), JsonUtil.GetStr(r, "text"),
                        JsonUtil.GetInt(r, "fav", 0) != 0 ? "是" : "", JsonUtil.GetInt(r, "dup_count", 1).ToString()
                    };
                    for (int c = 0; c < cols.Length; c++)
                    {
                        if (c > 0) sb.Append(',');
                        sb.Append('"').Append((cols[c] ?? "").Replace("\"", "\"\"")).Append('"');
                    }
                    sb.Append("\r\n");
                }
                byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF };
                byte[] txt = new UTF8Encoding(false).GetBytes(sb.ToString());
                byte[] body = new byte[bom.Length + txt.Length];
                Buffer.BlockCopy(bom, 0, body, 0, 3);
                Buffer.BlockCopy(txt, 0, body, 3, txt.Length);
                SendBytes(resp, 200, body, "text/csv; charset=utf-8", "no-store", "attachment; filename*=UTF-8''" + Uri.EscapeDataString("提示词_" + stamp + ".csv"));
                return;
            }
            var md = new StringBuilder();
            md.AppendFormat("# 群友提示词合集（{0:yyyy-MM-dd HH:mm} 导出，共 {1} 条）\n\n", DateTime.Now, rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                long ts = JsonUtil.GetLong(r, "ts", JsonUtil.GetLong(r, "captured_at", 0));
                string title = JsonUtil.GetStr(r, "title");
                md.AppendFormat("## {0}\n\n", string.IsNullOrEmpty(title) ? "提示词" : title);
                md.AppendFormat("- 群：{0}　｜　发送者：{1}　｜　时间：{2}\n", JsonUtil.GetStr(r, "chat"), JsonUtil.GetStr(r, "sender"), ts > 0 ? JsonUtil.UnixToLocal(ts).ToString("yyyy-MM-dd HH:mm") : "");
                var tags = r["tags"] as List<string>;
                if (tags != null && tags.Count > 0) md.Append("- 关键词：").Append(string.Join("、", tags.ToArray())).Append("\n");
                string sum = JsonUtil.GetStr(r, "summary");
                if (sum.Length > 0) md.Append("- 概括：").Append(sum).Append("\n");
                string note = JsonUtil.GetStr(r, "note");
                if (note.Length > 0) md.Append("- 备注：").Append(note).Append("\n");
                md.Append("\n```text\n").Append(JsonUtil.GetStr(r, "text").Replace("```", "ˋˋˋ")).Append("\n```\n\n");
            }
            SendBytes(resp, 200, new UTF8Encoding(false).GetBytes(md.ToString()), "text/markdown; charset=utf-8", "no-store", "attachment; filename*=UTF-8''" + Uri.EscapeDataString("提示词_" + stamp + ".md"));
        }

        private void HandlePost(string path, Dictionary<string, string> q, HttpListenerRequest req, HttpListenerResponse resp)
        {
            if (path == "/api/inspect")
            {
                long n = req.ContentLength64;
                if (n <= 0 || n > 200L * 1024 * 1024)
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", n > 0 ? "图片太大了（最多 200 MB）" : "这个文件是空的" } });
                    return;
                }
                byte[] raw = ReadRawBody(req, 200L * 1024 * 1024);
                SendJson(resp, 200, _app.Images.InspectReply(raw));
                return;
            }
            if (path == "/api/cards/upload")
            {
                Transfer.CleanupStaleStaging(_app.DataDir);
                string tok = Guid.NewGuid().ToString("N").Substring(0, 24);
                string staged = Path.Combine(Transfer.StagingDir(_app.DataDir), tok + ".pkg");
                try
                {
                    using (var fs = File.Create(staged))
                        req.InputStream.CopyTo(fs, 262144);
                    var summary = Transfer.InspectCardPackage(staged, _app.Store, QGet(q, "name", ""));
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "token", tok }, { "summary", summary } });
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } });
                }
                return;
            }

            var data = ReadJsonBody(req);
            if (path == "/api/cards/import" || path == "/api/import")
            {
                string tok = JsonUtil.GetStr(data, "token").Trim().ToLowerInvariant();
                string mode = JsonUtil.GetStr(data, "mode", "merge").Trim().ToLowerInvariant();
                if (!TOK_RE.IsMatch(tok)) { SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", "导入会话无效，请重新选择或拖入文件" } }); return; }
                string staged = Path.Combine(Transfer.StagingDir(_app.DataDir), tok + ".pkg");
                if (!File.Exists(staged)) { SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", "临时文件已失效，请重新选择或拖入文件" } }); return; }
                try
                {
                    var res = Transfer.ImportCardPackage(staged, _app.Store, _app.DataDir, mode);
                    try { File.Delete(staged); } catch { }
                    SendJson(resp, 200, res);
                }
                catch (Exception ex) { SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }); }
                return;
            }
            if (path == "/api/cards/cancel")
            {
                string tok = JsonUtil.GetStr(data, "token").Trim().ToLowerInvariant();
                if (TOK_RE.IsMatch(tok))
                {
                    string staged = Path.Combine(Transfer.StagingDir(_app.DataDir), tok + ".pkg");
                    try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                }
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/mark") { HandleMark(data, resp); return; }
            if (path == "/api/edit") { data["action"] = "edit"; HandleMark(data, resp); return; }
            if (path == "/api/fav") { data["action"] = JsonUtil.GetBool(data, "fav", true) ? "fav" : "unfav"; HandleMark(data, resp); return; }
            if (path == "/api/delete") { data["action"] = "delete"; HandleMark(data, resp); return; }
            if (path == "/api/settings")
            {
                if (data.ContainsKey("api_extra") && !string.IsNullOrEmpty(JsonUtil.GetStr(data, "api_extra").Trim()))
                {
                    try { AiManager.ParseExtra(data["api_extra"]); }
                    catch (Exception ex)
                    {
                        SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", "额外参数不是合法的 JSON：" + ex.Message } });
                        return;
                    }
                }
                bool prevVision = _app.Settings.GetBool("ai_vision", false);
                string prevNaiMode = _app.Settings.GetStr("nai_mode", "off");
                string prevNaiTok = _app.Settings.GetStr("nai_token", "");
                string prevTakoma = _app.Settings.GetStr("takoma_code", "");
                string prevProv = _app.Settings.GetStr("nai_provider", "nai");

                string err = _app.Settings.ApplyUpdate(data);
                if (!string.IsNullOrEmpty(err))
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", err } });
                    return;
                }
                if (data.ContainsKey("ai_vision") && _app.Settings.GetBool("ai_vision", false) && !prevVision)
                {
                    _app.Settings.Set("ai_vision_since", JsonUtil.UnixNow());
                    _app.Settings.Save();
                }
                if (_app.Settings.GetStr("nai_mode", "off") == "auto" && prevNaiMode != "auto")
                {
                    _app.Settings.Set("nai_auto_since", JsonUtil.UnixNow());
                    _app.Settings.Save();
                }
                if (_app.Settings.GetStr("nai_token", "") != prevNaiTok
                    || _app.Settings.GetStr("takoma_code", "") != prevTakoma
                    || _app.Settings.GetStr("nai_provider", "nai") != prevProv
                    || _app.Settings.GetStr("nai_mode", "off") != prevNaiMode)
                {
                    _app.Nai.ResumeAuto();
                }
                _app.Ai.Refresh();
                if (data.ContainsKey("qq_pic_dir") || data.ContainsKey("link_images")) _app.Linker.Kick();
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "settings", _app.Settings.PublicCopy() } });
                return;
            }
            if (path == "/api/collector/pause")
            {
                bool paused = data.ContainsKey("paused") ? JsonUtil.GetBool(data, "paused", false) : !_app.Settings.GetBool("paused", false);
                _app.Settings.Set("paused", paused);
                _app.Settings.Save();
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "paused", paused } });
                return;
            }
            if (path == "/api/clear-excluded" || path == "/api/clear-no")
            {
                int n = _app.Store.Tombstone(_app.Store.ExcludedIds());
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "deleted", n } });
                return;
            }
            if (path == "/api/purge")
            {
                int days = Math.Max(1, JsonUtil.GetInt(data, "days", 30));
                int n = _app.Store.PurgeChatter(days);
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "deleted", n }, { "db_size", _app.Store.DbSize() } });
                return;
            }
            if (path == "/api/untangle")
            {
                string md5 = JsonUtil.GetStr(data, "md5").ToLowerInvariant();
                bool ok = MD5_RE.IsMatch(md5) && _app.Linker.SetPlain(md5, JsonUtil.GetBool(data, "on", false));
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", ok }, { "message", ok ? "" : "这张图没有还原过" } });
                return;
            }
            if (path == "/api/image-back")
            {
                int n = ImgChecker.PutBack(_app.Store, JsonUtil.GetLong(data, "id", 0), JsonUtil.GetStr(data, "md5").ToLowerInvariant());
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", n > 0 } });
                return;
            }
            if (path == "/api/copy-stripped" || path == "/api/strip-copy")
            {
                string md5 = JsonUtil.GetStr(data, "md5").ToLowerInvariant();
                string fname = JsonUtil.GetStr(data, "file");
                string src = MD5_RE.IsMatch(md5)
                    ? (_app.Linker.ShownPath(md5, JsonUtil.GetBool(data, "plain", false)) ?? _app.Images.ShownPath(md5, JsonUtil.GetBool(data, "plain", false)))
                    : (!string.IsNullOrEmpty(fname) ? _app.Images.PreviewPathOf(fname) : null);
                SendJson(resp, 200, _app.Images.CopyStrippedToClipboard(src));
                return;
            }
            if (path == "/api/preview-delete")
            {
                SendJson(resp, 200, _app.Store.DeletePreview(JsonUtil.GetLong(data, "id", 0), JsonUtil.GetStr(data, "file"), _app.Images));
                return;
            }
            if (path == "/api/reveal-image")
            {
                string md5 = JsonUtil.GetStr(data, "md5").ToLowerInvariant();
                bool wantPlain = _app.Store.GetImgMeta(md5).Mix == 1;
                string fp = MD5_RE.IsMatch(md5) ? (_app.Linker.ShownPath(md5, wantPlain) ?? _app.Images.ShownPath(md5, wantPlain)) : null;
                if (string.IsNullOrEmpty(fp) || !File.Exists(fp)) { SendJson(resp, 404, new Dictionary<string, object> { { "ok", false } }); return; }
                Process.Start("explorer.exe", "/select,\"" + Path.GetFullPath(fp) + "\"");
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/open-folder")
            {
                string sub = JsonUtil.GetStr(data, "sub");
                string target = _app.DataDir;
                if (sub == "手动生成" || sub == "自动生成") target = Path.Combine(AppPaths.PreviewsDir(_app.DataDir), sub);
                else if (sub == "群友原图") target = AppPaths.ImagesDir(_app.DataDir);
                else if (sub == "混淆还原图") target = AppPaths.RestoredDir(_app.DataDir);
                else if (sub == "运行日志") target = AppPaths.LogsDir(_app.DataDir);
                Directory.CreateDirectory(target);
                Process.Start("explorer.exe", "\"" + Path.GetFullPath(target) + "\"");
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/autostart")
            {
                string err;
                bool ok = AutoStart.SetEnabled(JsonUtil.GetBool(data, "enabled", false), out err);
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", ok }, { "enabled", AutoStart.IsEnabled() }, { "message", err } });
                return;
            }
            if (path == "/api/windows/restore")
            {
                long h = JsonUtil.GetLong(data, "hwnd", 0);
                if (h > 0 && _app.Collector.HasWindow(h))
                {
                    _app.Hider.Restore(h);
                    _app.Hider.Rescue(h);
                }
                int n = _app.Collector.OpenWindows(h > 0 ? (long?)h : null);
                if (h > 0 && n > 0) FlashBorder.Flash(h);
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", n > 0 || h == 0 }, { "restored", n } });
                return;
            }
            if (path == "/api/windows/hide")
            {
                long h = JsonUtil.GetLong(data, "hwnd", 0);
                SendJson(resp, 200, _app.HideWindows(JsonUtil.GetBool(data, "on", false), h > 0 ? (long?)h : null));
                return;
            }
            if (path == "/api/qq/open")
            {
                SendJson(resp, 200, _app.Qq.Open(JsonUtil.GetBool(data, "replace", false)));
                return;
            }
            if (path == "/api/chats/rename")
            {
                SendJson(resp, 200, _app.DecideRename(JsonUtil.GetStr(data, "old"), JsonUtil.GetStr(data, "new"), JsonUtil.GetBool(data, "merge", false)));
                return;
            }
            if (path == "/api/update/check")
            {
                _app.Updater.CheckNow();
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "update", _app.Updater.Status() } });
                return;
            }
            if (path == "/api/update/install")
            {
                _app.Updater.CheckNow();
                var res = _app.Updater.InstallNow(Port, false, _app.IsBusy, _app.RequestQuit);
                res["update"] = _app.Updater.Status();
                SendJson(resp, 200, res);
                return;
            }
            if (path == "/api/quit")
            {
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                _app.RequestQuit();
                return;
            }

            // Full AI routes
            if (path == "/api/ai/flush")
            {
                SendJson(resp, 200, _app.Ai.FlushNow());
                return;
            }
            if (path == "/api/ai/test")
            {
                SendJson(resp, 200, _app.Ai.TestSample(data));
                return;
            }
            if (path == "/api/ai/models")
            {
                SendJson(resp, 200, _app.Ai.AgentModels(data));
                return;
            }
            if (path == "/api/ai/agent-status")
            {
                string kind = JsonUtil.GetStr(data, "kind", JsonUtil.GetStr(data, "backend"));
                bool fresh = JsonUtil.GetBool(data, "fresh", false);
                var st = _app.Ai.AgentStatus(kind, fresh);
                if (!st.ContainsKey("ok")) st["ok"] = true;
                SendJson(resp, 200, st);
                return;
            }
            if (path == "/api/ai/agent-open")
            {
                string kind = JsonUtil.GetStr(data, "kind");
                string step = JsonUtil.GetStr(data, "step", JsonUtil.GetStr(data, "action"));
                SendJson(resp, 200, _app.Ai.AgentOpen(kind, step));
                return;
            }
            if (path == "/api/ai/agent-update")
            {
                string kind = JsonUtil.GetStr(data, "kind");
                bool start = JsonUtil.GetBool(data, "start", false);
                SendJson(resp, 200, _app.Ai.AgentUpdate(kind, start));
                return;
            }

            // Full NAI / Takoma routes
            if (path == "/api/nai/check")
            {
                SendJson(resp, 200, _app.Nai.CheckAccount(data));
                return;
            }
            if (path == "/api/nai/preview-prompt")
            {
                SendJson(resp, 200, _app.Nai.PreviewPrompt(data));
                return;
            }
            if (path == "/api/nai/resume")
            {
                _app.Nai.ResumeAuto();
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }
            if (path == "/api/preview")
            {
                SendJson(resp, 200, _app.Nai.QueueManual(data));
                return;
            }
            if (path == "/api/takoma_focus")
            {
                SendJson(resp, 200, TakomaHelper.Focus(_app.Settings));
                return;
            }

            SendJson(resp, 404, new Dictionary<string, object> { { "error", "not found" } });
        }

        private void HandleMark(Dictionary<string, object> data, HttpListenerResponse resp)
        {
            long rid = JsonUtil.GetLong(data, "id", 0);
            string action = JsonUtil.GetStr(data, "action");
            var row = _app.Store.Get(rid);
            if (row == null) { SendJson(resp, 404, new Dictionary<string, object> { { "error", "no such message" } }); return; }

            if (action == "delete")
            {
                if (JsonUtil.GetInt(row, "is_prompt", -1) != 0)
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "message", "只能删除已排除的条目" } });
                    return;
                }
                var ids = _app.Store.SameHashIds(rid);
                var del = new List<long>();
                for (int i = 0; i < ids.Count; i++)
                {
                    var r = _app.Store.Get(ids[i]);
                    if (r != null && JsonUtil.GetInt(r, "is_prompt", -1) == 0) del.Add(ids[i]);
                }
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "deleted", _app.Store.Tombstone(del) } });
                return;
            }

            if (action == "edit")
            {
                var f = new Dictionary<string, object>();
                string[] ks = new string[] { "title", "summary", "note" };
                for (int i = 0; i < ks.Length; i++)
                {
                    if (data.ContainsKey(ks[i]))
                    {
                        string v = JsonUtil.GetStr(data, ks[i]).Trim();
                        if (v.Length > 2000) v = v.Substring(0, 2000);
                        f[ks[i]] = v;
                    }
                }
                if (data.ContainsKey("tags"))
                {
                    var tList = new List<string>();
                    object tg = data["tags"];
                    var al = JsonUtil.AsList(tg);
                    if (al != null)
                    {
                        for (int i = 0; i < al.Count && tList.Count < 12; i++)
                        {
                            string s = al[i] == null ? "" : al[i].ToString().Trim();
                            if (s.Length > 20) s = s.Substring(0, 20);
                            if (s.Length > 0) tList.Add(s);
                        }
                    }
                    else if (tg is string)
                    {
                        foreach (string rawT in Regex.Split((string)tg, @"[,，、;；\s]+"))
                        {
                            string s = rawT.Trim();
                            if (s.Length > 20) s = s.Substring(0, 20);
                            if (s.Length > 0 && tList.Count < 12) tList.Add(s);
                        }
                    }
                    f["tags"] = tList;
                }
                var sameIds = _app.Store.SameHashIds(rid);
                for (int i = 0; i < sameIds.Count; i++) _app.Store.Update(sameIds[i], f);
                SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            var allSame = _app.Store.SameHashIds(rid);
            if (allSame.Count == 0) allSame.Add(rid);
            for (int i = 0; i < allSame.Count; i++)
            {
                long id = allSame[i];
                if (action == "fav" || action == "unfav")
                {
                    _app.Store.Update(id, new Dictionary<string, object> { { "fav", action == "fav" ? 1 : 0 }, { "fav_at", action == "fav" ? (object)JsonUtil.UnixNow() : null } });
                }
                else if (action == "yes")
                {
                    _app.Store.Update(id, new Dictionary<string, object>
                    {
                        { "is_prompt", 1 }, { "judged_by", "user" }, { "category", Detector.CAT },
                        { "ai_state", "none" }, { "ai_tries", 0 }, { "ai_error", "" }
                    });
                }
                else if (action == "no")
                {
                    _app.Store.Update(id, new Dictionary<string, object>
                    {
                        { "is_prompt", 0 }, { "judged_by", "user" }, { "fav", 0 }, { "ai_state", "none" }, { "ai_error", "" }
                    });
                }
                else if (action == "reai")
                {
                    _app.Store.Update(id, new Dictionary<string, object> { { "ai_state", "pending" }, { "ai_tries", 0 }, { "ai_error", "" } });
                }
            }
            if (action == "reai") _app.Ai.NotifyPending();
            SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
        }
    }
}
