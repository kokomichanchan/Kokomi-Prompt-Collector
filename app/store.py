"""SQLite 存储：所有采集到的消息 + 提示词判定结果都放在一张表里。"""
import hashlib
import json
import os
import re
import sqlite3
import threading
import time

SCHEMA = """
CREATE TABLE IF NOT EXISTS messages (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    chat         TEXT NOT NULL,
    msg_id       TEXT NOT NULL,
    sender       TEXT,
    is_self      INTEGER DEFAULT 0,
    ts           INTEGER,            -- 消息时间（unix 秒）
    ts_label     TEXT,               -- QQ 界面上显示的时间文字
    captured_at  INTEGER,
    kind         TEXT,               -- text/image/file/forward/card/system/other
    text         TEXT,
    reply        TEXT,
    text_hash    TEXT,
    score        INTEGER DEFAULT 0,  -- 规则打分 0-100
    rule_cat     TEXT,
    is_prompt    INTEGER,            -- NULL 未定 / 0 否 / 1 是
    judged_by    TEXT,               -- rule / ai / user
    ai_state     TEXT DEFAULT 'none',-- none / pending / done / error
    ai_tries     INTEGER DEFAULT 0,
    category     TEXT,
    title        TEXT,
    summary      TEXT,
    tags         TEXT,               -- JSON 数组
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
-- 每次调用 AI（判断提示词、设置里的测试）记一笔：用了哪个、几条、多久、token、成功没有
CREATE TABLE IF NOT EXISTS ai_calls (
    id INTEGER PRIMARY KEY, ts INTEGER, kind TEXT, backend TEXT, model TEXT, effort TEXT,
    n INTEGER, ok INTEGER, error TEXT, secs REAL,
    in_tok INTEGER, cached INTEGER, out_tok INTEGER, reasoning INTEGER, cost REAL,
    source TEXT DEFAULT 'live'      -- live = 当时记的；log = 从运行日志里补的（没有 token）
);
CREATE INDEX IF NOT EXISTS idx_ai_calls_ts ON ai_calls(ts);
CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT);
-- 疑似群改名：在新群名下读到了旧群名下存过的同一条消息（每条记一笔）；用户说“不是同一个群”的记在 rename_no
CREATE TABLE IF NOT EXISTS rename_hits (old TEXT, new TEXT, msg_id TEXT, PRIMARY KEY (old, new, msg_id));
CREATE TABLE IF NOT EXISTS rename_no (old TEXT, new TEXT, at INTEGER, PRIMARY KEY (old, new));
-- 群友的 QQ 号：同一个群里的同一个名字查到一次就记住（见 whois.py）；没读到的 uin 是空，tries 记试过几次
CREATE TABLE IF NOT EXISTS people (chat TEXT, name TEXT, uin TEXT, tries INTEGER DEFAULT 0, at INTEGER, PRIMARY KEY (chat, name));
CREATE INDEX IF NOT EXISTS idx_people_uin ON people(uin);
-- 存下来的群友图片里有没有生图元数据：source 是哪家写的（空 = 没有）；sig 变了（换成原图、读法更新）就重新看
CREATE TABLE IF NOT EXISTS imgmeta (md5 TEXT PRIMARY KEY, sig TEXT, source TEXT);
-- 每次生成预览图（NovelAI / Takoma）记一笔：哪个服务、模型、尺寸、步数、手动还是自动、成功没有、Anlas 前后
CREATE TABLE IF NOT EXISTS nai_calls (
    id INTEGER PRIMARY KEY, ts INTEGER, provider TEXT, model TEXT, asked_model TEXT,
    width INTEGER, height INTEGER, steps INTEGER, auto INTEGER, ok INTEGER, error TEXT, secs REAL,
    anlas_before REAL, anlas_after REAL, msg_id INTEGER, source TEXT DEFAULT 'live'
);
CREATE INDEX IF NOT EXISTS idx_nai_calls_ts ON nai_calls(ts);
"""

# 列表只回传预览，点开详情时再取全文，数据多了也不卡
LIST_COLS = """m.id, m.chat, m.sender, m.is_self, m.ts, m.ts_label, m.captured_at, m.kind,
    substr(m.text, 1, 400) AS preview, length(m.text) AS text_len, m.reply, m.score, m.rule_cat, m.is_prompt,
    m.judged_by, m.ai_state, m.ai_error, m.category, m.title, m.summary, m.tags, m.confidence, m.note, m.src,
    m.nai_preview, m.nai_state, m.nai_manual_at, m.text_hash"""

VIEW_WHERE = {
    "yes": "is_prompt=1",
    "fav": "is_prompt=1",
    "queue": "is_prompt=1 AND nai_manual_at IS NOT NULL AND nai_state IN ('queued','running','done','error')",
    "maybe": "kind='text' AND ((ai_state='pending' AND COALESCE(judged_by,'')<>'user') OR is_prompt IS NULL OR (is_prompt=0 AND judged_by='rule' AND score>=25))",
    "no": "is_prompt=0 AND judged_by IN ('ai','user') AND kind<>'deleted'",
}


def text_hash(text: str) -> str:
    norm = re.sub(r"\s+", "", (text or "")).lower()
    return hashlib.md5(norm.encode("utf-8")).hexdigest()


def is_truncated_title(short: str, full: str) -> bool:
    """判断 short 是否是 full 被 QQ 窗口截断后的标题（以 … 或 ... 结尾，且为完整群名的严格前缀）。"""
    if not short or not full or short == full or full.endswith(("…", "...")):
        return False
    stem = short[:-3] if short.endswith("...") else short[:-1] if short.endswith("…") else ""
    return bool(stem) and len(full) > len(stem) and full.startswith(stem)


def missing_card_fields(row):
    """原始数据库行的 tags 是 JSON 字符串。补全时保留用户已经填写的部分。"""
    return [k for k in ("title", "summary", "tags")
            if not row.get(k) or (k == "tags" and row[k] == "[]")]


def who_where(q):
    """按人找：名字对上了，就把同一个 QQ 号的别的名字（改过群名片、在别的群）也找出来；
    搜的是 5 位以上的数字，也当成 QQ 号找（从头对，输一半也行）。返回 (条件, 参数)。"""
    cond, args = "name LIKE ?", [f"%{q}%"]
    mine = ""
    if re.fullmatch(r"[1-9]\d{4,11}", q or ""):
        cond, args, mine = cond + " OR uin LIKE ?", args + [q + "%"], " OR (is_self=1 AND acct LIKE ?)"
    return (" OR (is_self=0 AND (chat, sender) IN (SELECT chat, name FROM people WHERE uin IN"
            f" (SELECT uin FROM people WHERE uin IS NOT NULL AND ({cond})))){mine}", args + ([q + "%"] if mine else []))


class Store:
    def __init__(self, path):
        self.path = path
        self.lock = threading.RLock()
        self.db = sqlite3.connect(path, check_same_thread=False, timeout=30)
        self.db.row_factory = sqlite3.Row
        from searchterms import match_row
        self.db.create_function("TERM_MATCH", 8, match_row)
        self.db.execute("PRAGMA journal_mode=WAL")
        self.db.executescript(SCHEMA)
        cols = {r[1] for r in self.db.execute("PRAGMA table_info(messages)")}
        for col, typ in (("imgs", "TEXT"), ("img_md5", "TEXT"), ("src", "TEXT"), ("src_state", "TEXT"),
                         ("reply_sender", "TEXT"), ("reply_text", "TEXT"), ("reply_imgs", "TEXT"),
                         ("mentions", "TEXT"), ("ai_error", "TEXT"), ("nai_preview", "TEXT"), ("nai_state", "TEXT"), ("acct", "TEXT"),
                         ("images_local", "INTEGER DEFAULT 0")):
            if col not in cols:  # acct：从哪个 QQ 号的窗口读到的；图片相关：图片消息里每张图的显示尺寸、对上的缓存文件 MD5；提示词对应的原图
                self.db.execute(f"ALTER TABLE messages ADD COLUMN {col} {typ}")
        if "mix" not in {r[1] for r in self.db.execute("PRAGMA table_info(imgmeta)")}:
            self.db.execute("ALTER TABLE imgmeta ADD COLUMN mix INTEGER DEFAULT 0")
        self.db.commit()
        if "fav_at" not in cols:  # 旧数据库：补上“收藏时间”这一列
            self.db.execute("ALTER TABLE messages ADD COLUMN fav_at INTEGER")
            self.db.execute("UPDATE messages SET fav_at=captured_at WHERE fav=1")
            self.db.commit()
        if "nai_manual_at" not in cols:
            if "nai_state" in cols and os.path.isfile(path):
                self.backup("生成队列升级前")
            self._add_manual_history()
        self.db.execute("CREATE INDEX IF NOT EXISTS idx_nai_manual ON messages(nai_manual_at) WHERE nai_manual_at IS NOT NULL")
        self.db.execute("CREATE INDEX IF NOT EXISTS idx_nai_wait ON messages(nai_manual_at, id) WHERE nai_state='queued'")
        self.db.commit()
        if not self.db.execute("SELECT 1 FROM meta WHERE k='rename_seed'").fetchone():   # 以前改过名留下的重复：只找一次
            self.db.execute("""INSERT OR IGNORE INTO rename_hits SELECT a.chat, b.chat, a.msg_id FROM messages a JOIN messages b
                               ON a.msg_id=b.msg_id AND a.id<b.id AND a.chat<>b.chat AND a.text_hash=b.text_hash
                               WHERE a.chat<>'QQ' AND b.chat<>'QQ'""")
            self.db.execute("INSERT OR REPLACE INTO meta (k, v) VALUES ('rename_seed', '1')")
            self.db.commit()
        # 数据变更计数：网页只在计数变了时才重新拉列表
        self.version = {"prompts": 1, "messages": 1}
        # 图 → (看过的版本, 元数据来源, 打乱过没有：0 没有 / 1 打乱过，显示还原后的 / 2 打乱过，用户选了不还原)
        self.img_meta = {r[0]: (r[1], r[2], r[3] or 0) for r in self.db.execute("SELECT md5, sig, source, mix FROM imgmeta")}
        self.msg_count = self.db.execute("SELECT COUNT(*) FROM messages").fetchone()[0]
        self.auto_merge_truncated_chats()

    def _add_manual_history(self):
        """旧卡片没有入队时间，用仍保留的手动出图时间补齐，排除纯自动出图。"""
        from nai import preview_items
        with self.db:
            self.db.execute("BEGIN")
            self.db.execute("ALTER TABLE messages ADD COLUMN nai_manual_at REAL")
            calls = dict(self.db.execute("""SELECT msg_id, MAX(ts) FROM nai_calls
                WHERE auto=0 AND ok=1 AND msg_id IS NOT NULL GROUP BY msg_id"""))
            updates = []
            now = time.time()
            for rid, state, raw in self.db.execute("""SELECT id, nai_state, nai_preview FROM messages
                    WHERE nai_preview IS NOT NULL OR nai_state='queued' ORDER BY id"""):
                if state == "queued":  # 旧版只有手动请求在等待时写入 queued
                    updates.append((now, rid))
                    continue
                try:
                    items = preview_items(json.loads(raw))
                    times = [float(x["at"]) for x in items if x.get("auto") == 0 and x.get("at")]
                except (TypeError, ValueError):
                    continue
                stamp = max(times, default=0)
                if not stamp and any("auto" not in x for x in items):
                    stamp = calls.get(rid)
                if stamp:
                    updates.append((stamp, rid))
            self.db.executemany("UPDATE messages SET nai_manual_at=? WHERE id=?", updates)

    def queue_manual(self, row_id):
        """一次点击只排一次。同文转发同步状态，重复点击不改变原有顺序。"""
        with self.lock:
            row = self.db.execute("SELECT text_hash FROM messages WHERE id=? AND is_prompt=1 AND kind<>'deleted'",
                                  (row_id,)).fetchone()
            if not row:
                return {"ok": False, "message": "这条提示词已不存在或已被排除"}
            key = row[0]
            busy = self.db.execute("""SELECT nai_state FROM messages WHERE text_hash=?
                AND nai_state IN ('running','queued') LIMIT 1""", (key,)).fetchone()
            if busy:
                return {"ok": True, "state": busy[0], "already": True}
            # 使用秒的小数部分区分快速连点不同卡片的先后。
            latest = self.db.execute("SELECT MAX(nai_manual_at) FROM messages WHERE nai_manual_at IS NOT NULL").fetchone()[0]
            stamp = max(time.time(), (latest or 0) + 0.000001)
            self.db.execute("""UPDATE messages SET nai_state='queued', nai_manual_at=?
                               WHERE text_hash=? AND kind<>'deleted'""", (stamp, key))
            self.db.commit()
            self.version["prompts"] += 1
            self.version["messages"] += 1
            return {"ok": True, "state": "queued", "at": stamp}

    def recover_previews(self):
        """重启后保留手动顺序，自动任务交回自动模式判断，避免混入手动队列。"""
        with self.lock, self.db:
            self.db.execute("""UPDATE messages SET nai_state=CASE WHEN nai_manual_at IS NOT NULL
                               THEN 'queued' ELSE NULL END WHERE nai_state='running'""")

    # ---------- 写入 ----------
    def known_ids(self, chat):
        with self.lock:
            rows = self.db.execute("SELECT msg_id FROM messages WHERE chat=?", (chat,)).fetchall()
        return {r[0] for r in rows}

    def insert_message(self, m: dict):
        """插入一条新消息，已存在则返回 None，否则返回行 id。
        编号和内容都一样、只是群名不同的（群改了名）也是同一条，不再存一遍，记下来让用户决定要不要合并。"""
        with self.lock:
            had = {r[0] for r in self.db.execute("SELECT chat FROM messages WHERE msg_id=? AND text_hash=?", (m["msg_id"], text_hash(m.get("text", ""))))}
            if had:
                if m["chat"] not in had and m["chat"] != "QQ":
                    # QQ 独立窗口标题偶尔会被截断成「群名…」，直接识别为同一个群，绝不记成「疑似改名」
                    if any(is_truncated_title(m["chat"], c) for c in had):
                        return None
                    truncs = [c for c in had if is_truncated_title(c, m["chat"])]
                    if truncs:
                        for tchat in truncs:
                            self.merge_chats(tchat, m["chat"])
                        return None
                    self.db.executemany("INSERT OR IGNORE INTO rename_hits VALUES (?,?,?)", [(c, m["chat"], m["msg_id"]) for c in had if c != "QQ"])
                    self.db.commit()
                return None
            cur = self.db.execute(
                """INSERT OR IGNORE INTO messages
                   (chat, msg_id, sender, is_self, ts, ts_label, captured_at, kind, text, reply,
                    text_hash, score, rule_cat, is_prompt, judged_by, ai_state,
                    category, title, summary, tags, confidence, imgs, reply_sender, reply_text, reply_imgs, mentions, acct)
                   VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)""",
                (
                    m["chat"], m["msg_id"], m.get("sender"), int(m.get("is_self", 0)),
                    m.get("ts"), m.get("ts_label"), int(time.time()), m.get("kind"),
                    m.get("text"), m.get("reply"), text_hash(m.get("text", "")),
                    m.get("score", 0), m.get("rule_cat"), m.get("is_prompt"), m.get("judged_by"),
                    m.get("ai_state", "none"), m.get("category"), m.get("title"),
                    m.get("summary"), json.dumps(m.get("tags") or [], ensure_ascii=False),
                    m.get("confidence"),
                    json.dumps(m["imgs"]) if m.get("imgs") else None,
                    m.get("reply_sender"), m.get("reply_text"),
                    json.dumps(m["reply_imgs"]) if m.get("reply_imgs") else None,
                    json.dumps(m["mentions"], ensure_ascii=False) if m.get("mentions") else None,
                    m.get("acct") or None,
                ),
            )
            self.db.commit()
            if cur.rowcount:
                self.msg_count += 1
                self.version["messages"] += 1
                if m.get("is_prompt") == 1 or (m.get("score") or 0) >= 25:
                    self.version["prompts"] += 1
            return cur.lastrowid if cur.rowcount else None

    def update(self, row_id, **fields):
        if not fields:
            return
        if "tags" in fields and not isinstance(fields["tags"], str):
            fields["tags"] = json.dumps(fields["tags"] or [], ensure_ascii=False)
        cols = ", ".join(f"{k}=?" for k in fields)
        with self.lock:
            self.db.execute(f"UPDATE messages SET {cols} WHERE id=?", (*fields.values(), row_id))
            self.db.commit()
            self.version["prompts"] += 1
            self.version["messages"] += 1

    def same_hash_ids(self, row_id):
        with self.lock:
            return [r[0] for r in self.db.execute(
                "SELECT id FROM messages WHERE text_hash=(SELECT text_hash FROM messages WHERE id=?)", (row_id,))]

    def sender_burst_count(self, row_id, window_sec):
        """统计同一 QQ 用户在这条提示词之前 window_sec 秒内已经发过几条不同的提示词。
        优先按 people 表里的 QQ 号跨群识别；还没查到 QQ 号时退回同群同昵称。"""
        if not window_sec or window_sec <= 0:
            return 0
        with self.lock:
            row = self.db.execute(
                "SELECT id, chat, sender, is_self, acct, ts, captured_at, text_hash FROM messages WHERE id=?",
                (row_id,),
            ).fetchone()
            if not row:
                return 0
            t = row["ts"] if row["ts"] is not None else row["captured_at"]
            if t is None:
                return 0
            lo = t - window_sec
            uin = ""
            if row["is_self"]:
                uin = (row["acct"] or "").strip()
            elif row["sender"]:
                p = self.db.execute(
                    "SELECT uin FROM people WHERE chat=? AND name=? AND uin IS NOT NULL AND uin<>''",
                    (row["chat"], row["sender"]),
                ).fetchone()
                if p:
                    uin = p[0]
            if uin:
                ucond = "((is_self=0 AND (chat, sender) IN (SELECT chat, name FROM people WHERE uin=?)) OR (is_self=1 AND acct=?))"
                uargs = [uin, uin]
            elif row["is_self"]:
                ucond = "(is_self=1 AND chat=?)"
                uargs = [row["chat"]]
            elif row["sender"]:
                ucond = "(is_self=0 AND chat=? AND sender=?)"
                uargs = [row["chat"], row["sender"]]
            else:
                return 0
            return self.db.execute(
                f"""SELECT COUNT(DISTINCT text_hash) FROM messages
                    WHERE is_prompt=1 AND kind='text'
                      AND text_hash<>?
                      AND COALESCE(ts, captured_at)>=?
                      AND (COALESCE(ts, captured_at)<? OR (COALESCE(ts, captured_at)=? AND id<?))
                      AND {ucond}""",
                (row["text_hash"], lo, t, t, row["id"], *uargs),
            ).fetchone()[0]

    def recent_ask_by(self, chat, senders, before_ts=None, within=900, before_id=None, prefer_target=""):
        """查同群最近一段时间里，被 @ 到的群友是否刚发过求词追问；优先匹配指向 prefer_target 的那条。"""
        from imagelink import _ask_targets, _target_matches, is_ask
        names = [s for s in (senders or ()) if s]
        if not chat or not names:
            return None
        cutoff = (before_ts or time.time()) - within
        marks = ",".join("?" for _ in names)
        sql = (f"SELECT id, sender, ts, captured_at, text, reply, reply_sender, reply_text, reply_imgs, mentions "
               f"FROM messages WHERE chat=? AND sender IN ({marks}) AND kind<>'deleted' "
               f"AND COALESCE(ts, captured_at)>=?")
        args = [chat, *names, cutoff]
        if before_id is not None:
            sql += " AND id<?"
            args.append(before_id)
        sql += " ORDER BY id DESC LIMIT 30"
        with self.lock:
            rows = [dict(r) for r in self.db.execute(sql, args).fetchall()]
        asks = [r for r in rows if is_ask(r.get("text"))]
        if not asks:
            return None
        if prefer_target:
            for r in asks:
                if _target_matches(prefer_target, _ask_targets(r)):
                    return r
            for r in asks:
                if not _ask_targets(r):
                    return r
        return asks[0]

    # ---------- 新版列表（按内容合并重复、分页） ----------
    def query_prompts(self, view="yes", q="", chat="", since=0, sort="new", limit=200, offset=0, full=False,
                      jump=0, newer=0, pic=""):
        """jump：某天 0 点的时间戳，跳到这一天（没有就是最近的一条）所在的页；
        newer：网页记的已读基线，顺带返回比它新的每一条在整个结果里排第几（好算出在第几页）；
        pic：图片/生图状态筛选（preview / no_preview / failed / has_src / no_src）"""
        from searchterms import parse_terms
        where, args = [VIEW_WHERE.get(view, VIEW_WHERE["yes"])], []
        if q:
            for term in parse_terms(q):
                if term.negated:
                    where.append("TERM_MATCH(text, title, summary, tags, sender, note, ?, ?)=0")
                    args += [term.text, int(term.exact)]
                else:
                    uw, ua = ("", []) if term.exact else who_where(term.text)
                    where.append(f"(TERM_MATCH(text, title, summary, tags, sender, note, ?, ?)=1{uw})")
                    args += [term.text, int(term.exact), *ua]
        if chat:
            where.append("chat=?")
            args.append(chat)
        if pic == "preview":
            where.append("nai_preview IS NOT NULL AND nai_state='done'")
        elif pic == "no_preview":
            where.append("(nai_preview IS NULL OR nai_state='cleared') AND COALESCE(nai_state,'') NOT IN ('queued','running','error')")
        elif pic == "failed":
            where.append("nai_state='error'")
        elif pic == "has_src":
            where.append("src_state='linked'")
        elif pic == "no_src":
            where.append("COALESCE(src_state,'')<>'linked'")
        if since:
            where.append("nai_manual_at>=?" if view == "queue" else "COALESCE(ts, captured_at)>=?")
            args.append(int(since))
        having = " HAVING MAX(fav)=1" if view == "fav" else ""
        cte = f"""WITH g AS (
            SELECT text_hash, MIN(id) AS keep_id, COUNT(*) AS cnt, COUNT(DISTINCT chat) AS nchat,
                   MAX(fav) AS anyfav, MAX(COALESCE(ts, captured_at)) AS last_t, MAX(fav_at) AS fav_at,
                   MAX(nai_manual_at) AS manual_t
            FROM messages WHERE {' AND '.join(where)} GROUP BY text_hash{having})"""
        # new = 新→旧（默认），old = 旧→新；收藏页按收藏时间排
        desc = "ASC" if sort == "old" else "DESC"
        key = {"fav": "COALESCE(g.fav_at, g.last_t)", "queue": "g.manual_t"}.get(view, "g.last_t")
        order = f"{key} {desc}, m.id {desc}"
        limit, offset = max(1, int(limit)), max(0, int(offset))
        extra = {}
        with self.lock:
            total = self.db.execute(cte + " SELECT COUNT(*) FROM g", args).fetchone()[0]
            if jump and total:
                # 新→旧：排在前面的是比这一天新的；旧→新：排在前面的是比这一天旧的
                day0, day1 = int(jump), int(jump) + 86400
                cond, val = (f"{key} < ?", day0) if sort == "old" else (f"{key} >= ?", day1)
                pos = min(self.db.execute(cte + f" SELECT COUNT(*) FROM g WHERE {cond}", args + [val]).fetchone()[0], total - 1)
                offset = pos // limit * limit
                hit = self.db.execute(cte + f" SELECT m.id FROM g JOIN messages m ON m.id=g.keep_id ORDER BY {order} LIMIT 1 OFFSET ?",
                                      args + [pos]).fetchone()
                extra["jump_id"] = hit[0] if hit else None
            if newer:
                extra["newer"] = [[r[0], r[1]] for r in self.db.execute(
                    cte + f""" SELECT id, pos FROM (SELECT m.id AS id, m.is_prompt AS isp,
                                   ROW_NUMBER() OVER (ORDER BY {order}) - 1 AS pos FROM g JOIN messages m ON m.id=g.keep_id)
                               WHERE id>? AND isp=1 ORDER BY pos LIMIT 5000""", args + [int(newer)])]
            rows = [dict(r) for r in self.db.execute(
                cte + f" SELECT {LIST_COLS}{', m.text' if full else ''}, g.cnt AS dup_count, g.nchat AS dup_chats, g.anyfav AS fav, g.last_t, g.fav_at, g.manual_t"
                      f" FROM g JOIN messages m ON m.id=g.keep_id ORDER BY {order} LIMIT ? OFFSET ?",
                args + [int(limit), int(offset)]).fetchall()]
        for r in rows:
            r["tags"] = json.loads(r["tags"] or "[]")
            r["src"] = self._src(r.get("src"))
            r["nai_preview"] = json.loads(r["nai_preview"]) if r.get("nai_preview") else None
        return {"total": total, "rows": rows, "offset": offset, **extra}

    def _src(self, v):
        """这条提示词对上的群友图；顺便标出哪几张带生图元数据（卡片上的「元数据」角标）。"""
        src = json.loads(v) if v else None
        if src:
            seen = {m: self.img_meta.get(m, ("", "", 0)) for m in (src.get("md5s") or []) + [o["m"] for o in src.get("off") or []]}
            src["meta"] = [m for m, v in seen.items() if v[1]]
            src["plain"] = [m for m, v in seen.items() if v[2] == 1]      # 显示还原后的
        return src

    def set_img_meta(self, md5, sig, source, mix=0):
        with self.lock:
            had = self.img_meta.get(md5, ("", "", 0))
            self.db.execute("INSERT OR REPLACE INTO imgmeta (md5, sig, source, mix) VALUES (?,?,?,?)", (md5, sig, source, mix))
            self.db.commit()
            self.img_meta[md5] = (sig, source, mix)
        return bool(had[1]) != bool(source) or had[2] != mix

    def query_messages(self, q="", chat="", limit=200, offset=0):
        where, args = ["kind<>'deleted'"], []
        if q:
            uw, ua = who_where(q)
            where.append(f"(text LIKE ? OR sender LIKE ?{uw})")
            args += [f"%{q}%"] * 2 + ua
        if chat:
            where.append("chat=?")
            args.append(chat)
        w = (" WHERE " + " AND ".join(where)) if where else ""
        with self.lock:
            total = self.db.execute(f"SELECT COUNT(*) FROM messages m{w}", args).fetchone()[0]
            rows = [dict(r) for r in self.db.execute(
                f"SELECT {LIST_COLS}, 1 AS dup_count, 1 AS dup_chats, m.fav AS fav FROM messages m{w}"
                f" ORDER BY m.id DESC LIMIT ? OFFSET ?", args + [int(limit), int(offset)]).fetchall()]
        for r in rows:
            r["tags"] = json.loads(r["tags"] or "[]")
        return {"total": total, "rows": rows}

    def detail(self, row_id):
        """一条消息的全部信息 + 同内容在哪些群出现过 + 前后几条聊天（看看当时在聊什么）。"""
        with self.lock:
            r = self.db.execute("SELECT * FROM messages WHERE id=?", (row_id,)).fetchone()
            if not r or r["kind"] == "deleted":
                return None
            d = dict(r)
            d["tags"] = json.loads(d["tags"] or "[]")
            d["src"] = self._src(d.get("src"))
            d["nai_preview"] = json.loads(d["nai_preview"]) if d.get("nai_preview") else None
            d["dups"] = [dict(x) for x in self.db.execute(
                "SELECT id, chat, sender, ts, captured_at, fav FROM messages WHERE text_hash=? ORDER BY id", (d["text_hash"],))]
            d["fav"] = int(any(x["fav"] for x in d["dups"]))
            # 发送者的 QQ 号只在详情里给；同一个号用过的别的名字也带上
            who = self.db.execute("SELECT uin FROM people WHERE chat=? AND name=?", (d["chat"], d["sender"])).fetchone()
            d["uin"] = (d.get("acct") if d["is_self"] else who["uin"] if who else None) or None
            d["aka"] = [] if d["is_self"] or not d["uin"] else [x[0] for x in self.db.execute(
                "SELECT DISTINCT name FROM people WHERE uin=? AND name<>? ORDER BY at DESC LIMIT 5", (d["uin"], d["sender"]))]
            cols = "id, sender, is_self, kind, substr(text,1,300) AS text, ts, captured_at, is_prompt"
            before = [dict(x) for x in self.db.execute(
                f"SELECT {cols} FROM messages WHERE chat=? AND id<? AND kind<>'deleted' ORDER BY id DESC LIMIT 4", (d["chat"], row_id))]
            after = [dict(x) for x in self.db.execute(
                f"SELECT {cols} FROM messages WHERE chat=? AND id>? AND kind<>'deleted' ORDER BY id LIMIT 4", (d["chat"], row_id))]
            d["context"] = list(reversed(before)) + [{"id": row_id, "self_row": True}] + after
        return d

    def counts(self):
        with self.lock:
            out = {}
            for view, w in VIEW_WHERE.items():
                having = " HAVING MAX(fav)=1" if view == "fav" else ""
                out[view] = self.db.execute(
                    f"SELECT COUNT(*) FROM (SELECT 1 FROM messages WHERE {w} GROUP BY text_hash{having})").fetchone()[0]
            out["queue_active"] = self.db.execute(
                """SELECT COUNT(*) FROM (SELECT 1 FROM messages
                   WHERE is_prompt=1 AND nai_manual_at IS NOT NULL AND nai_state IN ('queued','running')
                   GROUP BY text_hash)""").fetchone()[0]
        return out

    def tombstone(self, ids):
        """删除：清空内容，只留一条空记录（记着这条消息的编号，免得重启后从 QQ 窗口里又读进来）。
        text_hash 保留，同样的内容以后再出现会直接沿用“不是提示词”的判定，不再问 AI。"""
        ids = list(ids)
        if not ids:
            return 0
        with self.lock:
            q = ",".join("?" * len(ids))
            cur = self.db.execute(
                f"""UPDATE messages SET kind='deleted', text='', reply='', title=NULL, summary=NULL, tags='[]', note=NULL,
                    is_prompt=0, judged_by='user', ai_state='none', fav=0, nai_state=NULL, nai_manual_at=NULL WHERE id IN ({q})""", ids)
            self.db.commit()
            self.version["prompts"] += 1
            self.version["messages"] += 1
            return cur.rowcount

    def excluded_ids(self):
        with self.lock:
            return [r[0] for r in self.db.execute(f"SELECT id FROM messages WHERE {VIEW_WHERE['no']}")]

    # ---------- 群友的 QQ 号 ----------
    def uin_todo(self):
        """发过提示词、还不知道 QQ 号、最近半小时又说过话的人：{(群, 名字): (最新一条的行 id, {消息编号})}。新说话的在前。"""
        with self.lock:
            rows = self.db.execute(
                """SELECT m.chat, m.sender, m.msg_id, m.id FROM messages m LEFT JOIN people p ON p.chat=m.chat AND p.name=m.sender
                   WHERE m.id>(SELECT MAX(id) FROM messages)-5000 AND m.captured_at>? AND m.is_self=0 AND m.chat<>'QQ'
                     AND m.kind NOT IN ('system','deleted') AND TRIM(COALESCE(m.sender,''))<>'' AND p.uin IS NULL AND COALESCE(p.tries,0)<2
                     AND (m.chat, m.sender) IN (SELECT chat, sender FROM messages WHERE is_prompt=1)
                   ORDER BY m.id DESC""", (int(time.time()) - 1800,)).fetchall()
        out = {}
        for chat, name, msg_id, rid in rows:
            out.setdefault((chat, name), (rid, set()))[1].add(msg_id)
        return out

    def set_uin(self, chat, name, uin):
        """记下查到的号码；没读到就只记试过一次。"""
        with self.lock:
            self.db.execute("""INSERT INTO people (chat, name, uin, tries, at) VALUES (?,?,?,1,?)
                               ON CONFLICT(chat, name) DO UPDATE SET uin=COALESCE(excluded.uin, uin), tries=tries+1, at=excluded.at""",
                            (chat, name, uin or None, int(time.time())))
            self.db.commit()

    # ---------- 群改名 ----------
    def auto_merge_truncated_chats(self):
        """自动识别并清理「QQ 窗口标题截断」产生的假改名：永远把截断名并回完整群名，不弹「改名了？」误导用户。"""
        merged = []
        with self.lock:
            rows = self.db.execute(
                """SELECT DISTINCT old, new FROM rename_hits
                   WHERE old LIKE '%…' OR old LIKE '%...' OR new LIKE '%…' OR new LIKE '%...'"""
            ).fetchall()
            pairs = []
            seen = set()
            for o, n in rows:
                if is_truncated_title(o, n):
                    pair = (o, n)
                elif is_truncated_title(n, o):
                    pair = (n, o)
                else:
                    continue
                if pair not in seen:
                    seen.add(pair)
                    pairs.append(pair)
            for short, full in pairs:
                has_rows = self.db.execute("SELECT 1 FROM messages WHERE chat=? LIMIT 1", (short,)).fetchone()
                has_ppl = self.db.execute("SELECT 1 FROM people WHERE chat=? LIMIT 1", (short,)).fetchone()
                if has_rows or has_ppl:
                    moved, dup = self.merge_chats(short, full)
                    merged.append((short, full, moved, dup))
                self.db.execute(
                    "DELETE FROM rename_hits WHERE (old=? AND new=?) OR (old=? AND new=?)",
                    (short, full, full, short),
                )
                self.db.execute(
                    "DELETE FROM rename_no WHERE (old=? AND new=?) OR (old=? AND new=?)",
                    (short, full, full, short),
                )
                self.db.commit()
        return merged

    def rename_suggestions(self, reading=()):
        """疑似改名的群：[{old, new, same, old_count, new_count}]。至少 3 条消息一模一样才算；
        reading 是现在正开着在读的群名：旧名字还开着，说明是两个群，不提示。"""
        self.auto_merge_truncated_chats()
        with self.lock:
            rows = self.db.execute("""SELECT old, new, COUNT(*) FROM rename_hits h
                                      WHERE NOT EXISTS (SELECT 1 FROM rename_no n WHERE n.old=h.old AND n.new=h.new)
                                      GROUP BY old, new HAVING COUNT(*)>=3""").fetchall()
            cnt = lambda c: self.db.execute("SELECT COUNT(*) FROM messages WHERE chat=? AND kind<>'deleted'", (c,)).fetchone()[0]
            out = [{"old": o, "new": n, "same": k, "old_count": cnt(o), "new_count": cnt(n)} for o, n, k in rows if o not in reading]
        return [x for x in out if x["old_count"]]

    def rename_ignore(self, old, new):
        with self.lock:
            self.db.execute("INSERT OR REPLACE INTO rename_no VALUES (?,?,?)", (old, new, int(time.time())))
            self.db.commit()

    def backup(self, why):
        """把数据库备份到 data/数据库备份/，只留最近 3 份。返回文件路径。"""
        import paths
        d = paths.backups_dir(os.path.dirname(self.path))
        os.makedirs(d, exist_ok=True)
        path = os.path.join(d, f"{why}-{time.strftime('%Y%m%d-%H%M%S')}.db")
        with self.lock:
            dst = sqlite3.connect(path)
            try:
                self.db.backup(dst)
            finally:
                dst.close()
        for f in sorted((f for f in os.listdir(d) if f.startswith(why + "-") and f.endswith(".db")), reverse=True)[3:]:
            os.remove(os.path.join(d, f))
        return path

    def merge_chats(self, old, new):
        """群改名：把旧群名下的记录都并到新群名。两边都有的同一条只留新群名那份，
        旧那份上的收藏、备注、预览图、原图、判定结果，新那份没有的先转过去。先备份。返回 (并过来几条, 去掉几条重复)。"""
        if self.path and self.path != ":memory:" and os.path.isfile(self.path):
            self.backup("合并群名前")
        judged = ("is_prompt", "judged_by", "ai_state", "category", "title", "summary", "tags", "confidence", "images_local")
        with self.lock:
            try:
                pairs = self.db.execute("""SELECT a.id, b.id FROM messages a JOIN messages b ON a.msg_id=b.msg_id
                                           WHERE a.chat=? AND b.chat=?""", (old, new)).fetchall()
                for ia, ib in pairs:
                    a, b = (dict(self.db.execute("SELECT * FROM messages WHERE id=?", (i,)).fetchone()) for i in (ia, ib))
                    up = {}
                    if a["kind"] != "deleted" and b["kind"] != "deleted":
                        if a["fav"] and not b["fav"]:
                            up.update(fav=1, fav_at=a["fav_at"])
                        if a["note"] and not b["note"]:
                            up["note"] = a["note"]
                        for x, y in (("nai_preview", "nai_state"), ("src", "src_state")):
                            if a[x] and not b[x]:
                                up.update({x: a[x], y: a[y]})
                        if (a["nai_manual_at"] or 0) > (b["nai_manual_at"] or 0):
                            up.update(nai_manual_at=a["nai_manual_at"], nai_state=a["nai_state"])
                        if a["is_prompt"] == 1 and b["is_prompt"] != 1 and b["judged_by"] != "user":
                            up.update({k: a[k] for k in judged})
                    if up:
                        self.db.execute(f"UPDATE messages SET {','.join(k + '=?' for k in up)} WHERE id=?", (*up.values(), ib))
                    self.db.execute("DELETE FROM messages WHERE id=?", (ia,))
                moved = self.db.execute("UPDATE messages SET chat=? WHERE chat=?", (new, old)).rowcount
                # 改过好几次名（甲→乙→丙）的：别的提示里的旧名字也跟着换成新名字
                self.db.execute("UPDATE OR IGNORE rename_hits SET new=? WHERE new=?", (new, old))
                self.db.execute("UPDATE OR IGNORE rename_hits SET old=? WHERE old=?", (new, old))
                self.db.execute("DELETE FROM rename_hits WHERE old=new OR old=? OR new=?", (old, old))
                # 认出来的 QQ 号也跟过去；新群名下没查到的，用旧的补上
                self.db.execute("DELETE FROM people WHERE chat=? AND uin IS NULL AND name IN (SELECT name FROM people WHERE chat=? AND uin IS NOT NULL)", (new, old))
                self.db.execute("UPDATE OR IGNORE people SET chat=? WHERE chat=?", (new, old))
                self.db.execute("DELETE FROM people WHERE chat=?", (old,))
                self.db.commit()
            except Exception:
                self.db.rollback()
                raise
            self.msg_count = self.db.execute("SELECT COUNT(*) FROM messages").fetchone()[0]
            self.version["prompts"] += 1
            self.version["messages"] += 1
        return moved, len(pairs)

    def purge_chatter(self, days):
        """删除 N 天前的普通聊天（不删提示词、收藏、手动判定过的、等待 AI 的）。由用户在设置里手动触发。"""
        cutoff = int(time.time() - days * 86400)
        with self.lock:
            cur = self.db.execute(
                """DELETE FROM messages WHERE COALESCE(is_prompt,0)<>1 AND fav=0 AND COALESCE(judged_by,'')<>'user'
                   AND ai_state<>'pending' AND captured_at<?""", (cutoff,))
            n = cur.rowcount
            self.db.commit()
            self.msg_count = self.db.execute("SELECT COUNT(*) FROM messages").fetchone()[0]
            self.db.execute("PRAGMA wal_checkpoint(TRUNCATE)")
            self.db.execute("VACUUM")
            self.version["messages"] += 1
        return n

    def get_meta(self, key, default=""):
        with self.lock:
            row = self.db.execute("SELECT v FROM meta WHERE k=?", (key,)).fetchone()
            return row[0] if row else default

    def set_meta(self, key, value):
        with self.lock:
            self.db.execute("INSERT OR REPLACE INTO meta (k, v) VALUES (?, ?)", (key, str(value)))
            self.db.commit()

    def db_size(self):
        size = 0
        for suffix in ("", "-wal"):
            try:
                import os
                size += os.path.getsize(self.path + suffix)
            except OSError:
                pass
        return size

    # ---------- AI 队列 ----------
    # ------------------------------------------------ AI 用量
    AI_COLS = ("ts", "kind", "backend", "model", "effort", "n", "ok", "error", "secs", "in_tok", "cached", "out_tok",
               "reasoning", "cost", "source")

    def record_ai_call(self, d):
        row = {k: d.get(k) for k in self.AI_COLS}
        row["source"] = row["source"] or "live"
        with self.lock:
            self.db.execute(f"INSERT INTO ai_calls ({','.join(self.AI_COLS)}) VALUES ({','.join('?' * len(self.AI_COLS))})",
                            tuple(row.values()))
            self.db.commit()

    def backfill_ai_calls(self, log_path):
        """第一次用到用量统计时，从运行日志里补上以前的调用（只有次数、条数、用时，没有 token）。只做一次。"""
        import re as _re
        from datetime import datetime
        with self.lock:
            if self.db.execute("SELECT 1 FROM meta WHERE k='ai_backfill'").fetchone():
                return 0
            first_live = self.db.execute("SELECT MIN(ts) FROM ai_calls WHERE source='live'").fetchone()[0]
        cutoff = first_live or time.time()
        names = {"Claude Code": "claude_code", "Codex": "codex", "Antigravity": "antigravity", "自定义模型": "openai"}
        ok_re = _re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d),\d+ \[ai\] INFO AI\((.+?) (\S+)\) 判断 (\d+) 条，用时 ([\d.]+)s")
        fail_re = _re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d),\d+ \[main\] WARNING AI 调用失败：(.*)$")
        rows = []
        try:
            with open(log_path, encoding="utf-8", errors="replace") as f:
                for line in f:
                    m = ok_re.match(line)
                    if m:
                        ts = int(datetime.strptime(m.group(1), "%Y-%m-%d %H:%M:%S").timestamp())
                        if ts < cutoff:
                            rows.append((ts, "judge", names.get(m.group(2), m.group(2)), m.group(3), "", int(m.group(4)), 1, "",
                                         float(m.group(5)), None, None, None, None, None, "log"))
                        continue
                    m = fail_re.match(line)
                    if m:
                        ts = int(datetime.strptime(m.group(1), "%Y-%m-%d %H:%M:%S").timestamp())
                        if ts < cutoff:
                            rows.append((ts, "judge", "", "", "", 0, 0, m.group(2).strip()[:300], None,
                                         None, None, None, None, None, "log"))
        except FileNotFoundError:
            pass
        with self.lock:
            if rows:
                self.db.executemany(f"INSERT INTO ai_calls ({','.join(self.AI_COLS)}) VALUES ({','.join('?' * len(self.AI_COLS))})", rows)
            self.db.execute("INSERT OR REPLACE INTO meta (k, v) VALUES ('ai_backfill', ?)", (str(len(rows)),))
            self.db.commit()
        return len(rows)

    @staticmethod
    def _stat_periods():
        """统计用的时间段：(名字, 从, 到)。平均每天由网页用“全部 ÷ 天数”算。"""
        lt = time.localtime()
        day = lambda d: time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday + d, 0, 0, 0, 0, 0, -1))
        return (("today", day(0), day(1)), ("yesterday", day(-1), day(0)), ("all", 0, 1 << 40))

    def ai_usage(self):
        """设置页「用量与统计」的 AI 判断：今天 / 昨天 / 全部的汇总，按模型、按天，最近的调用。"""
        now = time.time()
        lt = time.localtime(now)
        today = time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday, 0, 0, 0, 0, 0, -1))
        agg = """COUNT(*) AS calls, COALESCE(SUM(ok),0) AS ok, COALESCE(SUM(CASE WHEN ok=1 AND kind IN ('judge','test') THEN n ELSE 0 END),0) AS msgs,
                 SUM(in_tok) AS in_tok, SUM(cached) AS cached, SUM(out_tok) AS out_tok, SUM(reasoning) AS reasoning,
                 SUM(cost) AS cost, AVG(CASE WHEN ok=1 THEN secs END) AS secs,
                 SUM(CASE WHEN in_tok IS NOT NULL THEN 1 ELSE 0 END) AS with_tok,
                 COALESCE(SUM(CASE WHEN ok=1 AND in_tok IS NOT NULL AND kind IN ('judge','test') THEN n ELSE 0 END),0) AS msgs_tok"""
        with self.lock:
            q = lambda sql, *a: [dict(r) for r in self.db.execute(sql, a)]
            periods = {name: q(f"SELECT {agg} FROM ai_calls WHERE ts>=? AND ts<?", a, b)[0]
                       for name, a, b in self._stat_periods()}
            by_model = q(f"""SELECT backend, model, GROUP_CONCAT(DISTINCT NULLIF(effort,'')) AS effort, {agg}
                             FROM ai_calls WHERE ts>=? AND backend<>''
                             GROUP BY backend, model ORDER BY MAX(ts) DESC""", now - 30 * 86400)
            by_day = q(f"""SELECT date(ts,'unixepoch','localtime') AS day, {agg} FROM ai_calls WHERE ts>=?
                           GROUP BY day ORDER BY day DESC""", today - 13 * 86400)
            recent = q("SELECT * FROM ai_calls ORDER BY ts DESC, id DESC LIMIT 40")
            first_tok = self.db.execute("SELECT MIN(ts) FROM ai_calls WHERE in_tok IS NOT NULL").fetchone()[0]
            from_log = self.db.execute("SELECT COUNT(*) FROM ai_calls WHERE source='log'").fetchone()[0]
            first = self.db.execute("SELECT MIN(ts) FROM ai_calls").fetchone()[0]
        return {"periods": periods, "by_model": by_model, "by_day": by_day, "recent": recent,
                "first_token_ts": first_tok, "from_log": from_log, "first_at": first}

    # ------------------------------------------------ 预览图出图用量
    NAI_COLS = ("ts", "provider", "model", "asked_model", "width", "height", "steps", "auto", "ok", "error", "secs",
                "anlas_before", "anlas_after", "msg_id", "source")

    def record_nai_call(self, d):
        row = {k: d.get(k) for k in self.NAI_COLS}
        row["source"] = row["source"] or "live"
        with self.lock:
            self.db.execute(f"INSERT INTO nai_calls ({','.join(self.NAI_COLS)}) VALUES ({','.join('?' * len(self.NAI_COLS))})",
                            tuple(row.values()))
            self.db.commit()

    def backfill_nai_calls(self, log_path):
        """第一次用到出图统计时补上以前的：成功的从已保存的预览图信息里拿（有服务、模型、尺寸），
        预览图被删掉了的、失败的从运行日志里拿。只做一次。"""
        import re as _re
        from datetime import datetime
        with self.lock:
            if self.db.execute("SELECT 1 FROM meta WHERE k='nai_backfill'").fetchone():
                return 0
            first_live = self.db.execute("SELECT MIN(ts) FROM nai_calls WHERE source='live'").fetchone()[0]
            pv_rows = self.db.execute("SELECT id, nai_preview FROM messages WHERE nai_preview IS NOT NULL").fetchall()
        cutoff = first_live or time.time()
        rows, seen, seen_at = [], set(), []
        for rid, raw in pv_rows:
            try:
                pv = json.loads(raw)
            except ValueError:
                continue
            items = pv.get("items") if isinstance(pv.get("items"), list) else ([pv] if pv.get("file") else [])
            for it in items:
                f = it.get("file")
                if not f or f in seen or not it.get("at") or it["at"] >= cutoff:
                    continue
                seen.add(f)
                seen_at.append(int(it["at"]))
                rows.append((int(it["at"]), it.get("provider") or "nai", it.get("model") or "", it.get("asked_model") or it.get("model") or "",
                             it.get("width"), it.get("height"), it.get("steps"), 1 if it.get("auto") else 0, 1, "", None,
                             None, None, rid, "log"))
        ok_re = _re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d),\d+ \[main\] INFO NovelAI 预览图已生成：#(\d+)（(自动|手动)）")
        fail_re = _re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d),\d+ \[main\] WARNING NovelAI 生成失败：(.*)$")
        try:
            with open(log_path, encoding="utf-8", errors="replace") as f:
                for line in f:
                    m = ok_re.match(line)
                    if m:
                        ts = int(datetime.strptime(m.group(1), "%Y-%m-%d %H:%M:%S").timestamp())
                        if ts < cutoff and not any(abs(ts - a) <= 30 for a in seen_at):   # 预览图已经删掉了的那几张
                            rows.append((ts, "", "", "", None, None, None, 1 if m.group(3) == "自动" else 0, 1, "", None,
                                         None, None, int(m.group(2)), "log"))
                        continue
                    m = fail_re.match(line)
                    if m:
                        ts = int(datetime.strptime(m.group(1), "%Y-%m-%d %H:%M:%S").timestamp())
                        if ts < cutoff:
                            rows.append((ts, "", "", "", None, None, None, None, 0, m.group(2).strip()[:300], None,
                                         None, None, None, "log"))
        except FileNotFoundError:
            pass
        with self.lock:
            if rows:
                self.db.executemany(f"INSERT INTO nai_calls ({','.join(self.NAI_COLS)}) VALUES ({','.join('?' * len(self.NAI_COLS))})", rows)
            self.db.execute("INSERT OR REPLACE INTO meta (k, v) VALUES ('nai_backfill', ?)", (str(len(rows)),))
            self.db.commit()
        return len(rows)

    def nai_usage(self):
        now = time.time()
        lt = time.localtime(now)
        today = time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday, 0, 0, 0, 0, 0, -1))
        agg = """COUNT(*) AS calls, COALESCE(SUM(ok),0) AS ok,
                 COALESCE(SUM(CASE WHEN ok=1 AND auto=1 THEN 1 ELSE 0 END),0) AS auto_ok,
                 COALESCE(SUM(CASE WHEN ok=1 AND auto=0 THEN 1 ELSE 0 END),0) AS manual_ok,
                 AVG(CASE WHEN ok=1 THEN secs END) AS secs,
                 SUM(CASE WHEN anlas_before IS NOT NULL AND anlas_after IS NOT NULL AND anlas_after<anlas_before
                          THEN anlas_before-anlas_after ELSE 0 END) AS anlas_drop,
                 SUM(CASE WHEN anlas_before IS NOT NULL AND anlas_after IS NOT NULL THEN 1 ELSE 0 END) AS checked"""
        with self.lock:
            q = lambda sql, *a: [dict(r) for r in self.db.execute(sql, a)]
            periods = {name: q(f"SELECT {agg} FROM nai_calls WHERE ts>=? AND ts<?", a, b)[0]
                       for name, a, b in self._stat_periods()}
            by_model = q(f"""SELECT provider, model, {agg} FROM nai_calls WHERE ts>=? AND provider<>''
                             GROUP BY provider, model ORDER BY MAX(ts) DESC""", now - 30 * 86400)
            by_day = q(f"""SELECT date(ts,'unixepoch','localtime') AS day, {agg} FROM nai_calls WHERE ts>=?
                           GROUP BY day ORDER BY day DESC""", today - 13 * 86400)
            recent = q("SELECT * FROM nai_calls ORDER BY ts DESC, id DESC LIMIT 40")
            from_log = self.db.execute("SELECT COUNT(*) FROM nai_calls WHERE source='log'").fetchone()[0]
            first = self.db.execute("SELECT MIN(ts) FROM nai_calls").fetchone()[0]
        return {"periods": periods, "by_model": by_model, "by_day": by_day, "recent": recent, "from_log": from_log, "first_at": first}

    def collect_stats(self):
        """设置页「用量与统计」：提示词收集了多少。同样内容的提示词（转发、刷屏）只算一条。
        时间按消息时间算（没有就用读到的时间），和列表上的时间筛选一致。"""
        now = time.time()
        lt = time.localtime(now)
        today = time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday, 0, 0, 0, 0, 0, -1))
        t = "COALESCE(ts, captured_at)"
        agg = """SUM(CASE WHEN kind<>'deleted' THEN 1 ELSE 0 END) AS msgs,
                 COUNT(DISTINCT CASE WHEN is_prompt=1 THEN text_hash END) AS prompts,
                 SUM(CASE WHEN is_prompt=1 THEN 1 ELSE 0 END) AS prompt_msgs,
                 COUNT(DISTINCT CASE WHEN is_prompt=1 AND src_state='linked' THEN text_hash END) AS linked,
                 COUNT(DISTINCT CASE WHEN is_prompt=1 AND fav=1 THEN text_hash END) AS fav,
                 COUNT(DISTINCT CASE WHEN is_prompt=1 THEN chat END) AS chats"""
        with self.lock:
            q = lambda sql, *a: [dict(r) for r in self.db.execute(sql, a)]
            periods = {name: q(f"SELECT {agg} FROM messages WHERE {t}>=? AND {t}<?", a, b)[0]
                       for name, a, b in self._stat_periods()}
            by_day = q(f"""SELECT date({t},'unixepoch','localtime') AS day, {agg} FROM messages WHERE {t}>=?
                           GROUP BY day ORDER BY day DESC""", today - 13 * 86400)
            by_chat = q("""SELECT chat, COUNT(DISTINCT CASE WHEN is_prompt=1 THEN text_hash END) AS prompts,
                                  SUM(CASE WHEN kind<>'deleted' THEN 1 ELSE 0 END) AS msgs
                           FROM messages GROUP BY chat ORDER BY prompts DESC, msgs DESC""")
            by_sender = q("""SELECT sender, COUNT(DISTINCT text_hash) AS prompts, COUNT(DISTINCT chat) AS chats
                             FROM messages WHERE is_prompt=1 AND COALESCE(sender,'')<>'' AND is_self=0
                             GROUP BY sender ORDER BY prompts DESC LIMIT 6""")
            first = self.db.execute("SELECT MIN(captured_at) FROM messages").fetchone()[0]
        return {"periods": periods, "by_day": by_day, "by_chat": by_chat,
                "by_sender": by_sender, "first_at": first}

    def ai_pending(self, limit):
        with self.lock:
            rows = self.db.execute(
                "SELECT * FROM messages WHERE ai_state='pending' ORDER BY id LIMIT ?", (limit,)
            ).fetchall()
        return [dict(r) for r in rows]

    def ai_pending_count(self):
        with self.lock:
            return self.db.execute("SELECT COUNT(*) FROM messages WHERE ai_state='pending'").fetchone()[0]

    def ai_pending_oldest(self):
        """排队等 AI 的消息里最早进来的那条的时间（算还要等多久用）。"""
        with self.lock:
            return self.db.execute("SELECT MIN(captured_at) FROM messages WHERE ai_state='pending'").fetchone()[0]

    def find_judged_same_text(self, h, exclude_id):
        """同样内容之前 AI 已经判过，就直接复用结论（群友常常转发同一段提示词）。"""
        with self.lock:
            r = self.db.execute(
                """SELECT * FROM messages WHERE text_hash=? AND id<>? AND judged_by IN ('ai','user')
                   ORDER BY id LIMIT 1""",
                (h, exclude_id),
            ).fetchone()
        return dict(r) if r else None

    # ---------- 查询 ----------
    def get(self, row_id):
        with self.lock:
            r = self.db.execute("SELECT * FROM messages WHERE id=?", (row_id,)).fetchone()
        return dict(r) if r else None

    def list_prompts(self, q="", chat="", fav=False, show="yes", limit=500):
        where, args = [], []
        if show == "yes":
            where.append("is_prompt=1")
        elif show == "maybe":
            where.append("kind='text' AND (is_prompt IS NULL OR (is_prompt=0 AND judged_by='rule' AND score>=25))")
        elif show == "no":
            where.append("is_prompt=0 AND judged_by IN ('ai','user')")
        if q:
            uw, ua = who_where(q)
            where.append(f"(text LIKE ? OR title LIKE ? OR summary LIKE ? OR tags LIKE ? OR sender LIKE ?{uw})")
            args += [f"%{q}%"] * 5 + ua
        if chat:
            where.append("chat=?")
            args.append(chat)
        if fav:
            where.append("fav=1")
        sql = "SELECT * FROM messages"
        if where:
            sql += " WHERE " + " AND ".join(where)
        sql += " ORDER BY COALESCE(ts, captured_at) DESC, id DESC LIMIT ?"
        args.append(limit)
        with self.lock:
            rows = [dict(r) for r in self.db.execute(sql, args).fetchall()]
        # 同一段提示词在多个群/多次出现：合并成一张卡片
        merged, by_hash = [], {}
        for r in rows:
            r["tags"] = json.loads(r["tags"] or "[]")
            h = r["text_hash"]
            if show == "yes" and h in by_hash:
                first = by_hash[h]
                first["dup_count"] += 1
                if r["chat"] not in first["dup_chats"]:
                    first["dup_chats"].append(r["chat"])
                first["fav"] = first["fav"] or r["fav"]
                continue
            r["dup_count"] = 1
            r["dup_chats"] = [r["chat"]]
            by_hash[h] = r
            merged.append(r)
        return merged

    def recent_messages(self, limit=200, chat=""):
        sql, args = "SELECT * FROM messages", []
        if chat:
            sql += " WHERE chat=?"
            args.append(chat)
        sql += " ORDER BY id DESC LIMIT ?"
        args.append(limit)
        with self.lock:
            rows = [dict(r) for r in self.db.execute(sql, args).fetchall()]
        for r in rows:
            r["tags"] = json.loads(r["tags"] or "[]")
        return rows

    @staticmethod
    def _today_start():
        t = time.localtime()
        return int(time.mktime((t.tm_year, t.tm_mon, t.tm_mday, 0, 0, 0, 0, 0, -1)))

    def ai_today_count(self):
        """今天 0 点以来后台调用 AI 的次数（判断 / 看图 / 生图替换，不含设置页测试）。"""
        with self.lock:
            return self.db.execute(
                "SELECT COUNT(*) FROM ai_calls WHERE ts>=? AND kind IN ('judge','vision','edit')",
                (self._today_start(),),
            ).fetchone()[0]

    def nai_auto_today_count(self):
        """今天 0 点以来自动生图成功的张数（手动生成不计入）。"""
        with self.lock:
            return self.db.execute(
                "SELECT COUNT(*) FROM nai_calls WHERE ts>=? AND auto=1 AND ok=1",
                (self._today_start(),),
            ).fetchone()[0]

    def stats(self):
        with self.lock:
            q = lambda s: self.db.execute(s).fetchone()[0]
            return {
                "messages": self.msg_count,
                "prompts": q("SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1"),
                "today": q(
                    "SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1 "
                    "AND COALESCE(ts,captured_at) >= CAST(strftime('%s','now','localtime','start of day','utc') AS INTEGER)"
                ),
                "fav": q("SELECT COUNT(DISTINCT text_hash) FROM messages WHERE is_prompt=1 AND fav=1"),
                "ai_pending": q("SELECT COUNT(*) FROM messages WHERE ai_state='pending'"),
            }

    def chats_with_prompts(self):
        with self.lock:
            rows = self.db.execute(
                "SELECT chat, COUNT(DISTINCT text_hash) c FROM messages WHERE is_prompt=1 GROUP BY chat ORDER BY c DESC"
            ).fetchall()
        return [{"chat": r[0], "count": r[1]} for r in rows]

