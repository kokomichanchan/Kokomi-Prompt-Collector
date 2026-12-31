using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KokomiCollector
{
    public sealed class ImgMetaRecord
    {
        public string Sig;
        public string Source;
        public int Mix;
        public ImgMetaRecord(string sig, string source, int mix) { Sig = sig ?? ""; Source = source ?? ""; Mix = mix; }
    }

    public sealed class Store : IDisposable
    {
        private const string SCHEMA = @"
CREATE TABLE IF NOT EXISTS messages (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    chat         TEXT NOT NULL,
    msg_id       TEXT NOT NULL,
    sender       TEXT,
    is_self      INTEGER DEFAULT 0,
    ts           INTEGER,
    ts_label     TEXT,
    captured_at  INTEGER,
    kind         TEXT,
    text         TEXT,
    reply        TEXT,
    text_hash    TEXT,
    score        INTEGER DEFAULT 0,
    rule_cat     TEXT,
    is_prompt    INTEGER,
    judged_by    TEXT,
    ai_state     TEXT DEFAULT 'none',
    ai_tries     INTEGER DEFAULT 0,
    category     TEXT,
    title        TEXT,
    summary      TEXT,
    tags         TEXT,
    confidence   REAL,
    fav          INTEGER DEFAULT 0,
    note         TEXT,
    UNIQUE(chat, msg_id)
);
CREATE INDEX IF NOT EXISTS idx_prompt ON messages(is_prompt, ts);
CREATE INDEX IF NOT EXISTS idx_ai ON messages(ai_state);
CREATE INDEX IF NOT EXISTS idx_hash ON messages(text_hash);
CREATE INDEX IF NOT EXISTS idx_msgid ON messages(msg_id);
CREATE INDEX IF NOT EXISTS idx_chat_id ON messages(chat, id);
CREATE INDEX IF NOT EXISTS idx_judge ON messages(judged_by, is_prompt, score);
CREATE TABLE IF NOT EXISTS ai_calls (
    id INTEGER PRIMARY KEY, ts INTEGER, kind TEXT, backend TEXT, model TEXT, effort TEXT,
    n INTEGER, ok INTEGER, error TEXT, secs REAL,
    in_tok INTEGER, cached INTEGER, out_tok INTEGER, reasoning INTEGER, cost REAL,
    source TEXT DEFAULT 'live'
);
CREATE INDEX IF NOT EXISTS idx_ai_calls_ts ON ai_calls(ts);
CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT);
CREATE TABLE IF NOT EXISTS rename_hits (old TEXT, new TEXT, msg_id TEXT, PRIMARY KEY (old, new, msg_id));
CREATE TABLE IF NOT EXISTS rename_no (old TEXT, new TEXT, at INTEGER, PRIMARY KEY (old, new));
CREATE TABLE IF NOT EXISTS people (chat TEXT, name TEXT, uin TEXT, tries INTEGER DEFAULT 0, at INTEGER, PRIMARY KEY (chat, name));
CREATE INDEX IF NOT EXISTS idx_people_uin ON people(uin);
CREATE TABLE IF NOT EXISTS imgmeta (md5 TEXT PRIMARY KEY, sig TEXT, source TEXT);
CREATE TABLE IF NOT EXISTS nai_calls (
    id INTEGER PRIMARY KEY, ts INTEGER, provider TEXT, model TEXT, asked_model TEXT,
    width INTEGER, height INTEGER, steps INTEGER, auto INTEGER, ok INTEGER, error TEXT, secs REAL,
    anlas_before REAL, anlas_after REAL, msg_id INTEGER, source TEXT DEFAULT 'live'
);
CREATE INDEX IF NOT EXISTS idx_nai_calls_ts ON nai_calls(ts);
";

        private const string LIST_COLS = @"m.id, m.chat, m.sender, m.is_self, m.ts, m.ts_label, m.captured_at, m.kind,
    substr(m.text, 1, 400) AS preview, length(m.text) AS text_len, m.reply, m.score, m.rule_cat, m.is_prompt,
    m.judged_by, m.ai_state, m.ai_error, m.category, m.title, m.summary, m.tags, m.confidence, m.note, m.src,
    m.nai_preview, m.nai_state, m.nai_manual_at, m.text_hash";

        private static readonly Dictionary<string, string> VIEW_WHERE = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "yes", "is_prompt=1" },
            { "fav", "is_prompt=1" },
            { "queue", "is_prompt=1 AND nai_manual_at IS NOT NULL AND nai_state IN ('queued','running','done','error')" },
            { "maybe", "kind='text' AND ((ai_state='pending' AND COALESCE(judged_by,'')<>'user') OR is_prompt IS NULL OR (is_prompt=0 AND judged_by='rule' AND score>=25))" },
            { "no", "is_prompt=0 AND judged_by IN ('ai','user') AND kind<>'deleted'" }
        };

        private static readonly Regex WS_RE = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex QQ_UIN_RE = new Regex(@"^[1-9]\d{4,11}$", RegexOptions.Compiled);

        public readonly string DbPath;
        public readonly SqliteDb Db;
        public readonly object SyncRoot;
        public long VersionPrompts = 1;
        public long VersionMessages = 1;
        public long MsgCount = 0;
        public readonly Dictionary<string, ImgMetaRecord> ImgMeta = new Dictionary<string, ImgMetaRecord>(StringComparer.OrdinalIgnoreCase);

        public Store(string path)
        {
            DbPath = path;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Db = new SqliteDb(path);
            SyncRoot = Db.SyncRoot;
            Db.RegisterTermMatch();
            Db.ExecScript("PRAGMA journal_mode=WAL;");
            Db.ExecScript(SCHEMA);
            EnsureColumns();
            LoadCache();
            AutoMergeTruncatedChats();
        }

        private void EnsureColumns()
        {
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Db.QueryRows("PRAGMA table_info(messages)"))
                cols.Add(JsonUtil.GetStr(r, "name"));

            string[][] extra = new string[][] {
                new string[] { "imgs", "TEXT" }, new string[] { "img_md5", "TEXT" },
                new string[] { "src", "TEXT" }, new string[] { "src_state", "TEXT" },
                new string[] { "reply_sender", "TEXT" }, new string[] { "reply_text", "TEXT" },
                new string[] { "reply_imgs", "TEXT" }, new string[] { "mentions", "TEXT" },
                new string[] { "ai_error", "TEXT" }, new string[] { "nai_preview", "TEXT" },
                new string[] { "nai_state", "TEXT" }, new string[] { "acct", "TEXT" },
                new string[] { "images_local", "INTEGER DEFAULT 0" },
                new string[] { "fav_at", "INTEGER" }, new string[] { "nai_manual_at", "REAL" }
            };
            for (int i = 0; i < extra.Length; i++)
            {
                if (!cols.Contains(extra[i][0]))
                    Db.ExecuteNonQuery("ALTER TABLE messages ADD COLUMN " + extra[i][0] + " " + extra[i][1]);
            }

            var imCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Db.QueryRows("PRAGMA table_info(imgmeta)"))
                imCols.Add(JsonUtil.GetStr(r, "name"));
            if (!imCols.Contains("mix"))
                Db.ExecuteNonQuery("ALTER TABLE imgmeta ADD COLUMN mix INTEGER DEFAULT 0");

            Db.ExecuteNonQuery("CREATE INDEX IF NOT EXISTS idx_nai_manual ON messages(nai_manual_at) WHERE nai_manual_at IS NOT NULL");
            Db.ExecuteNonQuery("CREATE INDEX IF NOT EXISTS idx_nai_wait ON messages(nai_manual_at, id) WHERE nai_state='queued'");
        }

        private void LoadCache()
        {
            lock (SyncRoot)
            {
                ImgMeta.Clear();
                foreach (var r in Db.QueryArrays("SELECT md5, sig, source, mix FROM imgmeta"))
                {
                    string md5 = r[0] == null ? "" : r[0].ToString().ToLowerInvariant();
                    if (md5.Length == 0) continue;
                    string sig = r[1] == null ? "" : r[1].ToString();
                    string src = r[2] == null ? "" : r[2].ToString();
                    int mix = r[3] == null ? 0 : Convert.ToInt32(r[3]);
                    ImgMeta[md5] = new ImgMetaRecord(sig, src, mix);
                }
                MsgCount = Db.QueryLong("SELECT COUNT(*) FROM messages");
            }
        }

        public static string TextHash(string text)
        {
            string norm = WS_RE.Replace(text ?? "", "").ToLowerInvariant();
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(norm));
                var sb = new StringBuilder(32);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool IsTruncatedTitle(string shortTitle, string fullTitle)
        {
            if (string.IsNullOrEmpty(shortTitle) || string.IsNullOrEmpty(fullTitle) || shortTitle == fullTitle) return false;
            if (fullTitle.EndsWith("…") || fullTitle.EndsWith("...")) return false;
            string stem = shortTitle.EndsWith("...") ? shortTitle.Substring(0, shortTitle.Length - 3)
                        : shortTitle.EndsWith("…") ? shortTitle.Substring(0, shortTitle.Length - 1) : "";
            return stem.Length > 0 && fullTitle.Length > stem.Length && fullTitle.StartsWith(stem, StringComparison.Ordinal);
        }

        private static string WhoWhere(string q, List<object> args)
        {
            string cond = "name LIKE ?";
            args.Add("%" + q + "%");
            string mine = "";
            if (!string.IsNullOrEmpty(q) && QQ_UIN_RE.IsMatch(q))
            {
                cond += " OR uin LIKE ?";
                args.Add(q + "%");
                mine = " OR (is_self=1 AND acct LIKE ?)";
                args.Add(q + "%");
            }
            return " OR (is_self=0 AND (chat, sender) IN (SELECT chat, name FROM people WHERE uin IN (SELECT uin FROM people WHERE uin IS NOT NULL AND (" + cond + "))))" + mine;
        }

        public HashSet<string> KnownIds(string chat)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            lock (SyncRoot)
            {
                foreach (var r in Db.QueryArrays("SELECT msg_id FROM messages WHERE chat=?", chat))
                    if (r[0] != null) set.Add(r[0].ToString());
            }
            return set;
        }

        public long InsertMessage(Dictionary<string, object> m)
        {
            string chat = JsonUtil.GetStr(m, "chat");
            string msgId = JsonUtil.GetStr(m, "msg_id");
            string text = JsonUtil.GetStr(m, "text");
            string th = TextHash(text);

            lock (SyncRoot)
            {
                var had = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in Db.QueryArrays("SELECT chat FROM messages WHERE msg_id=? AND text_hash=?", msgId, th))
                    if (r[0] != null) had.Add(r[0].ToString());

                if (had.Count > 0)
                {
                    if (!had.Contains(chat) && chat != "QQ")
                    {
                        foreach (string c in had)
                            if (IsTruncatedTitle(chat, c)) return 0;
                        var truncs = new List<string>();
                        foreach (string c in had)
                            if (IsTruncatedTitle(c, chat)) truncs.Add(c);
                        if (truncs.Count > 0)
                        {
                            for (int i = 0; i < truncs.Count; i++) MergeChats(truncs[i], chat);
                            return 0;
                        }
                        foreach (string c in had)
                        {
                            if (c != "QQ")
                                Db.ExecuteNonQuery("INSERT OR IGNORE INTO rename_hits VALUES (?,?,?)", c, chat, msgId);
                        }
                    }
                    return 0;
                }

                long now = JsonUtil.UnixNow();
                object tagsObj = m.ContainsKey("tags") ? m["tags"] : null;
                string tagsJson = tagsObj is string ? (string)tagsObj : JsonUtil.Serialize(tagsObj ?? new List<string>());
                string imgsJson = m.ContainsKey("imgs") && m["imgs"] != null ? JsonUtil.Serialize(m["imgs"]) : null;
                string rimgsJson = m.ContainsKey("reply_imgs") && m["reply_imgs"] != null ? JsonUtil.Serialize(m["reply_imgs"]) : null;
                string mentionsJson = m.ContainsKey("mentions") && m["mentions"] != null ? JsonUtil.Serialize(m["mentions"]) : null;

                int changed = Db.ExecuteNonQuery(
                    @"INSERT OR IGNORE INTO messages
                      (chat, msg_id, sender, is_self, ts, ts_label, captured_at, kind, text, reply,
                       text_hash, score, rule_cat, is_prompt, judged_by, ai_state,
                       category, title, summary, tags, confidence, imgs, reply_sender, reply_text, reply_imgs, mentions, acct)
                      VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    chat, msgId,
                    m.ContainsKey("sender") ? m["sender"] : null,
                    JsonUtil.GetBool(m, "is_self", false) ? 1 : 0,
                    m.ContainsKey("ts") ? m["ts"] : (object)now,
                    m.ContainsKey("ts_label") ? m["ts_label"] : "",
                    now,
                    JsonUtil.GetStr(m, "kind", "text"),
                    text,
                    JsonUtil.GetStr(m, "reply", ""),
                    th,
                    JsonUtil.GetInt(m, "score", 0),
                    m.ContainsKey("rule_cat") ? m["rule_cat"] : null,
                    m.ContainsKey("is_prompt") ? m["is_prompt"] : null,
                    m.ContainsKey("judged_by") ? m["judged_by"] : null,
                    JsonUtil.GetStr(m, "ai_state", "none"),
                    m.ContainsKey("category") ? m["category"] : null,
                    m.ContainsKey("title") ? m["title"] : null,
                    m.ContainsKey("summary") ? m["summary"] : null,
                    tagsJson,
                    m.ContainsKey("confidence") ? m["confidence"] : null,
                    imgsJson,
                    m.ContainsKey("reply_sender") ? m["reply_sender"] : null,
                    m.ContainsKey("reply_text") ? m["reply_text"] : null,
                    rimgsJson,
                    mentionsJson,
                    m.ContainsKey("acct") ? m["acct"] : null);

                if (changed > 0)
                {
                    MsgCount++;
                    VersionMessages++;
                    int score = JsonUtil.GetInt(m, "score", 0);
                    bool isP = m.ContainsKey("is_prompt") && m["is_prompt"] != null && Convert.ToInt32(m["is_prompt"]) == 1;
                    if (isP || score >= 25) VersionPrompts++;
                    return Db.LastInsertRowId();
                }
                return 0;
            }
        }

        public void Update(long rowId, Dictionary<string, object> fields)
        {
            if (fields == null || fields.Count == 0) return;
            var sets = new List<string>();
            var args = new List<object>();
            foreach (var kv in fields)
            {
                sets.Add(kv.Key + "=?");
                if (kv.Key == "tags" && kv.Value != null && !(kv.Value is string))
                    args.Add(JsonUtil.Serialize(kv.Value));
                else
                    args.Add(kv.Value);
            }
            args.Add(rowId);
            lock (SyncRoot)
            {
                Db.ExecuteNonQuery("UPDATE messages SET " + string.Join(", ", sets.ToArray()) + " WHERE id=?", args.ToArray());
                VersionPrompts++;
                VersionMessages++;
            }
        }

        public List<long> SameHashIds(long rowId)
        {
            var ids = new List<long>();
            lock (SyncRoot)
            {
                foreach (var r in Db.QueryArrays("SELECT id FROM messages WHERE text_hash=(SELECT text_hash FROM messages WHERE id=?)", rowId))
                    if (r[0] != null) ids.Add(Convert.ToInt64(r[0]));
            }
            return ids;
        }

        public Dictionary<string, object> Get(long rowId)
        {
            lock (SyncRoot)
            {
                return Db.QuerySingleRow("SELECT * FROM messages WHERE id=?", rowId);
            }
        }

        public Dictionary<string, object> FindJudgedSameText(string hash, long excludeId)
        {
            lock (SyncRoot)
            {
                return Db.QuerySingleRow(
                    "SELECT * FROM messages WHERE text_hash=? AND id<>? AND judged_by IN ('ai','user') ORDER BY id LIMIT 1",
                    hash, excludeId);
            }
        }

        private Dictionary<string, object> ParseSrc(object val)
        {
            if (val == null) return null;
            var src = val is Dictionary<string, object> ? (Dictionary<string, object>)val : JsonUtil.ParseDict(val.ToString());
            if (src == null) return null;
            var all = new List<string>();
            var md5s = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
            if (md5s != null) foreach (object x in md5s) if (x != null) all.Add(x.ToString().ToLowerInvariant());
            var offs = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
            if (offs != null)
            {
                foreach (object o in offs)
                {
                    var od = o as Dictionary<string, object>;
                    if (od != null)
                    {
                        string m = JsonUtil.GetStr(od, "m").ToLowerInvariant();
                        if (m.Length > 0) all.Add(m);
                    }
                }
            }
            var metaList = new List<string>();
            var plainList = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            lock (SyncRoot)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    string m = all[i];
                    if (!seen.Add(m)) continue;
                    ImgMetaRecord rec;
                    if (ImgMeta.TryGetValue(m, out rec))
                    {
                        if (!string.IsNullOrEmpty(rec.Source)) metaList.Add(m);
                        if (rec.Mix == 1) plainList.Add(m);
                    }
                }
            }
            src["meta"] = metaList;
            src["plain"] = plainList;
            return src;
        }

        public bool SetImgMeta(string md5, string sig, string source, int mix)
        {
            md5 = (md5 ?? "").ToLowerInvariant();
            lock (SyncRoot)
            {
                ImgMetaRecord had;
                bool existed = ImgMeta.TryGetValue(md5, out had);
                Db.ExecuteNonQuery("INSERT OR REPLACE INTO imgmeta (md5, sig, source, mix) VALUES (?,?,?,?)", md5, sig ?? "", source ?? "", mix);
                ImgMeta[md5] = new ImgMetaRecord(sig, source, mix);
                if (!existed) return !string.IsNullOrEmpty(source) || mix != 0;
                return (string.IsNullOrEmpty(had.Source) != string.IsNullOrEmpty(source)) || had.Mix != mix;
            }
        }

        public ImgMetaRecord GetImgMeta(string md5)
        {
            if (string.IsNullOrEmpty(md5)) return new ImgMetaRecord("", "", 0);
            lock (SyncRoot)
            {
                ImgMetaRecord r;
                return ImgMeta.TryGetValue(md5.ToLowerInvariant(), out r) ? r : new ImgMetaRecord("", "", 0);
            }
        }

        public Dictionary<string, object> QueryPrompts(string view, string q, string chat, long since, string sort, int limit, int offset, bool full, long jump, long newer, string pic)
        {
            string vw;
            if (!VIEW_WHERE.TryGetValue(view ?? "yes", out vw)) vw = VIEW_WHERE["yes"];
            var where = new List<string> { vw };
            var args = new List<object>();

            if (!string.IsNullOrEmpty(q))
            {
                var terms = SearchTerms.ParseTerms(q);
                for (int i = 0; i < terms.Count; i++)
                {
                    SearchTerm term = terms[i];
                    if (term.Negated)
                    {
                        where.Add("TERM_MATCH(text, title, summary, tags, sender, note, ?, ?)=0");
                        args.Add(term.Text);
                        args.Add(term.Exact ? 1 : 0);
                    }
                    else
                    {
                        var ua = new List<object>();
                        string uw = term.Exact ? "" : WhoWhere(term.Text, ua);
                        where.Add("(TERM_MATCH(text, title, summary, tags, sender, note, ?, ?)=1" + uw + ")");
                        args.Add(term.Text);
                        args.Add(term.Exact ? 1 : 0);
                        args.AddRange(ua);
                    }
                }
            }
            if (!string.IsNullOrEmpty(chat))
            {
                where.Add("chat=?");
                args.Add(chat);
            }
            if (pic == "preview") where.Add("nai_preview IS NOT NULL AND nai_state='done'");
            else if (pic == "no_preview") where.Add("(nai_preview IS NULL OR nai_state='cleared') AND COALESCE(nai_state,'') NOT IN ('queued','running','error')");
            else if (pic == "failed") where.Add("nai_state='error'");
            else if (pic == "has_src") where.Add("src_state='linked'");
            else if (pic == "no_src") where.Add("COALESCE(src_state,'')<>'linked'");

            if (since > 0)
            {
                where.Add(view == "queue" ? "nai_manual_at>=?" : "COALESCE(ts, captured_at)>=?");
                args.Add(since);
            }

            string having = view == "fav" ? " HAVING MAX(fav)=1" : "";
            string cte = "WITH g AS (SELECT text_hash, MIN(id) AS keep_id, COUNT(*) AS cnt, COUNT(DISTINCT chat) AS nchat, " +
                         "MAX(fav) AS anyfav, MAX(COALESCE(ts, captured_at)) AS last_t, MAX(fav_at) AS fav_at, MAX(nai_manual_at) AS manual_t " +
                         "FROM messages WHERE " + string.Join(" AND ", where.ToArray()) + " GROUP BY text_hash" + having + ")";

            string desc = sort == "old" ? "ASC" : "DESC";
            string key = view == "fav" ? "COALESCE(g.fav_at, g.last_t)" : view == "queue" ? "g.manual_t" : "g.last_t";
            string order = key + " " + desc + ", m.id " + desc;
            limit = Math.Max(1, limit);
            offset = Math.Max(0, offset);

            var res = new Dictionary<string, object>();
            List<Dictionary<string, object>> rows;
            long total;

            lock (SyncRoot)
            {
                total = Db.QueryLong(cte + " SELECT COUNT(*) FROM g", args.ToArray());
                if (jump > 0 && total > 0)
                {
                    long day0 = jump, day1 = jump + 86400;
                    string cond = sort == "old" ? (key + " < ?") : (key + " >= ?");
                    long val = sort == "old" ? day0 : day1;
                    var jArgs = new List<object>(args); jArgs.Add(val);
                    long pos = Math.Min(Db.QueryLong(cte + " SELECT COUNT(*) FROM g WHERE " + cond, jArgs.ToArray()), total - 1);
                    offset = (int)(pos / limit * limit);
                    var hArgs = new List<object>(args); hArgs.Add(pos);
                    object hit = Db.QueryScalar(cte + " SELECT m.id FROM g JOIN messages m ON m.id=g.keep_id ORDER BY " + order + " LIMIT 1 OFFSET ?", hArgs.ToArray());
                    res["jump_id"] = hit;
                }
                if (newer > 0)
                {
                    var nArgs = new List<object>(args); nArgs.Add(newer);
                    var nRows = Db.QueryArrays(
                        cte + " SELECT id, pos FROM (SELECT m.id AS id, m.is_prompt AS isp, ROW_NUMBER() OVER (ORDER BY " + order + ") - 1 AS pos FROM g JOIN messages m ON m.id=g.keep_id) WHERE id>? AND isp=1 ORDER BY pos LIMIT 5000",
                        nArgs.ToArray());
                    var newerList = new List<object[]>(nRows.Count);
                    for (int i = 0; i < nRows.Count; i++) newerList.Add(nRows[i]);
                    res["newer"] = newerList;
                }

                var qArgs = new List<object>(args);
                qArgs.Add(limit);
                qArgs.Add(offset);
                string sel = cte + " SELECT " + LIST_COLS + (full ? ", m.text" : "") +
                             ", g.cnt AS dup_count, g.nchat AS dup_chats, g.anyfav AS fav, g.last_t, g.fav_at, g.manual_t " +
                             "FROM g JOIN messages m ON m.id=g.keep_id ORDER BY " + order + " LIMIT ? OFFSET ?";
                rows = Db.QueryRows(sel, qArgs.ToArray());
            }

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                r["tags"] = JsonUtil.ParseStringList(JsonUtil.GetStr(r, "tags"));
                r["src"] = ParseSrc(r.ContainsKey("src") ? r["src"] : null);
                r["nai_preview"] = r.ContainsKey("nai_preview") && r["nai_preview"] != null ? JsonUtil.ParseDict(r["nai_preview"].ToString()) : null;
            }
            res["total"] = total;
            res["rows"] = rows;
            res["offset"] = offset;
            return res;
        }

        public Dictionary<string, object> QueryMessages(string q, string chat, int limit, int offset)
        {
            var where = new List<string> { "kind<>'deleted'" };
            var args = new List<object>();
            if (!string.IsNullOrEmpty(q))
            {
                var ua = new List<object>();
                string uw = WhoWhere(q, ua);
                where.Add("(text LIKE ? OR sender LIKE ?" + uw + ")");
                args.Add("%" + q + "%");
                args.Add("%" + q + "%");
                args.AddRange(ua);
            }
            if (!string.IsNullOrEmpty(chat))
            {
                where.Add("chat=?");
                args.Add(chat);
            }
            string w = " WHERE " + string.Join(" AND ", where.ToArray());
            long total;
            List<Dictionary<string, object>> rows;
            lock (SyncRoot)
            {
                total = Db.QueryLong("SELECT COUNT(*) FROM messages m" + w, args.ToArray());
                var qArgs = new List<object>(args); qArgs.Add(limit); qArgs.Add(offset);
                rows = Db.QueryRows("SELECT " + LIST_COLS + ", 1 AS dup_count, 1 AS dup_chats, m.fav AS fav FROM messages m" + w + " ORDER BY m.id DESC LIMIT ? OFFSET ?", qArgs.ToArray());
            }
            for (int i = 0; i < rows.Count; i++)
                rows[i]["tags"] = JsonUtil.ParseStringList(JsonUtil.GetStr(rows[i], "tags"));
            return new Dictionary<string, object> { { "total", total }, { "rows", rows } };
        }

        public List<Dictionary<string, object>> ListPrompts(string q, string chat, bool fav, string show, int limit)
        {
            var where = new List<string>();
            var args = new List<object>();
            if (show == "yes") where.Add("is_prompt=1");
            else if (show == "maybe") where.Add("kind='text' AND (is_prompt IS NULL OR (is_prompt=0 AND judged_by='rule' AND score>=25))");
            else if (show == "no") where.Add("is_prompt=0 AND judged_by IN ('ai','user')");
            if (!string.IsNullOrEmpty(q))
            {
                var ua = new List<object>();
                string uw = WhoWhere(q, ua);
                where.Add("(text LIKE ? OR title LIKE ? OR summary LIKE ? OR tags LIKE ? OR sender LIKE ?" + uw + ")");
                for (int i = 0; i < 5; i++) args.Add("%" + q + "%");
                args.AddRange(ua);
            }
            if (!string.IsNullOrEmpty(chat)) { where.Add("chat=?"); args.Add(chat); }
            if (fav) where.Add("fav=1");
            string sql = "SELECT * FROM messages" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where.ToArray()) : "") +
                         " ORDER BY COALESCE(ts, captured_at) DESC, id DESC LIMIT ?";
            args.Add(limit);

            List<Dictionary<string, object>> rows;
            lock (SyncRoot) { rows = Db.QueryRows(sql, args.ToArray()); }
            var merged = new List<Dictionary<string, object>>();
            var byHash = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                r["tags"] = JsonUtil.ParseStringList(JsonUtil.GetStr(r, "tags"));
                string h = JsonUtil.GetStr(r, "text_hash");
                Dictionary<string, object> first;
                if (show == "yes" && byHash.TryGetValue(h, out first))
                {
                    first["dup_count"] = JsonUtil.GetInt(first, "dup_count", 1) + 1;
                    var dc = (List<string>)first["dup_chats"];
                    string c = JsonUtil.GetStr(r, "chat");
                    if (!dc.Contains(c)) dc.Add(c);
                    if (JsonUtil.GetInt(r, "fav", 0) != 0) first["fav"] = 1;
                    continue;
                }
                r["dup_count"] = 1;
                r["dup_chats"] = new List<string> { JsonUtil.GetStr(r, "chat") };
                byHash[h] = r;
                merged.Add(r);
            }
            return merged;
        }

        public List<Dictionary<string, object>> RecentMessages(int limit, string chat)
        {
            List<Dictionary<string, object>> rows;
            lock (SyncRoot)
            {
                if (!string.IsNullOrEmpty(chat))
                    rows = Db.QueryRows("SELECT * FROM messages WHERE chat=? ORDER BY id DESC LIMIT ?", chat, limit);
                else
                    rows = Db.QueryRows("SELECT * FROM messages ORDER BY id DESC LIMIT ?", limit);
            }
            for (int i = 0; i < rows.Count; i++)
                rows[i]["tags"] = JsonUtil.ParseStringList(JsonUtil.GetStr(rows[i], "tags"));
            return rows;
        }

        public Dictionary<string, object> Detail(long rowId)
        {
            lock (SyncRoot)
            {
                var d = Db.QuerySingleRow("SELECT * FROM messages WHERE id=?", rowId);
                if (d == null || JsonUtil.GetStr(d, "kind") == "deleted") return null;
                d["tags"] = JsonUtil.ParseStringList(JsonUtil.GetStr(d, "tags"));
                d["src"] = ParseSrc(d.ContainsKey("src") ? d["src"] : null);
                d["nai_preview"] = d.ContainsKey("nai_preview") && d["nai_preview"] != null ? JsonUtil.ParseDict(d["nai_preview"].ToString()) : null;

                string th = JsonUtil.GetStr(d, "text_hash");
                var dups = Db.QueryRows("SELECT id, chat, sender, ts, captured_at, fav FROM messages WHERE text_hash=? ORDER BY id", th);
                d["dups"] = dups;
                bool anyFav = false;
                for (int i = 0; i < dups.Count; i++) if (JsonUtil.GetInt(dups[i], "fav", 0) != 0) anyFav = true;
                d["fav"] = anyFav ? 1 : 0;

                string chat = JsonUtil.GetStr(d, "chat");
                string sender = JsonUtil.GetStr(d, "sender");
                bool isSelf = JsonUtil.GetInt(d, "is_self", 0) != 0;
                string uin = isSelf ? JsonUtil.GetStr(d, "acct", null)
                    : Db.QueryString("SELECT uin FROM people WHERE chat=? AND name=?", chat, sender);
                d["uin"] = string.IsNullOrEmpty(uin) ? null : uin;
                var aka = new List<string>();
                if (!isSelf && !string.IsNullOrEmpty(uin))
                {
                    foreach (var x in Db.QueryArrays("SELECT DISTINCT name FROM people WHERE uin=? AND name<>? ORDER BY at DESC LIMIT 5", uin, sender))
                        if (x[0] != null) aka.Add(x[0].ToString());
                }
                d["aka"] = aka;

                const string cols = "id, sender, is_self, kind, substr(text,1,300) AS text, ts, captured_at, is_prompt";
                var before = Db.QueryRows("SELECT " + cols + " FROM messages WHERE chat=? AND id<? AND kind<>'deleted' ORDER BY id DESC LIMIT 4", chat, rowId);
                before.Reverse();
                var after = Db.QueryRows("SELECT " + cols + " FROM messages WHERE chat=? AND id>? AND kind<>'deleted' ORDER BY id LIMIT 4", chat, rowId);
                var ctx = new List<Dictionary<string, object>>(before.Count + 1 + after.Count);
                ctx.AddRange(before);
                ctx.Add(new Dictionary<string, object> { { "id", rowId }, { "self_row", true } });
                ctx.AddRange(after);
                d["context"] = ctx;
                return d;
            }
        }

        public Dictionary<string, object> Counts()
        {
            var res = new Dictionary<string, object>();
            lock (SyncRoot)
            {
                foreach (var kv in VIEW_WHERE)
                {
                    string having = kv.Key == "fav" ? " HAVING MAX(fav)=1" : "";
                    res[kv.Key] = Db.QueryLong("SELECT COUNT(*) FROM (SELECT 1 FROM messages WHERE " + kv.Value + " GROUP BY text_hash" + having + ")");
                }
                res["queue_active"] = Db.QueryLong("SELECT COUNT(*) FROM (SELECT 1 FROM messages WHERE is_prompt=1 AND nai_manual_at IS NOT NULL AND nai_state IN ('queued','running') GROUP BY text_hash)");
                res["messages"] = MsgCount;
            }
            return res;
        }

        public Dictionary<string, object> Stats()
        {
            lock (SyncRoot)
            {
                return new Dictionary<string, object>
                {
                    { "messages", MsgCount },
                    { "prompts", Db.QueryLong("SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1") },
                    { "today", Db.QueryLong("SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1 AND COALESCE(ts,captured_at) >= ?", JsonUtil.LocalDayStartUnix(0)) },
                    { "fav", Db.QueryLong("SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1 AND fav=1") },
                    { "ai_pending", Db.QueryLong("SELECT COUNT(*) FROM messages WHERE ai_state='pending'") }
                };
            }
        }

        public List<Dictionary<string, object>> ChatsWithPrompts()
        {
            var list = new List<Dictionary<string, object>>();
            lock (SyncRoot)
            {
                foreach (var r in Db.QueryArrays("SELECT chat, COUNT(DISTINCT text_hash) c FROM messages WHERE is_prompt=1 GROUP BY chat ORDER BY c DESC"))
                {
                    list.Add(new Dictionary<string, object> { { "chat", r[0] == null ? "" : r[0].ToString() }, { "count", r[1] } });
                }
            }
            return list;
        }

        public int Tombstone(List<long> ids)
        {
            if (ids == null || ids.Count == 0) return 0;
            var marks = new string[ids.Count];
            var args = new object[ids.Count];
            for (int i = 0; i < ids.Count; i++) { marks[i] = "?"; args[i] = ids[i]; }
            lock (SyncRoot)
            {
                int n = Db.ExecuteNonQuery(
                    "UPDATE messages SET kind='deleted', text='', reply='', title=NULL, summary=NULL, tags='[]', note=NULL, " +
                    "is_prompt=0, judged_by='user', ai_state='none', fav=0, nai_state=NULL, nai_manual_at=NULL WHERE id IN (" + string.Join(",", marks) + ")",
                    args);
                VersionPrompts++;
                VersionMessages++;
                return n;
            }
        }

        public List<long> ExcludedIds()
        {
            var ids = new List<long>();
            lock (SyncRoot)
            {
                foreach (var r in Db.QueryArrays("SELECT id FROM messages WHERE " + VIEW_WHERE["no"]))
                    if (r[0] != null) ids.Add(Convert.ToInt64(r[0]));
            }
            return ids;
        }

        public int PurgeChatter(int days)
        {
            long cutoff = JsonUtil.UnixNow() - (long)days * 86400;
            lock (SyncRoot)
            {
                int n = Db.ExecuteNonQuery(
                    "DELETE FROM messages WHERE COALESCE(is_prompt,0)<>1 AND fav=0 AND COALESCE(judged_by,'')<>'user' AND ai_state<>'pending' AND captured_at<?",
                    cutoff);
                MsgCount = Db.QueryLong("SELECT COUNT(*) FROM messages");
                Db.ExecScript("PRAGMA wal_checkpoint(TRUNCATE); VACUUM;");
                VersionMessages++;
                return n;
            }
        }

        public string Backup(string why)
        {
            string dir = AppPaths.BackupsDir(Path.GetDirectoryName(DbPath));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, string.Format("{0}-{1:yyyyMMdd-HHmmss}.db", why, DateTime.Now));
            lock (SyncRoot)
            {
                Db.BackupTo(file);
            }
            try
            {
                var files = new List<string>(Directory.GetFiles(dir, why + "-*.db"));
                files.Sort(StringComparer.OrdinalIgnoreCase);
                files.Reverse();
                for (int i = 3; i < files.Count; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
            }
            catch { }
            return file;
        }

        public void AutoMergeTruncatedChats()
        {
            lock (SyncRoot)
            {
                var rows = Db.QueryArrays("SELECT DISTINCT old, new FROM rename_hits WHERE old LIKE '%…' OR old LIKE '%...' OR new LIKE '%…' OR new LIKE '%...'");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in rows)
                {
                    string o = r[0] == null ? "" : r[0].ToString();
                    string n = r[1] == null ? "" : r[1].ToString();
                    string sh, fu;
                    if (IsTruncatedTitle(o, n)) { sh = o; fu = n; }
                    else if (IsTruncatedTitle(n, o)) { sh = n; fu = o; }
                    else continue;
                    if (!seen.Add(sh + "\0" + fu)) continue;
                    if (Db.QueryScalar("SELECT 1 FROM messages WHERE chat=? LIMIT 1", sh) != null ||
                        Db.QueryScalar("SELECT 1 FROM people WHERE chat=? LIMIT 1", sh) != null)
                    {
                        MergeChats(sh, fu);
                    }
                    Db.ExecuteNonQuery("DELETE FROM rename_hits WHERE (old=? AND new=?) OR (old=? AND new=?)", sh, fu, fu, sh);
                    Db.ExecuteNonQuery("DELETE FROM rename_no WHERE (old=? AND new=?) OR (old=? AND new=?)", sh, fu, fu, sh);
                }
            }
        }

        public List<Dictionary<string, object>> RenameSuggestions(HashSet<string> reading)
        {
            AutoMergeTruncatedChats();
            var list = new List<Dictionary<string, object>>();
            lock (SyncRoot)
            {
                var rows = Db.QueryArrays(
                    "SELECT old, new, COUNT(*) FROM rename_hits h WHERE NOT EXISTS (SELECT 1 FROM rename_no n WHERE n.old=h.old AND n.new=h.new) GROUP BY old, new HAVING COUNT(*)>=3");
                foreach (var r in rows)
                {
                    string o = r[0] == null ? "" : r[0].ToString();
                    string n = r[1] == null ? "" : r[1].ToString();
                    if (reading != null && reading.Contains(o)) continue;
                    long oc = Db.QueryLong("SELECT COUNT(*) FROM messages WHERE chat=? AND kind<>'deleted'", o);
                    if (oc <= 0) continue;
                    long nc = Db.QueryLong("SELECT COUNT(*) FROM messages WHERE chat=? AND kind<>'deleted'", n);
                    list.Add(new Dictionary<string, object>
                    {
                        { "old", o }, { "new", n }, { "same", r[2] }, { "old_count", oc }, { "new_count", nc }
                    });
                }
            }
            return list;
        }

        public void RenameIgnore(string oldChat, string newChat)
        {
            lock (SyncRoot)
            {
                Db.ExecuteNonQuery("INSERT OR REPLACE INTO rename_no VALUES (?,?,?)", oldChat, newChat, JsonUtil.UnixNow());
            }
        }

        public Tuple<int, int> MergeChats(string oldChat, string newChat)
        {
            if (File.Exists(DbPath)) Backup("合并群名前");
            string[] judged = new string[] { "is_prompt", "judged_by", "ai_state", "category", "title", "summary", "tags", "confidence", "images_local" };
            lock (SyncRoot)
            {
                Db.Begin();
                try
                {
                    var pairs = Db.QueryArrays("SELECT a.id, b.id FROM messages a JOIN messages b ON a.msg_id=b.msg_id WHERE a.chat=? AND b.chat=?", oldChat, newChat);
                    foreach (var p in pairs)
                    {
                        long ia = Convert.ToInt64(p[0]), ib = Convert.ToInt64(p[1]);
                        var a = Db.QuerySingleRow("SELECT * FROM messages WHERE id=?", ia);
                        var b = Db.QuerySingleRow("SELECT * FROM messages WHERE id=?", ib);
                        var up = new Dictionary<string, object>();
                        if (a != null && b != null && JsonUtil.GetStr(a, "kind") != "deleted" && JsonUtil.GetStr(b, "kind") != "deleted")
                        {
                            if (JsonUtil.GetInt(a, "fav", 0) != 0 && JsonUtil.GetInt(b, "fav", 0) == 0)
                            {
                                up["fav"] = 1;
                                up["fav_at"] = a["fav_at"];
                            }
                            if (!string.IsNullOrEmpty(JsonUtil.GetStr(a, "note")) && string.IsNullOrEmpty(JsonUtil.GetStr(b, "note")))
                                up["note"] = a["note"];
                            if (a["nai_preview"] != null && b["nai_preview"] == null)
                            {
                                up["nai_preview"] = a["nai_preview"];
                                up["nai_state"] = a["nai_state"];
                            }
                            if (a["src"] != null && b["src"] == null)
                            {
                                up["src"] = a["src"];
                                up["src_state"] = a["src_state"];
                            }
                            if (JsonUtil.GetDouble(a, "nai_manual_at", 0) > JsonUtil.GetDouble(b, "nai_manual_at", 0))
                            {
                                up["nai_manual_at"] = a["nai_manual_at"];
                                up["nai_state"] = a["nai_state"];
                            }
                            if (JsonUtil.GetInt(a, "is_prompt", 0) == 1 && JsonUtil.GetInt(b, "is_prompt", 0) != 1 && JsonUtil.GetStr(b, "judged_by") != "user")
                            {
                                for (int j = 0; j < judged.Length; j++) up[judged[j]] = a[judged[j]];
                            }
                        }
                        if (up.Count > 0)
                        {
                            var sets = new List<string>();
                            var args = new List<object>();
                            foreach (var kv in up) { sets.Add(kv.Key + "=?"); args.Add(kv.Value); }
                            args.Add(ib);
                            Db.ExecuteNonQuery("UPDATE messages SET " + string.Join(",", sets.ToArray()) + " WHERE id=?", args.ToArray());
                        }
                        Db.ExecuteNonQuery("DELETE FROM messages WHERE id=?", ia);
                    }
                    int moved = Db.ExecuteNonQuery("UPDATE messages SET chat=? WHERE chat=?", newChat, oldChat);
                    Db.ExecuteNonQuery("UPDATE OR IGNORE rename_hits SET new=? WHERE new=?", newChat, oldChat);
                    Db.ExecuteNonQuery("UPDATE OR IGNORE rename_hits SET old=? WHERE old=?", newChat, oldChat);
                    Db.ExecuteNonQuery("DELETE FROM rename_hits WHERE old=new OR old=? OR new=?", oldChat, oldChat);
                    Db.ExecuteNonQuery("DELETE FROM people WHERE chat=? AND uin IS NULL AND name IN (SELECT name FROM people WHERE chat=? AND uin IS NOT NULL)", newChat, oldChat);
                    Db.ExecuteNonQuery("UPDATE OR IGNORE people SET chat=? WHERE chat=?", newChat, oldChat);
                    Db.ExecuteNonQuery("DELETE FROM people WHERE chat=?", oldChat);
                    Db.Commit();
                    MsgCount = Db.QueryLong("SELECT COUNT(*) FROM messages");
                    VersionPrompts++;
                    VersionMessages++;
                    return Tuple.Create(moved, pairs.Count);
                }
                catch
                {
                    Db.Rollback();
                    throw;
                }
            }
        }

        public long DbSize()
        {
            long size = 0;
            string[] sufs = new string[] { "", "-wal" };
            for (int i = 0; i < sufs.Length; i++)
            {
                try
                {
                    string p = DbPath + sufs[i];
                    if (File.Exists(p)) size += new FileInfo(p).Length;
                }
                catch { }
            }
            return size;
        }

        public long AiPendingCount() { lock (SyncRoot) { return Db.QueryLong("SELECT COUNT(*) FROM messages WHERE ai_state='pending'"); } }
        public object AiPendingOldest() { lock (SyncRoot) { return Db.QueryScalar("SELECT MIN(captured_at) FROM messages WHERE ai_state='pending'"); } }
        public long AiTodayCount() { lock (SyncRoot) { return Db.QueryLong("SELECT COUNT(*) FROM ai_calls WHERE ts>=? AND kind IN ('judge','vision','edit')", JsonUtil.LocalDayStartUnix(0)); } }
        public long NaiAutoTodayCount() { lock (SyncRoot) { return Db.QueryLong("SELECT COUNT(*) FROM nai_calls WHERE ts>=? AND auto=1 AND ok=1", JsonUtil.LocalDayStartUnix(0)); } }

        private static Tuple<string, long, long>[] StatPeriods()
        {
            return new Tuple<string, long, long>[]
            {
                Tuple.Create("today", JsonUtil.LocalDayStartUnix(0), JsonUtil.LocalDayStartUnix(1)),
                Tuple.Create("yesterday", JsonUtil.LocalDayStartUnix(-1), JsonUtil.LocalDayStartUnix(0)),
                Tuple.Create("all", 0L, 1L << 40)
            };
        }

        public Dictionary<string, object> AiUsage()
        {
            long now = JsonUtil.UnixNow();
            long today = JsonUtil.LocalDayStartUnix(0);
            const string agg = @"COUNT(*) AS calls, COALESCE(SUM(ok),0) AS ok,
                COALESCE(SUM(CASE WHEN ok=1 AND kind IN ('judge','test') THEN n ELSE 0 END),0) AS msgs,
                SUM(in_tok) AS in_tok, SUM(cached) AS cached, SUM(out_tok) AS out_tok, SUM(reasoning) AS reasoning,
                SUM(cost) AS cost, AVG(CASE WHEN ok=1 THEN secs END) AS secs,
                SUM(CASE WHEN in_tok IS NOT NULL THEN 1 ELSE 0 END) AS with_tok,
                COALESCE(SUM(CASE WHEN ok=1 AND in_tok IS NOT NULL AND kind IN ('judge','test') THEN n ELSE 0 END),0) AS msgs_tok";
            lock (SyncRoot)
            {
                var periods = new Dictionary<string, object>();
                foreach (var p in StatPeriods())
                    periods[p.Item1] = Db.QuerySingleRow("SELECT " + agg + " FROM ai_calls WHERE ts>=? AND ts<?", p.Item2, p.Item3);
                var byModel = Db.QueryRows("SELECT backend, model, GROUP_CONCAT(DISTINCT NULLIF(effort,'')) AS effort, " + agg + " FROM ai_calls WHERE ts>=? AND backend<>'' GROUP BY backend, model ORDER BY MAX(ts) DESC", now - 30 * 86400);
                var byDay = Db.QueryRows("SELECT date(ts,'unixepoch','localtime') AS day, " + agg + " FROM ai_calls WHERE ts>=? GROUP BY day ORDER BY day DESC", today - 13 * 86400);
                var recent = Db.QueryRows("SELECT * FROM ai_calls ORDER BY ts DESC, id DESC LIMIT 40");
                object firstTok = Db.QueryScalar("SELECT MIN(ts) FROM ai_calls WHERE in_tok IS NOT NULL");
                long fromLog = Db.QueryLong("SELECT COUNT(*) FROM ai_calls WHERE source='log'");
                object first = Db.QueryScalar("SELECT MIN(ts) FROM ai_calls");
                return new Dictionary<string, object>
                {
                    { "periods", periods }, { "by_model", byModel }, { "by_day", byDay }, { "recent", recent },
                    { "first_token_ts", firstTok }, { "from_log", fromLog }, { "first_at", first }
                };
            }
        }

        public Dictionary<string, object> NaiUsage()
        {
            long now = JsonUtil.UnixNow();
            long today = JsonUtil.LocalDayStartUnix(0);
            const string agg = @"COUNT(*) AS calls, COALESCE(SUM(ok),0) AS ok,
                COALESCE(SUM(CASE WHEN ok=1 AND auto=1 THEN 1 ELSE 0 END),0) AS auto_ok,
                COALESCE(SUM(CASE WHEN ok=1 AND auto=0 THEN 1 ELSE 0 END),0) AS manual_ok,
                AVG(CASE WHEN ok=1 THEN secs END) AS secs,
                SUM(CASE WHEN anlas_before IS NOT NULL AND anlas_after IS NOT NULL AND anlas_after<anlas_before THEN anlas_before-anlas_after ELSE 0 END) AS anlas_drop,
                SUM(CASE WHEN anlas_before IS NOT NULL AND anlas_after IS NOT NULL THEN 1 ELSE 0 END) AS checked";
            lock (SyncRoot)
            {
                var periods = new Dictionary<string, object>();
                foreach (var p in StatPeriods())
                    periods[p.Item1] = Db.QuerySingleRow("SELECT " + agg + " FROM nai_calls WHERE ts>=? AND ts<?", p.Item2, p.Item3);
                var byModel = Db.QueryRows("SELECT provider, model, " + agg + " FROM nai_calls WHERE ts>=? AND provider<>'' GROUP BY provider, model ORDER BY MAX(ts) DESC", now - 30 * 86400);
                var byDay = Db.QueryRows("SELECT date(ts,'unixepoch','localtime') AS day, " + agg + " FROM nai_calls WHERE ts>=? GROUP BY day ORDER BY day DESC", today - 13 * 86400);
                var recent = Db.QueryRows("SELECT * FROM nai_calls ORDER BY ts DESC, id DESC LIMIT 40");
                long fromLog = Db.QueryLong("SELECT COUNT(*) FROM nai_calls WHERE source='log'");
                object first = Db.QueryScalar("SELECT MIN(ts) FROM nai_calls");
                return new Dictionary<string, object>
                {
                    { "periods", periods }, { "by_model", byModel }, { "by_day", byDay }, { "recent", recent },
                    { "from_log", fromLog }, { "first_at", first }
                };
            }
        }

        public Dictionary<string, object> CollectStats()
        {
            long today = JsonUtil.LocalDayStartUnix(0);
            const string t = "COALESCE(ts, captured_at)";
            const string agg = @"SUM(CASE WHEN kind<>'deleted' THEN 1 ELSE 0 END) AS msgs,
                COUNT(DISTINCT CASE WHEN is_prompt=1 THEN text_hash END) AS prompts,
                SUM(CASE WHEN is_prompt=1 THEN 1 ELSE 0 END) AS prompt_msgs,
                COUNT(DISTINCT CASE WHEN is_prompt=1 AND src_state='linked' THEN text_hash END) AS linked,
                COUNT(DISTINCT CASE WHEN is_prompt=1 AND fav=1 THEN text_hash END) AS fav,
                COUNT(DISTINCT CASE WHEN is_prompt=1 THEN chat END) AS chats";
            lock (SyncRoot)
            {
                var periods = new Dictionary<string, object>();
                foreach (var p in StatPeriods())
                    periods[p.Item1] = Db.QuerySingleRow("SELECT " + agg + " FROM messages WHERE " + t + ">=? AND " + t + "<?", p.Item2, p.Item3);
                var byDay = Db.QueryRows("SELECT date(" + t + ",'unixepoch','localtime') AS day, " + agg + " FROM messages WHERE " + t + ">=? GROUP BY day ORDER BY day DESC", today - 13 * 86400);
                var byChat = Db.QueryRows("SELECT chat, COUNT(DISTINCT CASE WHEN is_prompt=1 THEN text_hash END) AS prompts, SUM(CASE WHEN kind<>'deleted' THEN 1 ELSE 0 END) AS msgs FROM messages GROUP BY chat ORDER BY prompts DESC, msgs DESC");
                var bySender = Db.QueryRows("SELECT sender, COUNT(DISTINCT text_hash) AS prompts, COUNT(DISTINCT chat) AS chats FROM messages WHERE is_prompt=1 AND COALESCE(sender,'')<>'' AND is_self=0 GROUP BY sender ORDER BY prompts DESC LIMIT 6");
                object first = Db.QueryScalar("SELECT MIN(captured_at) FROM messages");
                return new Dictionary<string, object>
                {
                    { "periods", periods }, { "by_day", byDay }, { "by_chat", byChat }, { "by_sender", bySender }, { "first_at", first }
                };
            }
        }

        public bool PutImageBack(long rowId, string md5)
        {
            if (rowId <= 0 || string.IsNullOrEmpty(md5)) return false;
            md5 = md5.ToLowerInvariant();
            lock (SyncRoot)
            {
                var row = Db.QuerySingleRow("SELECT src FROM messages WHERE id=?", rowId);
                if (row == null || row["src"] == null) return false;
                var src = JsonUtil.ParseDict(row["src"].ToString());
                if (src == null) return false;
                var offs = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
                if (offs == null) return false;
                var keepOff = new List<object>();
                bool moved = false;
                for (int i = 0; i < offs.Count; i++)
                {
                    var od = offs[i] as Dictionary<string, object>;
                    if (od != null && JsonUtil.GetStr(od, "m").ToLowerInvariant() == md5)
                    {
                        moved = true;
                        continue;
                    }
                    keepOff.Add(offs[i]);
                }
                if (!moved) return false;
                var md5s = new List<string>();
                var cur = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
                if (cur != null) foreach (object x in cur) if (x != null) md5s.Add(x.ToString().ToLowerInvariant());
                if (!md5s.Contains(md5)) md5s.Add(md5);
                src["md5s"] = md5s;
                if (keepOff.Count > 0) src["off"] = keepOff;
                else src.Remove("off");
                src.Remove("meta");
                src.Remove("plain");
                string json = JsonUtil.Serialize(src);
                var ids = SameHashIds(rowId);
                for (int i = 0; i < ids.Count; i++)
                    Update(ids[i], new Dictionary<string, object> { { "src", json }, { "src_state", "linked" } });
                return true;
            }
        }

        public Dictionary<string, object> DeletePreview(long rid, string fname, ImageService imgSvc)
        {
            lock (SyncRoot)
            {
                var row = Db.QuerySingleRow("SELECT nai_preview, nai_state FROM messages WHERE id=?", rid);
                if (row == null) return new Dictionary<string, object> { { "ok", false }, { "message", "找不到这条" } };
                string st = JsonUtil.GetStr(row, "nai_state");
                if (st == "queued" || st == "running")
                    return new Dictionary<string, object> { { "ok", false }, { "message", "这条正在生成，等生成完再删" } };
                var items = ImageService.PreviewItems(row["nai_preview"] == null ? null : JsonUtil.ParseDict(row["nai_preview"].ToString()));
                var keep = new List<Dictionary<string, object>>();
                for (int i = 0; i < items.Count; i++)
                    if (JsonUtil.GetStr(items[i], "file") != fname) keep.Add(items[i]);
                if (keep.Count == items.Count)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "没有这张图" } };

                bool hasManual = false;
                for (int i = 0; i < keep.Count; i++) if (!JsonUtil.GetBool(keep[i], "auto", false)) hasManual = true;
                var ids = SameHashIds(rid);
                for (int i = 0; i < ids.Count; i++)
                {
                    var up = new Dictionary<string, object>();
                    up["nai_preview"] = keep.Count > 0 ? JsonUtil.Serialize(ImageService.PackPreviews(keep, null)) : null;
                    up["nai_state"] = keep.Count > 0 ? "done" : "cleared";
                    if (!hasManual) up["nai_manual_at"] = null;
                    Update(ids[i], up);
                }
                string p = imgSvc.PreviewPathOf(fname);
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                {
                    try { File.Delete(p); } catch { }
                }
                return new Dictionary<string, object> { { "ok", true }, { "left", keep.Count } };
            }
        }

        public void Dispose()
        {
            Db.Dispose();
        }
    }
}
