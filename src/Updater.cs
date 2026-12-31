using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace KokomiCollector
{
    public sealed class Updater
    {
        private const string DEFAULT_GITHUB = "kokomichanchan/Kokomi-Prompt-Collector";
        private const string DEFAULT_GITEE = "kokomichan/Kokomi-Prompt-Collector";
        private const string EXE_NAME = "扣扣米提示词收集器.exe";
        private const long MAX_PACKAGE_BYTES = 200L * 1024 * 1024;
        private const double SLOW_SPEED_BYTES_PER_SEC = 20.0 * 1024.0;
        private const double SLOW_SWITCH_SEC = 20.0;

        private static readonly Regex ASSET_ZIP_RE = new Regex(
            @"^Kokomi-Prompt-Collector(?:-[A-Za-z0-9]+)?-v\d+(?:\.\d+){1,2}(?:-[A-Za-z0-9]+)?\.zip$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ASSET_EXE_RE = new Regex(
            @"^(?:扣扣米提示词收集器(?:[-_vV0-9.]*)?|Kokomi-Prompt-Collector(?:-[A-Za-z0-9]+)?-v\d+(?:\.\d+){1,2}(?:-[A-Za-z0-9]+)?)\.exe$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex VER_FULL_RE = new Regex(@"^\d+(?:\.\d+){1,2}$", RegexOptions.Compiled);
        private static readonly Regex SHA256_RE = new Regex(@"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])", RegexOptions.Compiled);

        private static readonly HashSet<string> PROTECTED_TOP_DIRS = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "data", ".git", "程序备份", "claude原始备份"
        };

        private readonly AppSettings _settings;
        private readonly string _rootDir;
        private readonly string _dataDir;
        private readonly object _lock = new object();

        private Dictionary<string, object> _info = null;
        private bool _busy = false;
        private string _progress = "";
        private string _lastError = "";
        private Dictionary<string, object> _justUpdated = null;

        public readonly string Current;
        public readonly bool IsDevRepo;
        public volatile bool StopFlag = false;

        static Updater()
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
            }
            catch { }
        }

        public Updater(AppSettings settings)
            : this(settings, AppPaths.AppRoot(), Path.Combine(AppPaths.AppRoot(), "data"))
        {
        }

        public Updater(AppSettings settings, string rootDir, string dataDir)
        {
            _settings = settings;
            _rootDir = string.IsNullOrEmpty(rootDir) ? AppPaths.AppRoot() : Path.GetFullPath(rootDir);
            _dataDir = string.IsNullOrEmpty(dataDir) ? Path.Combine(_rootDir, "data") : Path.GetFullPath(dataDir);
            Current = ReadCurrentVersion(_rootDir);
            IsDevRepo = Directory.Exists(Path.Combine(_rootDir, ".git"));
            _justUpdated = PopUpdatedMarker();
        }

        public bool IsBusy
        {
            get { lock (_lock) { return _busy; } }
        }

        public Dictionary<string, object> JustUpdated
        {
            get
            {
                lock (_lock)
                {
                    return _justUpdated != null ? new Dictionary<string, object>(_justUpdated) : null;
                }
            }
        }

        /// <summary>读取并消费一次 updated.json / 内存中的 just_updated 标记。</summary>
        public Dictionary<string, object> ConsumeJustUpdated()
        {
            lock (_lock)
            {
                if (_justUpdated == null)
                    _justUpdated = PopUpdatedMarker();
                var res = _justUpdated != null ? new Dictionary<string, object>(_justUpdated) : null;
                _justUpdated = null;
                return res;
            }
        }

        private string MarkerPath()
        {
            return Path.Combine(AppPaths.CacheDir(_dataDir), "updated.json");
        }

        private Dictionary<string, object> PopUpdatedMarker()
        {
            string p = MarkerPath();
            if (!File.Exists(p)) return null;
            try
            {
                string raw = File.ReadAllText(p, Encoding.UTF8);
                var data = JsonUtil.ParseDict(raw);
                try { File.Delete(p); }
                catch { }
                return data;
            }
            catch
            {
                return null;
            }
        }

        public static string ReadCurrentVersion(string rootDir)
        {
            string[] cands = new string[]
            {
                Path.Combine(rootDir, "version.txt"),
                Path.Combine(rootDir, "app", "version.txt")
            };
            for (int i = 0; i < cands.Length; i++)
            {
                try
                {
                    if (!File.Exists(cands[i])) continue;
                    string v = File.ReadAllText(cands[i], Encoding.UTF8).Trim().TrimStart('v', 'V');
                    if (VER_FULL_RE.IsMatch(v)) return v;
                }
                catch { }
            }
            return AppSettings.APP_VERSION;
        }

        public static int CompareVersions(string a, string b)
        {
            int[] pa = ParseVer(a), pb = ParseVer(b);
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) return va > vb ? 1 : -1;
            }
            return 0;
        }

        private static int[] ParseVer(string s)
        {
            s = (s ?? "").Trim().TrimStart('v', 'V');
            string[] parts = s.Split('.');
            int[] res = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                Match m = Regex.Match(parts[i], @"(\d+)");
                int v;
                res[i] = (m.Success && int.TryParse(m.Groups[1].Value, out v)) ? v : 0;
            }
            return res;
        }

        public static bool IsAllowedHost(string host)
        {
            string h = (host ?? "").Trim().Trim('.').ToLowerInvariant();
            return h == "github.com"
                || h == "gitee.com"
                || h.EndsWith(".githubusercontent.com", StringComparison.Ordinal)
                || h.EndsWith(".gitee.com", StringComparison.Ordinal);
        }

        public static bool IsGitHubHost(string host)
        {
            string h = (host ?? "").Trim().Trim('.').ToLowerInvariant();
            return h == "github.com"
                || h.EndsWith(".github.com", StringComparison.Ordinal)
                || h.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
        }

        private static bool IsSupportedAssetName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return ASSET_ZIP_RE.IsMatch(name) || ASSET_EXE_RE.IsMatch(name);
        }

        public string Mode()
        {
            string mode = _settings != null ? _settings.GetStr("auto_update_mode", "notify") : "notify";
            if (mode != "silent" && mode != "notify" && mode != "off") mode = "notify";
            return mode;
        }

        public Dictionary<string, object> Status()
        {
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    { "current", Current },
                    { "mode", Mode() },
                    { "skip_version", _settings != null ? _settings.GetStr("skip_update_version", "") : "" },
                    { "is_dev_repo", IsDevRepo },
                    { "busy", _busy },
                    { "progress", _progress },
                    { "last_error", _lastError },
                    { "info", _info != null ? new Dictionary<string, object>(_info) : null },
                    { "just_updated", _justUpdated != null ? new Dictionary<string, object>(_justUpdated) : null }
                };
            }
        }

        private static Dictionary<string, object> HttpGetJson(string url, bool github, out string err, out bool is404)
        {
            err = "";
            is404 = false;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 10000;
                req.ReadWriteTimeout = 10000;
                req.UserAgent = "KokomiPromptCollector-CS-Updater/1.0";
                req.Accept = github ? "application/vnd.github+json" : "application/json";
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string txt = sr.ReadToEnd();
                    if (txt.Length > 2 * 1024 * 1024) txt = txt.Substring(0, 2 * 1024 * 1024);
                    return JsonUtil.ParseDict(txt);
                }
            }
            catch (WebException wex)
            {
                var hr = wex.Response as HttpWebResponse;
                if (hr != null)
                {
                    if ((int)hr.StatusCode == 404) { is404 = true; return null; }
                    err = "HTTP " + (int)hr.StatusCode;
                }
                else
                {
                    err = wex.Message.Length > 120 ? wex.Message.Substring(0, 120) : wex.Message;
                }
                return null;
            }
            catch (Exception ex)
            {
                err = ex.Message.Length > 120 ? ex.Message.Substring(0, 120) : ex.Message;
                return null;
            }
        }

        private static string ExtractSha256FromDigestOrBody(string digestField, string body, string assetName)
        {
            string raw = (digestField ?? "").Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    raw = raw.Substring(7).Trim();
                Match dm = SHA256_RE.Match(raw);
                if (dm.Success && raw.Length == 64)
                    return "sha256:" + dm.Value.ToLowerInvariant();
            }

            if (!string.IsNullOrEmpty(body))
            {
                if (!string.IsNullOrEmpty(assetName))
                {
                    string[] lines = body.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (lines[i].IndexOf(assetName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Match lm = SHA256_RE.Match(lines[i]);
                            if (lm.Success) return "sha256:" + lm.Value.ToLowerInvariant();
                        }
                    }
                }
                Match bm = SHA256_RE.Match(body);
                if (bm.Success) return "sha256:" + bm.Value.ToLowerInvariant();
            }
            return "";
        }

        private Dictionary<string, object> FetchRelease(bool github, string repo, string altRepo, out string err)
        {
            string api = github
                ? ("https://api.github.com/repos/" + repo + "/releases/latest")
                : ("https://gitee.com/api/v5/repos/" + repo + "/releases/latest");
            string page = github
                ? ("https://github.com/" + repo + "/releases")
                : ("https://gitee.com/" + repo + "/releases");
            var res = new Dictionary<string, object>
            {
                { "current", Current },
                { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                { "checked_ts", JsonUtil.UnixNow() },
                { "source", github ? "github" : "gitee" },
                { "page", page }
            };
            bool is404;
            var d = HttpGetJson(api, github, out err, out is404);
            if (is404)
            {
                res["ok"] = true;
                res["newer"] = false;
                res["none"] = true;
                res["msg"] = "仓库尚未发布正式版本";
                err = "";
                return res;
            }
            if (d == null) return null;
            string tag = JsonUtil.GetStr(d, "tag_name").Trim();
            if (string.IsNullOrEmpty(tag)) { err = "返回格式无法识别"; return null; }

            string latest = tag.TrimStart('v', 'V');
            bool newer = !string.IsNullOrEmpty(latest) && CompareVersions(latest, Current) > 0;
            string body = JsonUtil.GetStr(d, "body");
            string notes = body.Length > 3000 ? (body.Substring(0, 3000) + "…") : body;
            res["ok"] = true;
            res["latest"] = latest;
            res["tag"] = tag;
            res["newer"] = newer;
            res["name"] = string.IsNullOrEmpty(JsonUtil.GetStr(d, "name")) ? tag : JsonUtil.GetStr(d, "name");
            res["notes"] = notes;
            string htmlUrl = JsonUtil.GetStr(d, "html_url");
            res["url"] = !string.IsNullOrEmpty(htmlUrl) ? htmlUrl : (github ? page : ("https://gitee.com/" + repo + "/releases/tag/" + tag));
            string pub = JsonUtil.GetStr(d, "published_at");
            res["published"] = !string.IsNullOrEmpty(pub) ? pub : JsonUtil.GetStr(d, "created_at");

            var assets = JsonUtil.AsList(d.ContainsKey("assets") ? d["assets"] : null);
            Dictionary<string, object> chosenZip = null;
            Dictionary<string, object> chosenExe = null;
            if (assets != null)
            {
                for (int i = 0; i < assets.Count; i++)
                {
                    var a = assets[i] as Dictionary<string, object>;
                    if (a == null) continue;
                    string aname = JsonUtil.GetStr(a, "name");
                    if (chosenZip == null && ASSET_ZIP_RE.IsMatch(aname))
                        chosenZip = a;
                    else if (chosenExe == null && ASSET_EXE_RE.IsMatch(aname))
                        chosenExe = a;
                }
            }

            Dictionary<string, object> chosen = chosenZip ?? chosenExe;
            string chosenName = "";
            if (chosen != null)
            {
                chosenName = JsonUtil.GetStr(chosen, "name");
                res["asset_name"] = chosenName;
                res["asset_url"] = JsonUtil.GetStr(chosen, "browser_download_url");
                res["asset_size"] = JsonUtil.GetLong(chosen, "size", 0);
                res["digest"] = JsonUtil.GetStr(chosen, "digest");
                if (!string.IsNullOrEmpty(altRepo))
                {
                    res["alt_url"] = (github ? "https://gitee.com/" : "https://github.com/")
                        + altRepo + "/releases/download/" + tag + "/" + Uri.EscapeDataString(chosenName);
                }
            }

            string normDigest = ExtractSha256FromDigestOrBody(JsonUtil.GetStr(res, "digest"), body, chosenName);
            if (!string.IsNullOrEmpty(normDigest))
                res["digest"] = normDigest;

            err = "";
            return res;
        }

        public Dictionary<string, object> CheckNow()
        {
            string gh = _settings != null ? _settings.GetStr("update_github_repo", DEFAULT_GITHUB).Trim() : DEFAULT_GITHUB;
            if (string.IsNullOrEmpty(gh)) gh = DEFAULT_GITHUB;
            string ge = _settings != null ? _settings.GetStr("update_gitee_repo", DEFAULT_GITEE).Trim() : DEFAULT_GITEE;
            if (string.IsNullOrEmpty(ge)) ge = DEFAULT_GITEE;

            string ghErr;
            var res = FetchRelease(true, gh, ge, out ghErr);
            if (res == null)
            {
                string geErr;
                res = FetchRelease(false, ge, gh, out geErr);
                if (res != null && JsonUtil.GetBool(res, "none", false))
                {
                    res = null;
                    geErr = "Gitee 镜像尚未同步版本";
                }
                if (res != null)
                {
                    res["github_error"] = ghErr;
                    Logger.Info("updater", string.Format("检查更新：GitHub 不可达（{0}），已改用 Gitee", ghErr));
                }
                else
                {
                    string msg = string.Format("连不上 GitHub（{0}），Gitee 也连不上（{1}）", ghErr, geErr);
                    lock (_lock)
                    {
                        if (_info != null && JsonUtil.GetBool(_info, "ok", false))
                        {
                            res = new Dictionary<string, object>(_info);
                            res["check_error"] = msg;
                            res["check_error_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                        }
                        else
                        {
                            res = new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "current", Current },
                                { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                                { "error", msg },
                                { "page", "https://github.com/" + gh + "/releases" }
                            };
                        }
                        _info = res;
                    }
                    Logger.Info("updater", "检查更新失败：" + msg);
                    return res;
                }
            }

            lock (_lock) { _info = res; }
            if (JsonUtil.GetBool(res, "newer", false))
            {
                Logger.Info("updater", string.Format("检查更新：发现新版本 v{0}（当前 v{1}，源：{2}）",
                    JsonUtil.GetStr(res, "latest"), Current, JsonUtil.GetStr(res, "source")));
            }
            return res;
        }

        private static bool LooksLikeHtml(byte[] buf, int count)
        {
            if (buf == null || count <= 0) return false;
            int start = 0;
            // 跳过 UTF-8 BOM 和前导空白
            if (count >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) start = 3;
            while (start < count && (buf[start] == ' ' || buf[start] == '\t' || buf[start] == '\r' || buf[start] == '\n'))
                start++;
            if (start >= count) return false;
            int len = Math.Min(64, count - start);
            string head = Encoding.ASCII.GetString(buf, start, len).ToLowerInvariant();
            return head.StartsWith("<!doctype", StringComparison.Ordinal)
                || head.StartsWith("<html", StringComparison.Ordinal)
                || head.StartsWith("<head", StringComparison.Ordinal)
                || head.StartsWith("<script", StringComparison.Ordinal)
                || head.StartsWith("<?xml", StringComparison.Ordinal);
        }

        private static bool HasValidPackageMagic(byte[] buf, int count, bool isZip)
        {
            if (buf == null || count < 2) return false;
            if (isZip) return buf[0] == 0x50 && buf[1] == 0x4B; // "PK"
            return buf[0] == 0x4D && buf[1] == 0x5A;            // "MZ"
        }

        private long DownloadFile(string url, string dstPart, long expectSize, string label, bool isZip, bool hasNext)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 20000;
            req.AllowAutoRedirect = true;
            req.UserAgent = "KokomiPromptCollector-CS-Updater/1.0";
            req.Accept = "application/octet-stream";

            long got = 0;
            var sw = Stopwatch.StartNew();
            double lastWindowSec = 0.0;
            long lastWindowBytes = 0;
            double slowSinceSec = -1.0;

            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                string ctype = (resp.ContentType ?? "").Trim().ToLowerInvariant();
                if (ctype.StartsWith("text/html", StringComparison.Ordinal))
                    throw new InvalidOperationException("拿到的是网页而不是更新包（可能被代理拦截或需要登录）");

                long total = resp.ContentLength > 0 ? resp.ContentLength : expectSize;
                byte[] buf = new byte[256 * 1024];
                bool checkedHeader = false;

                using (Stream rs = resp.GetResponseStream())
                using (var fs = new FileStream(dstPart, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
                {
                    int n;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (!checkedHeader)
                        {
                            checkedHeader = true;
                            if (LooksLikeHtml(buf, n))
                                throw new InvalidOperationException("拿到的是 HTML 网页而不是更新包（可能被代理劫持或需要登录）");
                            if (!HasValidPackageMagic(buf, n, isZip))
                                throw new InvalidOperationException(isZip ? "下载内容不是有效的 ZIP 压缩包" : "下载内容不是有效的 Windows 可执行文件");
                        }

                        fs.Write(buf, 0, n);
                        got += n;
                        if (got > MAX_PACKAGE_BYTES)
                            throw new InvalidOperationException("更新包体积异常过大，已中止下载");

                        double elapsed = sw.Elapsed.TotalSeconds;
                        if (hasNext)
                        {
                            // 窗口测速（每满 1 秒统计一次瞬时速率）+ 全程均速检查：连续 20 秒低于 20 KB/s 自动切换备用镜像
                            double winDt = elapsed - lastWindowSec;
                            if (winDt >= 1.0)
                            {
                                double winSpeed = (got - lastWindowBytes) / winDt;
                                if (winSpeed < SLOW_SPEED_BYTES_PER_SEC)
                                {
                                    if (slowSinceSec < 0.0) slowSinceSec = lastWindowSec;
                                }
                                else
                                {
                                    slowSinceSec = -1.0;
                                }
                                lastWindowSec = elapsed;
                                lastWindowBytes = got;
                            }

                            if ((slowSinceSec >= 0.0 && (elapsed - slowSinceSec) >= SLOW_SWITCH_SEC)
                                || (elapsed >= SLOW_SWITCH_SEC && (got / elapsed) < SLOW_SPEED_BYTES_PER_SEC))
                            {
                                throw new InvalidOperationException("下载速度连续过慢，自动切换备用镜像");
                            }
                        }

                        if (total > 0)
                        {
                            int pct = (int)Math.Min(100, Math.Round(got * 100.0 / total));
                            lock (_lock)
                            {
                                _progress = string.Format("正在从 {0} 下载更新包 {1}%…", label, pct);
                            }
                        }
                    }
                }
            }

            if (got <= 0)
                throw new InvalidOperationException("下载得到空文件");
            return got;
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static void VerifySizeAndSha256(string filePath, string expectSha256, long expectSize)
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length <= 0)
                throw new InvalidOperationException("下载文件不存在或为空");
            if (expectSize > 0 && fi.Length != expectSize)
                throw new InvalidOperationException(string.Format("下载不完整（{0} / {1} 字节）", fi.Length, expectSize));
            if (string.IsNullOrEmpty(expectSha256) || expectSha256.Length != 64)
                throw new InvalidOperationException("缺少有效 SHA-256 校验码，拒绝安装");
            string got = ComputeSha256Hex(filePath);
            if (!string.Equals(got, expectSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SHA-256 校验码不匹配，已丢弃该文件");
        }

        private static bool IsValidPeExe(string exePath)
        {
            try
            {
                var fi = new FileInfo(exePath);
                if (!fi.Exists || fi.Length < 4096) return false;
                byte[] hdr = new byte[2];
                using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Read(hdr, 0, 2) != 2) return false;
                }
                return hdr[0] == 0x4D && hdr[1] == 0x5A; // "MZ"
            }
            catch
            {
                return false;
            }
        }

        /// <summary>校验并解压 ZIP 更新包，绝不触碰 data/ 和 .git/，返回解压后的主 .exe 路径。</summary>
        public static string VerifyAndExtractZip(string zipPath, string expectSha256, long expectSize, string outDir)
        {
            VerifySizeAndSha256(zipPath, expectSha256, expectSize);

            if (Directory.Exists(outDir))
            {
                try { Directory.Delete(outDir, true); }
                catch { }
            }
            Directory.CreateDirectory(outDir);

            string rootFull = Path.GetFullPath(outDir);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                rootFull += Path.DirectorySeparatorChar;

            string foundExe = null;
            string fallbackExe = null;

            using (ZipArchive zf = ZipFile.OpenRead(zipPath))
            {
                var parsed = new List<Tuple<ZipArchiveEntry, List<string>>>();
                for (int i = 0; i < zf.Entries.Count; i++)
                {
                    ZipArchiveEntry entry = zf.Entries[i];
                    if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")))
                        continue;
                    string raw = entry.FullName.Replace('\\', '/').TrimStart('/');
                    string[] segs = raw.Split('/');
                    var parts = new List<string>();
                    for (int s = 0; s < segs.Length; s++)
                    {
                        string seg = segs[s];
                        if (string.IsNullOrEmpty(seg) || seg == ".") continue;
                        if (seg == ".." || seg.IndexOf(':') >= 0)
                            throw new InvalidOperationException("更新包包含非法路径：" + entry.FullName);
                        parts.Add(seg);
                    }
                    if (parts.Count == 0) continue;
                    parsed.Add(Tuple.Create(entry, parts));
                }

                // 若压缩包整体套在单一顶层目录下（且非 app/data/_internal），自动剥离这一层
                var topDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool allNested = parsed.Count > 0;
                for (int i = 0; i < parsed.Count; i++)
                {
                    var parts = parsed[i].Item2;
                    if (parts.Count < 2) { allNested = false; break; }
                    topDirs.Add(parts[0]);
                }
                bool stripTop = false;
                if (allNested && topDirs.Count == 1)
                {
                    string single = "";
                    foreach (string td in topDirs) single = td;
                    if (!string.Equals(single, "app", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(single, "data", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(single, "_internal", StringComparison.OrdinalIgnoreCase))
                    {
                        stripTop = true;
                    }
                }

                for (int i = 0; i < parsed.Count; i++)
                {
                    ZipArchiveEntry entry = parsed[i].Item1;
                    var parts = parsed[i].Item2;
                    int startIdx = stripTop ? 1 : 0;
                    if (startIdx >= parts.Count) continue;

                    string top = parts[startIdx];
                    if (PROTECTED_TOP_DIRS.Contains(top)) continue; // 绝不覆盖 data/ 和 .git/

                    string rel = parts[startIdx];
                    for (int k = startIdx + 1; k < parts.Count; k++)
                        rel = Path.Combine(rel, parts[k]);

                    string dst = Path.GetFullPath(Path.Combine(outDir, rel));
                    if (!dst.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("更新包路径越界：" + entry.FullName);

                    string parent = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                    using (Stream src = entry.Open())
                    using (var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
                    {
                        src.CopyTo(outFs, 256 * 1024);
                    }

                    if (parts.Count - startIdx == 1)
                    {
                        if (string.Equals(top, EXE_NAME, StringComparison.OrdinalIgnoreCase))
                            foundExe = dst;
                        else if (fallbackExe == null && top.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            fallbackExe = dst;
                    }
                }
            }

            string targetExe = foundExe ?? fallbackExe;
            if (string.IsNullOrEmpty(targetExe) || !IsValidPeExe(targetExe))
                throw new InvalidOperationException("更新包缺少有效的 Windows 单文件 .exe 程序，拒绝安装");
            return targetExe;
        }

        /// <summary>校验单文件 .exe 发行包并暂存到 outDir。</summary>
        public static string VerifyAndStageExe(string exePartPath, string expectSha256, long expectSize, string outDir)
        {
            VerifySizeAndSha256(exePartPath, expectSha256, expectSize);
            if (!IsValidPeExe(exePartPath))
                throw new InvalidOperationException("下载的文件不是有效的 Windows .exe 程序，拒绝安装");

            if (Directory.Exists(outDir))
            {
                try { Directory.Delete(outDir, true); }
                catch { }
            }
            Directory.CreateDirectory(outDir);

            string dst = Path.Combine(outDir, EXE_NAME);
            File.Copy(exePartPath, dst, true);
            return dst;
        }

        private static string PsQuote(string s)
        {
            return "'" + (s ?? "").Replace("'", "''") + "'";
        }

        /// <summary>
        /// 生成 UTF-8 带 BOM 的 PowerShell 替换与 25 秒探活回滚脚本：
        /// 等旧 PID 退出(最多 20 秒) -> 备份当前 .exe -> 覆盖新 .exe -> 后台拉起 -> 25 秒轮询 /api/status 探活 ->
        /// 成功写入 updated.json，失败结束异常新进程并还原旧 .exe 拉起回滚。
        /// </summary>
        private static string WriteApplyScript(
            string ps1Path,
            string rootDir,
            string dataDir,
            string stageDir,
            string stageExePath,
            string currentExePath,
            int oldPid,
            int port,
            string fromVer,
            string toVer)
        {
            string exeName = Path.GetFileName(currentExePath);
            if (string.IsNullOrEmpty(exeName)) exeName = EXE_NAME;

            string defaultDataDir = Path.GetFullPath(Path.Combine(rootDir, "data"));
            bool customData = !string.Equals(Path.GetFullPath(dataDir), defaultDataDir, StringComparison.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("$root = " + PsQuote(rootDir));
            sb.AppendLine("$dataDir = " + PsQuote(dataDir));
            sb.AppendLine("$stage = " + PsQuote(stageDir));
            sb.AppendLine("$stageRoot = Split-Path -Parent $stage");
            sb.AppendLine("$stageExe = " + PsQuote(stageExePath));
            sb.AppendLine("$exeDst = " + PsQuote(currentExePath));
            sb.AppendLine("$exeName = " + PsQuote(exeName));
            sb.AppendLine("$oldPid = " + oldPid);
            sb.AppendLine("$port = " + port);
            sb.AppendLine("$fromVer = " + PsQuote(fromVer));
            sb.AppendLine("$toVer = " + PsQuote(toVer));
            sb.AppendLine("$bakDir = Join-Path $dataDir '内部缓存\\update_backup\\prev'");
            sb.AppendLine("$bakExe = Join-Path $bakDir $exeName");
            sb.AppendLine("$verDst = Join-Path $root 'version.txt'");
            sb.AppendLine("$bakVer = Join-Path $bakDir 'version.txt'");
            if (customData)
                sb.AppendLine("$launchArgs = @('--no-browser', '--data', $dataDir, '--port', \"$port\")");
            else
                sb.AppendLine("$launchArgs = @('--no-browser')");
            sb.AppendLine();
            sb.AppendLine("# 1. 等待旧进程退出释放文件锁（最多 20 秒）");
            sb.AppendLine("for ($i = 0; $i -lt 40; $i++) {");
            sb.AppendLine("    if (-not (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) { break }");
            sb.AppendLine("    Start-Sleep -Milliseconds 500");
            sb.AppendLine("}");
            sb.AppendLine("Start-Sleep -Milliseconds 400");
            sb.AppendLine();
            sb.AppendLine("function Copy-WithRetry([string]$src, [string]$dst) {");
            sb.AppendLine("    for ($r = 0; $r -lt 10; $r++) {");
            sb.AppendLine("        try {");
            sb.AppendLine("            Copy-Item -LiteralPath $src -Destination $dst -Force");
            sb.AppendLine("            return");
            sb.AppendLine("        } catch {");
            sb.AppendLine("            if ($r -eq 9) { throw }");
            sb.AppendLine("            Start-Sleep -Milliseconds 300");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("function Restore-Prev {");
            sb.AppendLine("    try {");
            sb.AppendLine("        if (Test-Path -LiteralPath $bakExe) { Copy-WithRetry $bakExe $exeDst }");
            sb.AppendLine("        if (Test-Path -LiteralPath $bakVer) { Copy-WithRetry $bakVer $verDst }");
            sb.AppendLine("    } catch {}");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("# 2. 备份当前 .exe 与 version.txt，再覆盖新版（绝不触碰 data/ 和 .git/）");
            sb.AppendLine("try {");
            sb.AppendLine("    if (Test-Path -LiteralPath $bakDir) { Remove-Item -LiteralPath $bakDir -Recurse -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("    New-Item -ItemType Directory -Force -Path $bakDir | Out-Null");
            sb.AppendLine("    if (Test-Path -LiteralPath $exeDst) { Copy-Item -LiteralPath $exeDst -Destination $bakExe -Force }");
            sb.AppendLine("    if (Test-Path -LiteralPath $verDst) { Copy-Item -LiteralPath $verDst -Destination $bakVer -Force }");
            sb.AppendLine();
            sb.AppendLine("    Copy-WithRetry $stageExe $exeDst");
            sb.AppendLine("    $stageVer = Join-Path $stage 'version.txt'");
            sb.AppendLine("    if (Test-Path -LiteralPath $stageVer) { Copy-WithRetry $stageVer $verDst }");
            sb.AppendLine("} catch {");
            sb.AppendLine("    Restore-Prev");
            sb.AppendLine("    if (Test-Path -LiteralPath $exeDst) {");
            sb.AppendLine("        Start-Process -FilePath $exeDst -ArgumentList $launchArgs -WorkingDirectory $root -WindowStyle Hidden");
            sb.AppendLine("    }");
            sb.AppendLine("    exit 2");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("# 3. 后台拉起新版并在 25 秒内轮询 /api/status 探活");
            sb.AppendLine("$newProc = $null");
            sb.AppendLine("try {");
            sb.AppendLine("    $newProc = Start-Process -FilePath $exeDst -ArgumentList $launchArgs -WorkingDirectory $root -WindowStyle Hidden -PassThru");
            sb.AppendLine("} catch {}");
            sb.AppendLine();
            sb.AppendLine("$alive = $false");
            sb.AppendLine("$deadline = (Get-Date).AddSeconds(25)");
            sb.AppendLine("$client = New-Object System.Net.WebClient");
            sb.AppendLine("$client.Proxy = $null");
            sb.AppendLine("$client.Encoding = [System.Text.Encoding]::UTF8");
            sb.AppendLine("while ((Get-Date) -lt $deadline) {");
            sb.AppendLine("    Start-Sleep -Milliseconds 600");
            sb.AppendLine("    try {");
            sb.AppendLine("        $resp = $client.DownloadString(\"http://127.0.0.1:$port/api/status\")");
            sb.AppendLine("        if ($resp -and $resp.Contains('\"counts\"')) { $alive = $true; break }");
            sb.AppendLine("    } catch {}");
            sb.AppendLine("}");
            sb.AppendLine("$client.Dispose()");
            sb.AppendLine();
            sb.AppendLine("if ($alive) {");
            sb.AppendLine("    $marker = Join-Path $dataDir '内部缓存\\updated.json'");
            sb.AppendLine("    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $marker) | Out-Null");
            sb.AppendLine("    $epoch = New-Object DateTime(1970, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)");
            sb.AppendLine("    $ts = [int64][Math]::Floor(((Get-Date).ToUniversalTime() - $epoch).TotalSeconds)");
            sb.AppendLine("    $json = ConvertTo-Json @{ from = $fromVer; to = $toVer; at = $ts } -Compress");
            sb.AppendLine("    [System.IO.File]::WriteAllText($marker, $json, (New-Object System.Text.UTF8Encoding($false)))");
            sb.AppendLine("    Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("    exit 0");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("# 4. 探活失败：停止异常新进程，自动还原旧 .exe 并拉起回滚");
            sb.AppendLine("if ($newProc -and -not $newProc.HasExited) {");
            sb.AppendLine("    try { Stop-Process -Id $newProc.Id -Force -ErrorAction SilentlyContinue } catch {}");
            sb.AppendLine("    Start-Sleep -Milliseconds 600");
            sb.AppendLine("}");
            sb.AppendLine("Restore-Prev");
            sb.AppendLine("if (Test-Path -LiteralPath $exeDst) {");
            sb.AppendLine("    Start-Process -FilePath $exeDst -ArgumentList $launchArgs -WorkingDirectory $root -WindowStyle Hidden");
            sb.AppendLine("}");
            sb.AppendLine("exit 3");

            // 必须使用 UTF-8 带 BOM，确保 Windows PowerShell 5.1 正确解析中文路径
            File.WriteAllText(ps1Path, sb.ToString(), new UTF8Encoding(true));
            return ps1Path;
        }

        /// <summary>
        /// 下载、强制校验 SHA-256、解压暂存并启动静默替换与探活回滚（对应 POST /api/update/install）。
        /// </summary>
        public Dictionary<string, object> InstallNow(int port, bool silent, Func<bool> isBusy, Action requestQuit)
        {
            if (!silent)
            {
                Dictionary<string, object> curInfo;
                bool busyNow;
                lock (_lock)
                {
                    curInfo = _info != null ? new Dictionary<string, object>(_info) : null;
                    busyNow = _busy;
                }
                if (!busyNow && (curInfo == null || JsonUtil.UnixNow() - JsonUtil.GetLong(curInfo, "checked_ts", 0) > 600))
                {
                    CheckNow();
                }
            }

            Dictionary<string, object> info;
            string assetName;
            List<string> urls;
            string sha;
            long expectSize;
            string latest;
            string initialProgress;

            lock (_lock)
            {
                info = _info != null ? new Dictionary<string, object>(_info) : null;
                if (info == null || !JsonUtil.GetBool(info, "newer", false))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "当前已是最新版本，请先检查更新" }
                    };
                }
                if (_busy)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "正在更新中，请稍候" }
                    };
                }
                if (silent && IsDevRepo)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "当前为开发仓库，已跳过自动静默覆盖" }
                    };
                }

                assetName = JsonUtil.GetStr(info, "asset_name");
                urls = new List<string>();
                string[] urlKeys = new string[] { "asset_url", "alt_url" };
                for (int i = 0; i < urlKeys.Length; i++)
                {
                    string u = JsonUtil.GetStr(info, urlKeys[i]);
                    Uri uri;
                    if (!string.IsNullOrEmpty(u)
                        && Uri.TryCreate(u, UriKind.Absolute, out uri)
                        && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                        && IsAllowedHost(uri.Host))
                    {
                        urls.Add(u);
                    }
                }

                string digest = JsonUtil.GetStr(info, "digest").Trim();
                sha = (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 71)
                    ? digest.Substring(7).Trim().ToLowerInvariant()
                    : "";
                if (!string.IsNullOrEmpty(sha) && !SHA256_RE.IsMatch(sha))
                    sha = "";
                expectSize = JsonUtil.GetLong(info, "asset_size", 0);
                latest = JsonUtil.GetStr(info, "latest");

                if (urls.Count == 0 || !IsSupportedAssetName(assetName))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "该版本未附带标准压缩包或单文件程序，请到发布页手动下载" }
                    };
                }
                // 强制校验 SHA-256：无摘要一律拒绝自动安装
                if (string.IsNullOrEmpty(sha))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "该版本缺少 SHA-256 校验码，为安全起见拒绝自动安装，请到发布页手动下载" }
                    };
                }

                _busy = true;
                _lastError = "";
                initialProgress = string.Format("准备下载 v{0}…", latest);
                _progress = initialProgress;
            }

            var worker = new Thread(delegate()
            {
                string stageRoot = Path.Combine(AppPaths.CacheDir(_dataDir), "update_staging");
                string part = Path.Combine(stageRoot, assetName + ".part");
                string finalPkg = Path.Combine(stageRoot, assetName);
                string unpacked = Path.Combine(stageRoot, "unpacked");
                bool isZip = assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

                try
                {
                    Directory.CreateDirectory(stageRoot);
                    var errs = new List<string>();
                    string stagedExe = null;

                    for (int idx = 0; idx < urls.Count; idx++)
                    {
                        string u = urls[idx];
                        Uri parsed = new Uri(u);
                        string label = IsGitHubHost(parsed.Host) ? "GitHub" : "Gitee";
                        try
                        {
                            DownloadFile(u, part, expectSize, label, isZip, idx + 1 < urls.Count);
                            lock (_lock) { _progress = "正在校验 SHA-256 与解压更新包…"; }
                            stagedExe = isZip
                                ? VerifyAndExtractZip(part, sha, expectSize, unpacked)
                                : VerifyAndStageExe(part, sha, expectSize, unpacked);
                            if (File.Exists(finalPkg))
                            {
                                try { File.Delete(finalPkg); }
                                catch { }
                            }
                            try { File.Move(part, finalPkg); }
                            catch { }
                            errs.Clear();
                            break;
                        }
                        catch (Exception ex)
                        {
                            errs.Add(label + "：" + ex.Message);
                            try { if (File.Exists(part)) File.Delete(part); }
                            catch { }
                        }
                    }

                    if (errs.Count > 0 || string.IsNullOrEmpty(stagedExe))
                        throw new InvalidOperationException(string.Join("；", errs.ToArray()));

                    if (silent && isBusy != null)
                    {
                        lock (_lock) { _progress = string.Format("v{0} 已就绪，等待当前任务空闲后静默重启…", latest); }
                        var waitSw = Stopwatch.StartNew();
                        while (isBusy() && waitSw.Elapsed.TotalSeconds < 1800.0 && !StopFlag)
                        {
                            Thread.Sleep(5000);
                        }
                        if (StopFlag)
                        {
                            lock (_lock) { _progress = ""; _busy = false; }
                            return;
                        }
                        if (isBusy())
                            throw new InvalidOperationException("长时间处于忙碌状态，本次延后更新");
                    }

                    lock (_lock) { _progress = string.Format("正在静默应用 v{0} 并重启后台…", latest); }

                    string currentExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
                    string ps1Path = Path.Combine(stageRoot, "apply_update.ps1");
                    WriteApplyScript(
                        ps1Path,
                        _rootDir,
                        _dataDir,
                        unpacked,
                        stagedExe,
                        currentExe,
                        Process.GetCurrentProcess().Id,
                        port > 0 ? port : AppSettings.DEFAULT_PORT,
                        Current,
                        latest);

                    var psi = new ProcessStartInfo();
                    psi.FileName = "powershell.exe";
                    psi.Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + ps1Path + "\"";
                    psi.WorkingDirectory = stageRoot;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    Process.Start(psi);

                    Logger.Info("updater", string.Format("已启动静默更新守护进程（v{0} -> v{1}），主程序即将平滑退出", Current, latest));
                    if (requestQuit != null) requestQuit();
                }
                catch (Exception ex)
                {
                    Logger.Warn("updater", "静默更新未完成：" + ex.Message);
                    lock (_lock)
                    {
                        string msg = ex.Message ?? "未知错误";
                        _lastError = msg.Length > 240 ? msg.Substring(0, 240) : msg;
                        _progress = "";
                        _busy = false;
                    }
                }
            });
            worker.Name = "update-install";
            worker.IsBackground = true;
            worker.Start();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "message", initialProgress }
            };
        }

        /// <summary>后台定期检查更新；在 silent 模式下等 AI/生图全空闲后自动静默升级。</summary>
        public void RunAutoUpdateLoop(int port, Func<bool> isBusy, Action requestQuit)
        {
            for (int i = 0; i < 30 && !StopFlag; i++) Thread.Sleep(1000);
            double nextCheck = 0.0;

            while (!StopFlag)
            {
                double now = JsonUtil.UnixNowDouble();
                try
                {
                    string mode = Mode();
                    if (mode != "off" && now >= nextCheck && !IsBusy)
                    {
                        var info = CheckNow();
                        bool ok = info != null
                            && JsonUtil.GetBool(info, "ok", false)
                            && string.IsNullOrEmpty(JsonUtil.GetStr(info, "check_error"));
                        nextCheck = now + (ok ? 12 * 3600.0 : 1800.0);

                        string skipVer = _settings != null ? _settings.GetStr("skip_update_version", "").Trim() : "";
                        string latest = JsonUtil.GetStr(info, "latest");
                        if (ok
                            && JsonUtil.GetBool(info, "newer", false)
                            && !string.Equals(latest, skipVer, StringComparison.OrdinalIgnoreCase)
                            && mode == "silent"
                            && !IsDevRepo)
                        {
                            InstallNow(port, true, isBusy, requestQuit);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("updater", "自动检查更新线程出错：" + ex.Message);
                    nextCheck = now + 1800.0;
                }

                for (int i = 0; i < 30 && !StopFlag; i++) Thread.Sleep(1000);
            }
        }
    }
}
