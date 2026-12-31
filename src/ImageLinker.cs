using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media.Imaging;

namespace KokomiCollector
{
    public sealed class ImageLinker
    {
        private const double AR_TOL = 0.025;          // display ratio vs cache file ratio tolerance (2.5%)
        private const double WINDOW_BEFORE = -5.0;    // cache file may appear up to 5s before message ts
        private const double WINDOW_AFTER = 180.0;    // cache file may appear up to 3m after message ts
        private const double SOURCE_WITHIN = 3 * 3600;
        private const double CHAIN_WITHIN = 24 * 3600;
        private const long MIN_UNTANGLE_PIXELS = 200000L;
        private const long MIN_UNTANGLE_BYTES = 30L * 1024;

        private static readonly DateTime EPOCH_UTC = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly Regex MD5_RE = new Regex(@"^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AT_NAME_RE = new Regex(@"@([^\s@]+)", RegexOptions.Compiled);
        private static readonly Regex AT_STRIP_RE = new Regex(@"@\S+", RegexOptions.Compiled);
        private static readonly Regex WS_RE = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly string[] IMG_EXTS = new string[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };

        private sealed class MatchPair : IComparable<MatchPair>
        {
            public double Cost;
            public long RowId;
            public int Index;
            public string Md5;
            public string Acct;

            public int CompareTo(MatchPair other)
            {
                int c = Cost.CompareTo(other.Cost);
                if (c != 0) return c;
                c = RowId.CompareTo(other.RowId);
                if (c != 0) return c;
                c = Index.CompareTo(other.Index);
                if (c != 0) return c;
                c = string.CompareOrdinal(Md5, other.Md5);
                if (c != 0) return c;
                return string.CompareOrdinal(Acct, other.Acct);
            }
        }

        private sealed class SourceMatch
        {
            public Dictionary<string, object> Row;
            public string Via;
            public string Poster;
            public string Asker;
            public string Ask;
            public int? QuotedIndex;
        }

        private readonly Store _store;
        private readonly QqCache _cache;
        private readonly AppSettings _settings;
        private readonly string _imgDir;
        private readonly string _plainDir;
        private readonly object _statusLock = new object();
        private readonly AutoResetEvent _kickEvent = new AutoResetEvent(false);

        // Bounded LRU cache for animated file detection: key = "path|size|mtimeTicks"
        private readonly object _animLock = new object();
        private readonly Dictionary<string, bool> _animCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _animOrder = new LinkedList<string>();

        private int _matched = 0;
        private int _linked = 0;
        private double _last = 0.0;
        private double _upgradedAt = 0.0;

        public volatile bool StopFlag = false;

        public ImageLinker(Store store, QqCache cache, string dataDir)
            : this(store, cache, dataDir, null)
        {
        }

        public ImageLinker(Store store, QqCache cache, string dataDir, AppSettings settings)
        {
            _store = store;
            _cache = cache;
            _settings = settings;
            _imgDir = AppPaths.ImagesDir(dataDir);
            _plainDir = AppPaths.RestoredDir(dataDir);
            Directory.CreateDirectory(_imgDir);
        }

        public void Kick()
        {
            try { _kickEvent.Set(); } catch { }
        }

        public Dictionary<string, object> GetStatus()
        {
            var st = _cache != null ? _cache.GetStatus() : new Dictionary<string, object>
            {
                { "pic_dir", "" }, { "how", "" }, { "files", 0 }, { "last_scan", 0.0 }, { "error", "" }
            };
            lock (_statusLock)
            {
                st["matched"] = _matched;
                st["linked"] = _linked;
                st["last"] = _last;
            }
            return st;
        }

        // ================================================================ Ask / mention / reply helpers
        public static bool IsAsk(string text)
        {
            return Detector.IsAsk(text);
        }

        private static List<string> ExtractAtNames(string text)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(text)) return res;
            foreach (Match m in AT_NAME_RE.Matches(text))
            {
                string g = m.Groups[1].Value;
                if (!string.IsNullOrEmpty(g)) res.Add(g);
            }
            return res;
        }

        private static List<string> AskTargets(Dictionary<string, object> row)
        {
            var outList = new List<string>();
            if (row == null) return outList;
            string rs = JsonUtil.GetStr(row, "reply_sender", "").Trim();
            if (rs.Length > 0) outList.Add(rs);

            object rawM;
            if (row.TryGetValue("mentions", out rawM) && rawM != null)
            {
                List<string> ms = rawM is string ? JsonUtil.ParseStringList((string)rawM) : ToStringList(JsonUtil.AsList(rawM));
                for (int i = 0; i < ms.Count; i++)
                {
                    string s = (ms[i] ?? "").Trim();
                    if (s.Length > 0 && !outList.Contains(s)) outList.Add(s);
                }
            }
            var ats = ExtractAtNames(JsonUtil.GetStr(row, "text", ""));
            for (int i = 0; i < ats.Count; i++)
                if (!outList.Contains(ats[i])) outList.Add(ats[i]);
            return outList;
        }

        private static List<string> ToStringList(List<object> list)
        {
            var res = new List<string>();
            if (list == null) return res;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    string s = list[i].ToString();
                    if (s.Length > 0) res.Add(s);
                }
            }
            return res;
        }

        private static bool TargetMatches(string name, List<string> targets)
        {
            string nl = (name ?? "").Trim().ToLowerInvariant();
            if (nl.Length == 0 || targets == null || targets.Count == 0) return false;
            for (int i = 0; i < targets.Count; i++)
            {
                string tl = (targets[i] ?? "").Trim().ToLowerInvariant();
                if (tl.Length == 0) continue;
                if (nl == tl || (Math.Min(nl.Length, tl.Length) >= 2 && (tl.StartsWith(nl, StringComparison.Ordinal) || nl.StartsWith(tl, StringComparison.Ordinal))))
                    return true;
            }
            return false;
        }

        private static string NormText(string t)
        {
            t = AT_STRIP_RE.Replace(t ?? "", "");
            t = t.Replace("[图片]", "").Replace("[表情]", "").Replace("[动画表情]", "").Replace("[视频]", "");
            return WS_RE.Replace(t, "").ToLowerInvariant();
        }

        private static double RowTs(Dictionary<string, object> m)
        {
            double ts = JsonUtil.GetDouble(m, "ts", 0.0);
            if (ts > 0.0) return ts;
            return JsonUtil.GetDouble(m, "captured_at", 0.0);
        }

        private static List<int[]> ParseDimsList(object raw)
        {
            var res = new List<int[]>();
            if (raw == null) return res;
            List<object> list = raw is string ? JsonUtil.ParseList((string)raw) : JsonUtil.AsList(raw);
            if (list == null) return res;
            for (int i = 0; i < list.Count; i++)
            {
                var item = JsonUtil.AsList(list[i]);
                if (item != null && item.Count >= 2 && item[0] != null && item[1] != null)
                {
                    try
                    {
                        int w = Convert.ToInt32(item[0]);
                        int h = Convert.ToInt32(item[1]);
                        res.Add(new int[] { w, h });
                        continue;
                    }
                    catch { }
                }
                res.Add(null);
            }
            return res;
        }

        private static double? AspectRatio(int[] d)
        {
            if (d != null && d.Length >= 2 && d[0] > 0 && d[1] > 0)
                return (double)d[0] / (double)d[1];
            return null;
        }

        private static void ReplyParts(Dictionary<string, object> m, out string rs, out string rt, out List<int[]> rimgs)
        {
            rs = JsonUtil.GetStr(m, "reply_sender", null);
            rt = JsonUtil.GetStr(m, "reply_text", null);
            if (string.IsNullOrEmpty(rs))
            {
                string reply = JsonUtil.GetStr(m, "reply", "");
                if (reply.Length > 0)
                {
                    int idx = reply.IndexOf('@');
                    if (idx > 0)
                    {
                        rs = reply.Substring(0, idx);
                        rt = reply.Substring(idx);
                    }
                }
            }
            object rawImgs;
            rimgs = (m != null && m.TryGetValue("reply_imgs", out rawImgs) && rawImgs != null)
                ? ParseDimsList(rawImgs)
                : new List<int[]>();
        }

        private static string Trunc30(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length > 30 ? s.Substring(0, 30) : s;
        }

        public static Dictionary<string, object> RecentAskBy(
            Store store, string chat, List<string> senders, double beforeTs, double within, long? beforeId, string preferTarget)
        {
            if (store == null || string.IsNullOrEmpty(chat) || senders == null || senders.Count == 0)
                return null;
            var names = new List<string>();
            for (int i = 0; i < senders.Count; i++)
                if (!string.IsNullOrEmpty(senders[i])) names.Add(senders[i]);
            if (names.Count == 0) return null;

            double cutoff = (beforeTs > 0 ? beforeTs : JsonUtil.UnixNowDouble()) - within;
            string[] marks = new string[names.Count];
            var args = new List<object>();
            args.Add(chat);
            for (int i = 0; i < names.Count; i++)
            {
                marks[i] = "?";
                args.Add(names[i]);
            }
            args.Add(cutoff);

            string sql = "SELECT id, sender, ts, captured_at, text, reply, reply_sender, reply_text, reply_imgs, mentions " +
                         "FROM messages WHERE chat=? AND sender IN (" + string.Join(",", marks) + ") AND kind<>'deleted' " +
                         "AND COALESCE(ts, captured_at)>=?";
            if (beforeId.HasValue)
            {
                sql += " AND id<?";
                args.Add(beforeId.Value);
            }
            sql += " ORDER BY id DESC LIMIT 30";

            List<Dictionary<string, object>> rows;
            lock (store.SyncRoot)
            {
                rows = store.Db.QueryRows(sql, args.ToArray());
            }

            var asks = new List<Dictionary<string, object>>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (IsAsk(JsonUtil.GetStr(rows[i], "text", "")))
                    asks.Add(rows[i]);
            }
            if (asks.Count == 0) return null;

            if (!string.IsNullOrEmpty(preferTarget))
            {
                for (int i = 0; i < asks.Count; i++)
                    if (TargetMatches(preferTarget, AskTargets(asks[i]))) return asks[i];
                for (int i = 0; i < asks.Count; i++)
                    if (AskTargets(asks[i]).Count == 0) return asks[i];
            }
            return asks[0];
        }

        // ================================================================ Step 1: Image message <-> QQ cache
        private static bool TakenBy(Dictionary<string, HashSet<string>> book, string md5, string acct)
        {
            HashSet<string> accts;
            if (!book.TryGetValue(md5, out accts)) return false;
            return string.IsNullOrEmpty(acct) || accts.Contains("") || accts.Contains(acct);
        }

        private static void MarkTaken(Dictionary<string, HashSet<string>> book, string md5, string acct)
        {
            HashSet<string> set;
            if (!book.TryGetValue(md5, out set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                book[md5] = set;
            }
            set.Add(acct ?? "");
        }

        public void Match()
        {
            double now = JsonUtil.UnixNowDouble();
            List<Dictionary<string, object>> pending;
            var used = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            lock (_store.SyncRoot)
            {
                pending = _store.Db.QueryRows(
                    "SELECT id, ts, captured_at, imgs, acct FROM messages WHERE imgs IS NOT NULL AND img_md5 IS NULL AND captured_at>?",
                    now - 1800.0);
                if (pending.Count == 0) return;

                var usedRows = _store.Db.QueryArrays(
                    "SELECT img_md5, acct FROM messages WHERE img_md5 IS NOT NULL AND captured_at>?",
                    now - 86400.0);
                for (int i = 0; i < usedRows.Count; i++)
                {
                    string v = usedRows[i][0] == null ? null : usedRows[i][0].ToString();
                    string a = usedRows[i][1] == null ? "" : usedRows[i][1].ToString();
                    var list = JsonUtil.ParseList(v);
                    if (list == null) continue;
                    for (int j = 0; j < list.Count; j++)
                    {
                        if (list[j] != null)
                        {
                            string x = list[j].ToString().ToLowerInvariant();
                            if (x.Length > 0) MarkTaken(used, x, a);
                        }
                    }
                }
            }

            var pairs = new List<MatchPair>();
            var pendingDims = new List<List<int[]>>(pending.Count);

            for (int pi = 0; pi < pending.Count; pi++)
            {
                var r = pending[pi];
                long rid = JsonUtil.GetLong(r, "id", 0);
                double t = RowTs(r);
                var dims = ParseDimsList(r.ContainsKey("imgs") ? r["imgs"] : null);
                pendingDims.Add(dims);
                string acct = JsonUtil.GetStr(r, "acct", "");
                var cands = _cache.Candidates(t + WINDOW_BEFORE, t + WINDOW_AFTER, acct);

                for (int k = 0; k < dims.Count; k++)
                {
                    int[] d = dims[k];
                    for (int ci = 0; ci < cands.Count; ci++)
                    {
                        double ct = cands[ci].Item1;
                        string md5 = cands[ci].Item2;
                        if (TakenBy(used, md5, acct)) continue;

                        Tuple<int, int> sz = _cache.SizeOf(md5);
                        double ard;
                        if (d != null && d[0] > 20 && d[1] > 20 && sz != null && sz.Item2 > 0)
                        {
                            double ear = (double)d[0] / (double)d[1];
                            double far = (double)sz.Item1 / (double)sz.Item2;
                            ard = Math.Abs(far - ear) / ear;
                            if (ard > AR_TOL) continue;
                        }
                        else
                        {
                            ard = AR_TOL;
                        }
                        pairs.Add(new MatchPair
                        {
                            Cost = ard * 50.0 + Math.Abs(ct - t) / 20.0,
                            RowId = rid,
                            Index = k,
                            Md5 = md5,
                            Acct = acct
                        });
                    }
                }
            }

            pairs.Sort();
            var taken = new Dictionary<string, string>(StringComparer.Ordinal);
            var usedNow = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < pairs.Count; i++)
            {
                MatchPair p = pairs[i];
                string slotKey = p.RowId + ":" + p.Index;
                if (taken.ContainsKey(slotKey) || TakenBy(usedNow, p.Md5, p.Acct)) continue;
                taken[slotKey] = p.Md5;
                MarkTaken(usedNow, p.Md5, p.Acct);
            }

            for (int pi = 0; pi < pending.Count; pi++)
            {
                var r = pending[pi];
                long rid = JsonUtil.GetLong(r, "id", 0);
                int n = pendingDims[pi].Count;
                var got = new object[n];
                int hitCount = 0;
                for (int k = 0; k < n; k++)
                {
                    string m;
                    if (taken.TryGetValue(rid + ":" + k, out m))
                    {
                        got[k] = m;
                        hitCount++;
                    }
                    else
                    {
                        got[k] = null;
                    }
                }
                double age = now - JsonUtil.GetDouble(r, "captured_at", now);
                if (((n == 0 || hitCount == n) && age >= 30.0) || age >= 240.0)
                {
                    _store.Update(rid, new Dictionary<string, object> { { "img_md5", JsonUtil.Serialize(got) } });
                    lock (_statusLock) { _matched += hitCount; }
                }
            }
        }

        // ================================================================ Step 2: Prompt <-> Image message
        private List<Dictionary<string, object>> QueryDb(string sql, params object[] args)
        {
            lock (_store.SyncRoot)
            {
                return _store.Db.QueryRows(sql, args);
            }
        }

        private Dictionary<string, object> ImageMsgOf(string chat, string sender, long beforeId, double beforeTs, double within, double? ar, out int? quotedIndex)
        {
            quotedIndex = null;
            if (string.IsNullOrEmpty(chat) || string.IsNullOrEmpty(sender)) return null;
            int lim = ar.HasValue ? 30 : 1;
            var rows = QueryDb(
                "SELECT id, ts, captured_at, imgs, img_md5, text, acct FROM messages " +
                "WHERE chat=? AND sender=? AND id<? AND kind<>'deleted' AND text LIKE '%[图片]%' " +
                "AND COALESCE(ts, captured_at)>=? ORDER BY id DESC LIMIT ?",
                chat, sender, beforeId, beforeTs - within, lim);

            if (ar.HasValue && ar.Value > 0.0)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var dims = ParseDimsList(rows[i].ContainsKey("imgs") ? rows[i]["imgs"] : null);
                    for (int idx = 0; idx < dims.Count; idx++)
                    {
                        double? a = AspectRatio(dims[idx]);
                        if (a.HasValue && Math.Abs(a.Value - ar.Value) / ar.Value < 0.06)
                        {
                            quotedIndex = idx;
                            return rows[i];
                        }
                    }
                }
            }
            return rows.Count > 0 ? rows[0] : null;
        }

        private Dictionary<string, object> FindQuoted(string chat, string sender, string text, long beforeId, double beforeTs, string preferTarget)
        {
            string nt = NormText(text);
            if (nt.Length == 0 || string.IsNullOrEmpty(chat) || string.IsNullOrEmpty(sender)) return null;

            var rows = QueryDb(
                "SELECT * FROM messages WHERE chat=? AND sender=? AND id<? AND kind<>'deleted' " +
                "AND COALESCE(ts, captured_at)>=? ORDER BY id DESC LIMIT 80",
                chat, sender, beforeId, beforeTs - CHAIN_WITHIN);

            var cands = new List<Dictionary<string, object>>();
            for (int i = 0; i < rows.Count; i++)
            {
                string n = NormText(JsonUtil.GetStr(rows[i], "text", ""));
                if (n.Length > 0 && (n == nt || (nt.Length >= 4 && (n.IndexOf(nt, StringComparison.Ordinal) >= 0 || nt.IndexOf(n, StringComparison.Ordinal) >= 0))))
                    cands.Add(rows[i]);
            }
            if (cands.Count == 0) return null;

            var atNames = ExtractAtNames(text);
            if (atNames.Count > 0)
            {
                for (int i = 0; i < cands.Count; i++)
                {
                    var tgts = AskTargets(cands[i]);
                    for (int j = 0; j < atNames.Count; j++)
                        if (TargetMatches(atNames[j], tgts)) return cands[i];
                }
                for (int i = 0; i < cands.Count; i++)
                    if (AskTargets(cands[i]).Count == 0) return cands[i];
                return null;
            }

            if (!string.IsNullOrEmpty(preferTarget))
            {
                for (int i = 0; i < cands.Count; i++)
                    if (TargetMatches(preferTarget, AskTargets(cands[i]))) return cands[i];
            }
            return cands[0];
        }

        private SourceMatch SourceMsg(Dictionary<string, object> p)
        {
            string chat = JsonUtil.GetStr(p, "chat", "");
            string sender = JsonUtil.GetStr(p, "sender", "");
            long pid = JsonUtil.GetLong(p, "id", 0);
            double pt = RowTs(p);
            string rs, rt;
            List<int[]> rimgs;
            ReplyParts(p, out rs, out rt, out rimgs);

            // 1. Prompt directly quotes an image
            if (!string.IsNullOrEmpty(rs) && rimgs.Count > 0)
            {
                int? qIdx;
                var got = ImageMsgOf(chat, rs, pid, pt, CHAIN_WITHIN, AspectRatio(rimgs[0]), out qIdx);
                if (got != null)
                    return new SourceMatch { Row = got, Via = "quote", Poster = rs, QuotedIndex = qIdx };
            }

            // 2. Prompt quotes another user's ask (kkt / kko / 求词 / etc.) -> trace up to the original image
            if (!string.IsNullOrEmpty(rs) && !string.IsNullOrEmpty(rt))
            {
                var q = FindQuoted(chat, rs, rt, pid, pt, sender);
                if (q != null)
                {
                    string qs, qt;
                    List<int[]> qimgs;
                    ReplyParts(q, out qs, out qt, out qimgs);
                    long qid = JsonUtil.GetLong(q, "id", 0);
                    double qts = RowTs(q);
                    string qText = JsonUtil.GetStr(q, "text", "");
                    string askPreview = Trunc30(!string.IsNullOrEmpty(qText) ? qText : rt);

                    if (!string.IsNullOrEmpty(qs) && qimgs.Count > 0)
                    {
                        int? qIdx;
                        var got = ImageMsgOf(chat, qs, qid, qts, CHAIN_WITHIN, AspectRatio(qimgs[0]), out qIdx);
                        if (got != null)
                            return new SourceMatch { Row = got, Via = "chain", Poster = qs, Asker = rs, Ask = askPreview, QuotedIndex = qIdx };
                    }
                    if (IsAsk(!string.IsNullOrEmpty(qText) ? qText : (rt ?? "")))
                    {
                        int? qIdx;
                        var got = ImageMsgOf(chat, sender, qid, qts, CHAIN_WITHIN, null, out qIdx);
                        if (got != null)
                            return new SourceMatch { Row = got, Via = "ask", Poster = sender, Asker = rs, Ask = askPreview, QuotedIndex = qIdx };
                    }
                }
            }

            // 2-b. No formal quote, but @mentioned someone who recently asked for prompts
            object rawMentions;
            if (string.IsNullOrEmpty(rs) && p.TryGetValue("mentions", out rawMentions) && rawMentions != null)
            {
                List<string> mentions = rawMentions is string ? JsonUtil.ParseStringList((string)rawMentions) : ToStringList(JsonUtil.AsList(rawMentions));
                if (mentions.Count > 0)
                {
                    var q = RecentAskBy(_store, chat, mentions, pt, 1800.0, pid, sender);
                    if (q != null)
                    {
                        string qs, qt;
                        List<int[]> qimgs;
                        ReplyParts(q, out qs, out qt, out qimgs);
                        long qid = JsonUtil.GetLong(q, "id", 0);
                        double qts = RowTs(q);
                        string qSender = JsonUtil.GetStr(q, "sender", "");
                        string askPreview = Trunc30(JsonUtil.GetStr(q, "text", ""));

                        if (!string.IsNullOrEmpty(qs) && qimgs.Count > 0)
                        {
                            int? qIdx;
                            var got = ImageMsgOf(chat, qs, qid, qts, CHAIN_WITHIN, AspectRatio(qimgs[0]), out qIdx);
                            if (got != null)
                                return new SourceMatch { Row = got, Via = "at_chain", Poster = qs, Asker = qSender, Ask = askPreview, QuotedIndex = qIdx };
                        }
                        object qRawM;
                        if (q.TryGetValue("mentions", out qRawM) && qRawM != null)
                        {
                            List<string> qMentions = qRawM is string ? JsonUtil.ParseStringList((string)qRawM) : ToStringList(JsonUtil.AsList(qRawM));
                            for (int i = 0; i < qMentions.Count; i++)
                            {
                                string poster = qMentions[i];
                                if (!string.IsNullOrEmpty(poster) && poster != qSender)
                                {
                                    int? qIdx;
                                    var got = ImageMsgOf(chat, poster, qid, qts, SOURCE_WITHIN, null, out qIdx);
                                    if (got != null)
                                        return new SourceMatch { Row = got, Via = "at_mention", Poster = poster, Asker = qSender, Ask = askPreview, QuotedIndex = qIdx };
                                }
                            }
                        }
                        {
                            int? qIdx;
                            var got = ImageMsgOf(chat, sender, qid, qts, CHAIN_WITHIN, null, out qIdx);
                            if (got != null)
                                return new SourceMatch { Row = got, Via = "at_ask", Poster = sender, Asker = qSender, Ask = askPreview, QuotedIndex = qIdx };
                        }
                    }
                }
            }

            // 3. Default: same sender in same chat within 3 hours (including images attached to the prompt itself)
            {
                int? qIdx;
                var got = ImageMsgOf(chat, sender, pid + 1, pt, SOURCE_WITHIN, null, out qIdx);
                return new SourceMatch { Row = got, Via = "sender", Poster = sender, QuotedIndex = qIdx };
            }
        }

        private void LinkOne(Dictionary<string, object> p, double now)
        {
            long pid = JsonUtil.GetLong(p, "id", 0);
            double capturedAt = JsonUtil.GetDouble(p, "captured_at", now);
            string pText = JsonUtil.GetStr(p, "text", "");
            string pSender = JsonUtil.GetStr(p, "sender", "");

            SourceMatch sm = SourceMsg(p);
            if (sm == null || sm.Row == null)
            {
                _store.Update(pid, new Dictionary<string, object> { { "src_state", "none" } });
                return;
            }

            var src = sm.Row;
            double t0 = RowTs(src);
            string acct = JsonUtil.GetStr(src, "acct", "");
            var md5s = new List<string>();
            string how = "shape";

            string imgMd5Raw = JsonUtil.GetStr(src, "img_md5", null);
            string imgsRaw = JsonUtil.GetStr(src, "imgs", null);

            if (!string.IsNullOrEmpty(imgMd5Raw))
            {
                var matches = JsonUtil.ParseList(imgMd5Raw);
                if (matches != null)
                {
                    if (sm.QuotedIndex.HasValue && sm.QuotedIndex.Value >= 0 && sm.QuotedIndex.Value < matches.Count)
                    {
                        object chosen = matches[sm.QuotedIndex.Value];
                        matches.RemoveAt(sm.QuotedIndex.Value);
                        matches.Insert(0, chosen);
                    }
                    for (int i = 0; i < matches.Count; i++)
                    {
                        if (matches[i] != null)
                        {
                            string m = matches[i].ToString().ToLowerInvariant();
                            if (m.Length > 0) md5s.Add(m);
                        }
                    }
                }
            }
            else if (!string.IsNullOrEmpty(imgsRaw))
            {
                if (now - capturedAt < 600.0)
                {
                    _store.Update(pid, new Dictionary<string, object> { { "src_state", "wait" } });
                    return;
                }
            }
            else
            {
                // Legacy message without display dimensions: accept only if unique in time window
                var c = _cache.Candidates(t0 - 3.0, t0 + 30.0, acct);
                if (c.Count == 1)
                {
                    md5s.Add(c[0].Item2);
                    how = "time";
                }
            }

            // Cross-check with original image generation metadata; prefer metadata-matched original
            string best = null;
            double bestSim = 0.0;
            var pool = new List<string>();
            var poolSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < md5s.Count; i++)
                if (poolSeen.Add(md5s[i])) pool.Add(md5s[i]);
            var nearCands = _cache.Candidates(t0 - 5.0, t0 + 300.0, acct);
            for (int i = 0; i < nearCands.Count; i++)
                if (poolSeen.Add(nearCands[i].Item2)) pool.Add(nearCands[i].Item2);

            for (int i = 0; i < pool.Count; i++)
            {
                string md5 = pool[i];
                string ori = _cache.OriPath(md5);
                if (string.IsNullOrEmpty(ori)) continue;
                string metaPrompt = ori.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    ? QqCache.PngTextPrompt(ori)
                    : "";
                if (string.IsNullOrEmpty(metaPrompt) && !string.IsNullOrEmpty(ImgMeta.HasMeta(ori)))
                {
                    try
                    {
                        var meta = ImgMeta.ReadMeta(File.ReadAllBytes(ori));
                        if (meta != null) metaPrompt = JsonUtil.GetStr(meta, "positive", "");
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(metaPrompt)) continue;
                double sim = QqCache.TextSimilarity(metaPrompt, pText);
                if (sim >= 0.5 && sim > bestSim && IsAnimated(md5) == false)
                {
                    best = md5;
                    bestSim = sim;
                }
            }

            if (best != null)
            {
                var reordered = new List<string> { best };
                for (int i = 0; i < md5s.Count; i++)
                    if (!string.Equals(md5s[i], best, StringComparison.OrdinalIgnoreCase)) reordered.Add(md5s[i]);
                md5s = reordered;
            }
            else if (md5s.Count > 1 && !sm.QuotedIndex.HasValue)
            {
                // Prefer originals that carry generation metadata when multiple images exist and none was specifically quoted
                var withMeta = new List<string>();
                var withoutMeta = new List<string>();
                for (int i = 0; i < md5s.Count; i++)
                {
                    string ori = _cache.OriPath(md5s[i]);
                    if (!string.IsNullOrEmpty(ori) && !string.IsNullOrEmpty(ImgMeta.HasMeta(ori)))
                        withMeta.Add(md5s[i]);
                    else
                        withoutMeta.Add(md5s[i]);
                }
                if (withMeta.Count > 0)
                {
                    withMeta.AddRange(withoutMeta);
                    md5s = withMeta;
                }
            }

            // Save first static image in priority order
            string saved = null;
            for (int i = 0; i < md5s.Count; i++)
            {
                if (Save(md5s[i]))
                {
                    saved = md5s[i];
                    break;
                }
            }

            if (string.IsNullOrEmpty(saved))
            {
                bool anyNonAnim = false;
                for (int i = 0; i < md5s.Count; i++)
                {
                    if (IsAnimated(md5s[i]) != true) { anyNonAnim = true; break; }
                }
                bool wait = (now - capturedAt < 600.0) && anyNonAnim;
                _store.Update(pid, new Dictionary<string, object> { { "src_state", wait ? "wait" : "none" } });
                return;
            }

            if (string.Equals(saved, best, StringComparison.OrdinalIgnoreCase))
                how = "meta";

            var info = new Dictionary<string, object>
            {
                { "md5s", new List<string> { saved } },
                { "how", how },
                { "via", sm.Via },
                { "from", JsonUtil.GetLong(src, "id", 0) },
                { "sender", !string.IsNullOrEmpty(sm.Poster) ? sm.Poster : pSender },
                { "ts", t0 }
            };
            if (!string.IsNullOrEmpty(sm.Asker)) info["asker"] = sm.Asker;
            if (!string.IsNullOrEmpty(sm.Ask)) info["ask"] = sm.Ask;
            if (string.IsNullOrEmpty(_cache.OriPath(saved))) info["thumb"] = true;

            _store.Update(pid, new Dictionary<string, object>
            {
                { "src", JsonUtil.Serialize(info) },
                { "src_state", "linked" }
            });
            lock (_statusLock) { _linked++; }
            Logger.Info("imagelink", string.Format("提示词 #{0} 对上了图 {1}（{2} / {3}）",
                pid, saved.Length >= 8 ? saved.Substring(0, 8) : saved, sm.Via, how));
        }

        public void Link()
        {
            double now = JsonUtil.UnixNowDouble();
            var prompts = QueryDb(
                "SELECT id, chat, sender, ts, captured_at, text, imgs, img_md5, src_state, " +
                "reply, reply_sender, reply_text, reply_imgs, mentions FROM messages " +
                "WHERE is_prompt=1 AND kind<>'deleted' AND (src_state IS NULL OR src_state='wait') LIMIT 50");

            for (int i = 0; i < prompts.Count; i++)
            {
                try
                {
                    LinkOne(prompts[i], now);
                }
                catch (Exception ex)
                {
                    Logger.Error("imagelink", "关联图片出错：" + ex.Message);
                }
            }
            lock (_statusLock) { _last = now; }
        }

        // ================================================================ Paths, animated detection, saving
        public string SavedPath(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return null;
            md5 = md5.ToLowerInvariant();
            for (int i = 0; i < IMG_EXTS.Length; i++)
            {
                string p = Path.Combine(_imgDir, md5 + IMG_EXTS[i]);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public string PlainPath(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return null;
            string p = Path.Combine(_plainDir, md5.ToLowerInvariant() + ".png");
            return File.Exists(p) ? p : null;
        }

        public string ShownPath(string md5, bool plain)
        {
            if (plain)
            {
                string pp = PlainPath(md5);
                if (!string.IsNullOrEmpty(pp)) return pp;
            }
            string sp = SavedPath(md5);
            if (!string.IsNullOrEmpty(sp)) return sp;
            return _cache != null ? _cache.BestPath(md5) : null;
        }

        public bool SetPlain(string md5, bool on)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return false;
            md5 = md5.ToLowerInvariant();
            string path = on ? PlainPath(md5) : SavedPath(md5);
            ImgMetaRecord old = _store.GetImgMeta(md5);
            if (string.IsNullOrEmpty(path) || old.Mix == 0) return false;
            if (_store.SetImgMeta(md5, old.Sig, ImgMeta.HasMeta(path), on ? 1 : 2))
            {
                lock (_store.SyncRoot) { _store.VersionPrompts++; }
            }
            return true;
        }

        private List<string> Copies(string md5, string savedPath)
        {
            var res = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string ori = _cache != null ? _cache.OriPath(md5) : null;
            if (!string.IsNullOrEmpty(ori) && seen.Add(ori)) res.Add(ori);
            if (!string.IsNullOrEmpty(savedPath) && seen.Add(savedPath)) res.Add(savedPath);
            if (_cache != null)
            {
                var all = _cache.AllPaths(md5);
                for (int i = 0; i < all.Count; i++)
                    if (!string.IsNullOrEmpty(all[i]) && seen.Add(all[i])) res.Add(all[i]);
            }
            return res;
        }

        private bool IsAnimatedFileCached(string path, long size, long mtimeTicks)
        {
            string key = path + "|" + size + "|" + mtimeTicks;
            lock (_animLock)
            {
                bool cached;
                if (_animCache.TryGetValue(key, out cached)) return cached;
            }
            bool anim = DetectAnimatedFile(path);
            lock (_animLock)
            {
                if (!_animCache.ContainsKey(key))
                {
                    _animCache[key] = anim;
                    _animOrder.AddLast(key);
                    while (_animOrder.Count > 1024)
                    {
                        string oldest = _animOrder.First.Value;
                        _animOrder.RemoveFirst();
                        _animCache.Remove(oldest);
                    }
                }
            }
            return anim;
        }

        private static bool DetectAnimatedFile(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] head = new byte[32];
                int n = fs.Read(head, 0, head.Length);
                if (n < 6) throw new InvalidDataException("file too small");

                // JPEG / BMP are never animated
                if (head[0] == 0xFF && head[1] == 0xD8) return false;
                if (head[0] == 'B' && head[1] == 'M') return false;

                // PNG / APNG: inspect chunks for acTL before IDAT
                if (n >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
                    && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A)
                {
                    fs.Seek(8, SeekOrigin.Begin);
                    byte[] ch = new byte[8];
                    while (fs.Read(ch, 0, 8) == 8)
                    {
                        uint len = ((uint)ch[0] << 24) | ((uint)ch[1] << 16) | ((uint)ch[2] << 8) | ch[3];
                        string type = Encoding.ASCII.GetString(ch, 4, 4);
                        if (type == "acTL" && len >= 8)
                        {
                            byte[] actl = new byte[8];
                            if (fs.Read(actl, 0, 8) == 8)
                            {
                                uint frames = ((uint)actl[0] << 24) | ((uint)actl[1] << 16) | ((uint)actl[2] << 8) | actl[3];
                                return frames > 1;
                            }
                            return false;
                        }
                        if (type == "IDAT" || type == "IEND") return false;
                        fs.Seek((long)len + 4, SeekOrigin.Current);
                    }
                    return false;
                }

                // WEBP: check VP8X animation flag (bit 1 at offset 20)
                if (n >= 21 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                    && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
                {
                    if (head[12] == 'V' && head[13] == 'P' && head[14] == '8' && head[15] == 'X')
                        return (head[20] & 0x02) != 0;
                    return false;
                }

                // GIF: check frame count via GDI+
                if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F' && head[3] == '8')
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    using (var img = Image.FromStream(fs, false, false))
                    {
                        return img.GetFrameCount(FrameDimension.Time) > 1;
                    }
                }

                // Unknown format: try GDI+ frame count
                fs.Seek(0, SeekOrigin.Begin);
                using (var img = Image.FromStream(fs, false, false))
                {
                    try { return img.GetFrameCount(FrameDimension.Time) > 1; }
                    catch { return false; }
                }
            }
        }

        private bool? IsAnimated(string md5)
        {
            bool checkedAny = false;
            var paths = Copies(md5, SavedPath(md5));
            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                try
                {
                    if (!File.Exists(path)) continue;
                    var fi = new FileInfo(path);
                    if (IsAnimatedFileCached(path, fi.Length, fi.LastWriteTimeUtc.Ticks))
                        return true;
                    checkedAny = true;
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch
                {
                    return null;
                }
            }
            return checkedAny ? (bool?)false : null;
        }

        private static byte[] ReadFileShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static bool IsWebp(byte[] content)
        {
            return content != null && content.Length >= 12
                && content[0] == 'R' && content[1] == 'I' && content[2] == 'F' && content[3] == 'F'
                && content[8] == 'W' && content[9] == 'E' && content[10] == 'B' && content[11] == 'P';
        }

        private static byte[] NormalizeForUntangle(byte[] content, bool strict, out bool valid)
        {
            valid = false;
            if (content == null || content.Length < 16) return null;
            if (IsWebp(content))
            {
                // GDI+ Bitmap cannot decode WebP natively on .NET 4.8; convert via WIC if codec exists
                try
                {
                    using (var ms = new MemoryStream(content))
                    {
                        var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        if (dec.Frames.Count > 1) return null;
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(dec.Frames[0]);
                        using (var outMs = new MemoryStream())
                        {
                            enc.Save(outMs);
                            valid = true;
                            return outMs.ToArray();
                        }
                    }
                }
                catch
                {
                    if (strict) throw new InvalidDataException("无法解码 WebP 图片进行解混淆检查");
                    return null;
                }
            }
            // Verify standard image decodes cleanly when strict=true
            if (strict)
            {
                using (var ms = new MemoryStream(content))
                using (var bmp = new Bitmap(ms))
                {
                    int w = bmp.Width, h = bmp.Height;
                    if (w < 16 || h < 16 || (long)w * h > Untangle.MAX_PIXELS)
                        throw new InvalidDataException("图片尺寸不支持解混淆检查");
                }
            }
            valid = true;
            return content;
        }

        private List<byte[]> CandidateContents(List<string> paths, bool forVision)
        {
            var found = new List<Tuple<long, long, int, int, string>>();
            var seenPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < paths.Count; i++)
            {
                string p = paths[i];
                if (string.IsNullOrEmpty(p) || !seenPath.Add(p)) continue;
                try
                {
                    if (!File.Exists(p)) continue;
                    var fi = new FileInfo(p);
                    if (IsAnimatedFileCached(p, fi.Length, fi.LastWriteTimeUtc.Ticks))
                    {
                        if (forVision) throw new InvalidOperationException("动图不参与核对");
                        continue;
                    }
                    Tuple<int, int> dims = QqCache.ImageDims(p);
                    if (dims == null || dims.Item1 <= 0 || dims.Item2 <= 0)
                    {
                        if (forVision) throw new InvalidDataException("无法读取图片尺寸");
                        continue;
                    }
                    long area = (long)dims.Item1 * dims.Item2;
                    if (forVision || (fi.Length >= MIN_UNTANGLE_BYTES && area >= MIN_UNTANGLE_PIXELS))
                        found.Add(Tuple.Create(area, fi.Length, dims.Item1, dims.Item2, p));
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch
                {
                    if (forVision) throw;
                }
            }

            found.Sort(delegate(Tuple<long, long, int, int, string> a, Tuple<long, long, int, int, string> b)
            {
                int c = b.Item1.CompareTo(a.Item1);
                return c != 0 ? c : b.Item2.CompareTo(a.Item2);
            });

            var triedDims = new HashSet<string>(StringComparer.Ordinal);
            var outList = new List<byte[]>();
            for (int i = 0; i < found.Count; i++)
            {
                var item = found[i];
                string dimKey = item.Item3 + "x" + item.Item4;
                if (!triedDims.Add(dimKey)) continue;
                try
                {
                    outList.Add(ReadFileShared(item.Item5));
                }
                catch
                {
                    if (forVision) throw;
                }
            }
            return outList;
        }

        private byte[] RestoreBest(List<string> paths)
        {
            var cands = CandidateContents(paths, false);
            for (int i = 0; i < cands.Count; i++)
            {
                bool ok;
                byte[] norm = NormalizeForUntangle(cands[i], false, out ok);
                if (!ok || norm == null) continue;
                byte[] png = Untangle.Restore(norm);
                if (png != null) return png;
            }
            return null;
        }

        public byte[] VisionImage(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return null;
            md5 = md5.ToLowerInvariant();
            if (IsAnimated(md5) != false) return null;

            string plain = PlainPath(md5);
            if (!string.IsNullOrEmpty(plain))
            {
                try { return ReadFileShared(plain); }
                catch { return null; }
            }

            byte[] original = null;
            try
            {
                var cands = CandidateContents(Copies(md5, SavedPath(md5)), true);
                for (int i = 0; i < cands.Count; i++)
                {
                    byte[] content = cands[i];
                    if (original == null) original = content;
                    bool ok;
                    byte[] norm = NormalizeForUntangle(content, true, out ok);
                    if (!ok || norm == null) return null;
                    byte[] png = Untangle.Restore(norm);
                    if (png != null) return png;
                }
            }
            catch
            {
                return null;
            }

            if (_store.GetImgMeta(md5).Mix != 0)
            {
                // Known scrambled image whose restored copy is missing and could not be restored: never send scrambled original
                return null;
            }
            return original;
        }

        public bool Save(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return false;
            md5 = md5.ToLowerInvariant();
            if (IsAnimated(md5) != false) return false;
            if (!string.IsNullOrEmpty(SavedPath(md5))) return true;
            string src = _cache != null ? _cache.BestPath(md5) : null;
            if (string.IsNullOrEmpty(src)) return false;
            string ext = Path.GetExtension(src).ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) ext = ".jpg";
            string dst = Path.Combine(_imgDir, md5 + ext);
            string tmp = dst + ".tmp";
            try
            {
                Directory.CreateDirectory(_imgDir);
                File.Copy(src, tmp, true);
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                return true;
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }

        private void SkipAnimatedThumb(string md5)
        {
            lock (_store.SyncRoot)
            {
                var rows = _store.Db.QueryArrays(
                    "SELECT id, src FROM messages WHERE src_state IN ('linked','off') AND instr(src,?)>0", md5);
                for (int i = 0; i < rows.Count; i++)
                {
                    long rid = Convert.ToInt64(rows[i][0]);
                    string raw = rows[i][1] == null ? null : rows[i][1].ToString();
                    var src = JsonUtil.ParseDict(raw);
                    if (src == null || !JsonUtil.GetBool(src, "thumb", false)) continue;

                    bool hit = false;
                    var md5List = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
                    if (md5List != null)
                    {
                        for (int j = 0; j < md5List.Count; j++)
                            if (md5List[j] != null && string.Equals(md5List[j].ToString(), md5, StringComparison.OrdinalIgnoreCase))
                            { hit = true; break; }
                    }
                    if (!hit)
                    {
                        var offs = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
                        if (offs != null)
                        {
                            for (int j = 0; j < offs.Count; j++)
                            {
                                var od = offs[j] as Dictionary<string, object>;
                                if (od != null && string.Equals(JsonUtil.GetStr(od, "m"), md5, StringComparison.OrdinalIgnoreCase))
                                { hit = true; break; }
                            }
                        }
                    }
                    if (hit)
                        _store.Update(rid, new Dictionary<string, object> { { "src", null }, { "src_state", "wait" } });
                }
            }
        }

        public void Upgrade()
        {
            double now = JsonUtil.UnixNowDouble();
            if (now - _upgradedAt < 300.0) return;
            _upgradedAt = now;

            string[] files;
            try { files = Directory.GetFiles(_imgDir); }
            catch { return; }

            for (int i = 0; i < files.Length; i++)
            {
                string cur = files[i];
                string fname = Path.GetFileName(cur);
                if (fname.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                string md5 = Path.GetFileNameWithoutExtension(fname).ToLowerInvariant();
                if (!MD5_RE.IsMatch(md5)) continue;

                string ori = _cache != null ? _cache.OriPath(md5) : null;
                if (string.IsNullOrEmpty(ori)) continue;

                try
                {
                    bool? anim = IsAnimated(md5);
                    if (anim == true) SkipAnimatedThumb(md5);
                    if (anim != false) continue;

                    long oriSize = new FileInfo(ori).Length;
                    long curSize = new FileInfo(cur).Length;
                    if (oriSize <= curSize) continue;

                    string curExt = Path.GetExtension(cur).ToLowerInvariant();
                    string oriExt = Path.GetExtension(ori).ToLowerInvariant();
                    string newExt = !string.IsNullOrEmpty(oriExt) ? oriExt : curExt;
                    string dst = Path.Combine(_imgDir, md5 + newExt);
                    string tmp = dst + ".tmp";

                    File.Copy(ori, tmp, true);
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);
                    if (!string.Equals(dst, cur, StringComparison.OrdinalIgnoreCase) && File.Exists(cur))
                    {
                        try { File.Delete(cur); } catch { }
                    }
                    Logger.Info("imagelink", "图 " + md5.Substring(0, 8) + " 换成了原图");
                }
                catch { }
            }
        }

        // ================================================================ Metadata & untangle scan
        private Tuple<string, int> UntangleAndCheck(string md5, string path, string source, int was)
        {
            byte[] png = RestoreBest(Copies(md5, path));
            string found;
            if (png != null)
            {
                var meta = ImgMeta.ReadMeta(png);
                found = meta != null ? JsonUtil.GetStr(meta, "source", "none") : "";
                if (found == "none") found = "";
                if (!string.IsNullOrEmpty(source) && string.IsNullOrEmpty(found) && was == 0)
                    return Tuple.Create(source, 0);

                Directory.CreateDirectory(_plainDir);
                string dst = Path.Combine(_plainDir, md5 + ".png");
                string tmp = dst + ".tmp";
                File.WriteAllBytes(tmp, png);
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                Logger.Info("imagelink", "图 " + md5.Substring(0, 8) + " 是打乱过的，已还原");
            }
            else if (was != 0)
            {
                string plain = PlainPath(md5);
                found = !string.IsNullOrEmpty(plain) ? ImgMeta.HasMeta(plain) : source;
            }
            else
            {
                return Tuple.Create(source, 0);
            }
            return was == 2 ? Tuple.Create(source, 2) : Tuple.Create(found, 1);
        }

        public int ScanMetaOnce()
        {
            int changed = 0;
            double t0 = JsonUtil.UnixNowDouble();
            string ver = ImgMeta.VERSION + "." + Untangle.VERSION;

            string[] paths;
            try { paths = Directory.GetFiles(_imgDir); }
            catch { return 0; }

            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                string fname = Path.GetFileName(path);
                if (fname.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                string md5 = Path.GetFileNameWithoutExtension(fname).ToLowerInvariant();
                if (!MD5_RE.IsMatch(md5)) continue;

                FileInfo fi;
                try { fi = new FileInfo(path); }
                catch { continue; }

                long mtimeSec = (long)(fi.LastWriteTimeUtc - EPOCH_UTC).TotalSeconds;
                string sig = string.Format("{0}:{1}:{2}", ver, fi.Length, mtimeSec);
                ImgMetaRecord old = _store.GetImgMeta(md5);
                if (old.Sig == sig) continue;

                if (JsonUtil.UnixNowDouble() - t0 > 4.0) break;

                string source = "";
                int mix = old.Mix;
                try
                {
                    var r = UntangleAndCheck(md5, path, ImgMeta.HasMeta(path), old.Mix);
                    source = r.Item1;
                    mix = r.Item2;
                }
                catch (IOException)
                {
                    continue; // file busy: retry next round
                }
                catch (Exception ex)
                {
                    Logger.Error("imagelink", "读元数据出错：" + fname + " - " + ex.Message);
                    source = "";
                }

                if (_store.SetImgMeta(md5, sig, source, mix))
                    changed++;
            }

            if (changed > 0)
            {
                lock (_store.SyncRoot) { _store.VersionPrompts++; }
            }
            return changed;
        }

        public void RunOnce()
        {
            if (_cache != null) _cache.Scan();
            Match();
            Link();
            Upgrade();
            ScanMetaOnce();
        }

        public void RunLoop()
        {
            while (!StopFlag)
            {
                try
                {
                    if (_settings == null || _settings.GetBool("link_images", true))
                        RunOnce();
                }
                catch (Exception ex)
                {
                    Logger.Error("imagelink", "图片关联出错：" + ex.Message);
                }
                for (int i = 0; i < 30 && !StopFlag; i++)
                {
                    if (_kickEvent.WaitOne(200)) break;
                }
            }
        }
    }
}
