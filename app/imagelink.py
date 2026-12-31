"""把“群友贴的提示词”和“他前面发的那张图”对上，并把图存下来。

两步：
1. 图片消息 ↔ QQ 缓存文件：图片消息的发送时间精确到秒（消息编号里带着），QQ 收到图会在同一时刻写进缓存；
   再用窗口里这张图的显示比例去比对缓存文件的宽高，每个缓存文件只分给一条消息。
2. 提示词 ↔ 图片消息：同一个群、同一个人、贴提示词之前不久发的图（常见流程：发图 → 群友问 kkt → 再贴提示词）。
   找不到就标成“没有对应的图”，不硬凑。

核对：如果存下来的是带生成参数的原图（PNG 里写着提示词），就拿它和贴出来的提示词比一比，对得上就标成“元数据吻合”（确定无误）；
附近还有别的原图更吻合的话就换成那张。这里只用元数据来核对，不另外收提示词（那是 扣扣米原图检索器 的事）。
"""
import json
import logging
import os
import re
import shutil
import time
from functools import lru_cache

import imgmeta
import untangle
from qqcache import png_text_prompt, text_similarity

log = logging.getLogger("imagelink")

AR_TOL = 0.025        # 显示比例和文件比例最多差 2.5%
WINDOW = (-5, 180)    # 缓存文件出现时间：发图前 5 秒 ~ 发图后 3 分钟
SOURCE_WITHIN = 3 * 3600   # 提示词之前 3 小时内发的图
CHAIN_WITHIN = 24 * 3600   # 顺着引用找时，往前最多找 24 小时

# 群友追问提示词/原图的说法（kkt = 看看提示词，kko = 看看原图）
ASK_RE = re.compile(
    r"(?<![a-z])(kkt\w*|kko\w*|kky\w*|kkc|kkh\w*|kkp|kksk|kk+|tag|tags|prompt)(?![a-z])|"
    r"有词|求词|球词|求tag|求提示词|球提示词|求原图|求画风|求画师|"
    r"看看提示词|看看原图|看看词|提示词呢|词呢|咒语|参数|跑跑|分享下|发下词", re.I)
# 仅在短消息（去掉 @ 和 [表情] 等占位后 <= 20 字）里认的极简求词写法（k / kt / 看看 / 康康等）
ASK_SHORT_RE = re.compile(
    r"(?<![a-z0-9])(k|kt)(?![a-z0-9])|"
    r"^(?:看看|康康|看下|看一下|瞅瞅|求一个|求个|求下|发下|发一下|原图|画风|画师)[!！?？~～.。啊呀嘛呢吧啦]*$", re.I)


def is_ask(text):
    """判断一条消息或被引用内容是不是在求提示词/原图。"""
    if not text:
        return False
    if ASK_RE.search(text):
        return True
    s = re.sub(r"\[[^\[\]\n]{1,30}\]|@\S+", " ", text).strip()
    return 0 < len(s) <= 20 and bool(ASK_SHORT_RE.search(s))


def _extract_at_names(text):
    """提取引用/正文里的 @昵称（如 '@冥独 kkt' -> ['冥独']）。"""
    return [m.group(1) for m in re.finditer(r"@([^\s@]+)", text or "") if m.group(1)]


def _ask_targets(row):
    """一条求词消息明确指向的对象（被引用的人、@ 提到的人）。"""
    out = []
    rs = (row.get("reply_sender") or "").strip()
    if rs:
        out.append(rs)
    raw_m = row.get("mentions")
    if raw_m:
        try:
            ms = json.loads(raw_m) if isinstance(raw_m, str) else list(raw_m)
        except ValueError:
            ms = []
        for x in ms:
            s = str(x or "").strip()
            if s and s not in out:
                out.append(s)
    for x in _extract_at_names(row.get("text")):
        if x not in out:
            out.append(x)
    return out


def _target_matches(name, targets):
    """判断昵称是否命中目标列表（兼容带空格群昵称被 @ 截断的情况）。"""
    nl = (name or "").strip().lower()
    if not nl or not targets:
        return False
    for t in targets:
        tl = (t or "").strip().lower()
        if not tl:
            continue
        if nl == tl or (min(len(nl), len(tl)) >= 2 and (tl.startswith(nl) or nl.startswith(tl))):
            return True
    return False


def _norm(t):
    t = re.sub(r"@\S+", "", t or "")
    for x in ("[图片]", "[表情]", "[动画表情]", "[视频]"):
        t = t.replace(x, "")
    return re.sub(r"\s+", "", t).lower()


def _ts(m):
    return m.get("ts") or m.get("captured_at") or 0


def _ar(d):
    return d[0] / d[1] if d and d[0] and d[1] else None


@lru_cache(maxsize=1024)
def _animated_file(path, size, mtime_ns):
    """同一份缓存只读一次帧信息，文件写完或切换原图后重新检查。"""
    from PIL import Image
    with Image.open(path) as im:
        return untangle.is_animated(im)


class ImageLinker:
    def __init__(self, store, cache, data_dir):
        import paths
        self.store = store
        self.cache = cache
        self.img_dir = paths.images_dir(data_dir)
        os.makedirs(self.img_dir, exist_ok=True)
        self.plain_dir = paths.restored_dir(data_dir)      # 打乱过的图，还原后的那份放这里（原图不动）
        self.status = {"matched": 0, "linked": 0, "last": 0}

    # ------------------------------------------------ 第 1 步：图片消息 ↔ 缓存文件
    def match(self):
        now = time.time()
        db, lock = self.store.db, self.store.lock
        with lock:
            pending = [dict(r) for r in db.execute(
                "SELECT id, ts, captured_at, imgs, acct FROM messages WHERE imgs IS NOT NULL AND img_md5 IS NULL AND captured_at>?",
                (now - 1800,))]
            if not pending:
                return
            used = {}            # md5 -> 分给了哪些 QQ 号的消息。两个号各自收到同一张图，可以各配各的
            for v, a in db.execute("SELECT img_md5, acct FROM messages WHERE img_md5 IS NOT NULL AND captured_at>?", (now - 86400,)):
                try:
                    for x in json.loads(v):
                        if x:
                            used.setdefault(x, set()).add(a or "")
                except ValueError:
                    pass

        def taken_by(book, md5, acct):       # 有一边不知道是哪个号：保守一点，算已经分出去了
            return md5 in book and (not acct or "" in book[md5] or acct in book[md5])
        pairs = []
        for r in pending:
            t = r["ts"] or r["captured_at"]
            dims = json.loads(r["imgs"])
            acct = r["acct"] or ""
            cands = self.cache.candidates(t + WINDOW[0], t + WINDOW[1], acct)      # 只在读到这条消息的那个 QQ 号收到的图里找
            for k, d in enumerate(dims):
                for ct, md5 in cands:
                    if taken_by(used, md5, acct):
                        continue
                    sz = self.cache.size_of(md5)
                    if d and d[0] > 20 and d[1] > 20 and sz and sz[1]:
                        ear, far = d[0] / d[1], sz[0] / sz[1]
                        ard = abs(far - ear) / ear
                        if ard > AR_TOL:
                            continue
                    else:
                        ard = AR_TOL      # 比例不知道：只靠时间，代价高一点
                    pairs.append((ard * 50 + abs(ct - t) / 20, r["id"], k, md5, acct))
        pairs.sort()
        taken, used_now = {}, {}
        for cost, rid, k, md5, acct in pairs:
            if (rid, k) in taken or taken_by(used_now, md5, acct):
                continue
            taken[(rid, k)] = md5
            used_now.setdefault(md5, set()).add(acct)
        for r in pending:
            n = len(json.loads(r["imgs"]))
            got = [taken.get((r["id"], k)) for k in range(n)]
            age = now - r["captured_at"]
            # 等一会儿再定（晚到的缓存文件也有机会），最多等 4 分钟
            if (all(got) and age >= 30) or age >= 240:
                self.store.update(r["id"], img_md5=json.dumps(got))
                self.status["matched"] += sum(1 for g in got if g)

    # ------------------------------------------------ 第 2 步：提示词 ↔ 前面那张图
    def link(self):
        now = time.time()
        db, lock = self.store.db, self.store.lock
        with lock:
            prompts = [dict(r) for r in db.execute(
                """SELECT id, chat, sender, ts, captured_at, text, imgs, img_md5, src_state,
                          reply, reply_sender, reply_text, reply_imgs, mentions FROM messages
                   WHERE is_prompt=1 AND kind<>'deleted' AND (src_state IS NULL OR src_state='wait') LIMIT 50""")]
        for p in prompts:
            try:
                self._link_one(p, now)
            except Exception:
                log.exception("关联图片出错")
        self.status["last"] = now

    def _q(self, sql, args):
        with self.store.lock:
            return [dict(r) for r in self.store.db.execute(sql, args)]

    @staticmethod
    def _reply_parts(m):
        """被引用的人、被引用的内容、被引用的图（缩略图宽高）。旧消息没分开记，按第一个 @ 拆。"""
        rs, rt = m.get("reply_sender"), m.get("reply_text")
        if not rs and m.get("reply"):
            r = m["reply"]
            i = r.find("@")
            if i > 0:
                rs, rt = r[:i], r[i:]
        imgs = json.loads(m["reply_imgs"]) if m.get("reply_imgs") else []
        return rs, rt, imgs

    def _image_msg_of(self, chat, sender, before_id, before_ts, within, ar=None):
        """只选一条图片消息。优先找引用比例吻合的，否则取最近一条。"""
        rows = self._q(
            """SELECT id, ts, captured_at, imgs, img_md5, text, acct FROM messages
               WHERE chat=? AND sender=? AND id<? AND kind<>'deleted' AND text LIKE '%[图片]%'
                 AND COALESCE(ts, captured_at)>=? ORDER BY id DESC LIMIT ?""",
            (chat, sender, before_id, before_ts - within, 30 if ar else 1))
        if ar:
            for r in rows:
                for index, d in enumerate(json.loads(r["imgs"] or "[]")):
                    a = _ar(d)
                    if a and abs(a - ar) / ar < 0.06:
                        # 同一条消息也可能含多张图，记下命中的是哪张。
                        r["quoted_index"] = index
                        return r
        return rows[0] if rows else None

    def _find_quoted(self, chat, sender, text, before_id, before_ts, prefer_target=""):
        """找被引用的那条消息：同一个群、那个人、之前 24 小时内、内容对得上（QQ 的引用里不带消息编号）。
        当同一个人发了多条相同追问（如先后向不同人发 kkt）时，优先按引用里的 @对象 与当前回复者消歧，避免张冠李戴。"""
        nt = _norm(text)
        if not nt:
            return None
        cands = []
        for r in self._q(
                """SELECT * FROM messages WHERE chat=? AND sender=? AND id<? AND kind<>'deleted'
                   AND COALESCE(ts, captured_at)>=? ORDER BY id DESC LIMIT 80""",
                (chat, sender, before_id, before_ts - CHAIN_WITHIN)):
            n = _norm(r["text"])
            if n and (n == nt or (len(nt) >= 4 and (nt in n or n in nt))):
                cands.append(r)
        if not cands:
            return None
        at_names = _extract_at_names(text)
        if at_names:
            # 引用内容明确写了 @某人（如 '@冥独 kkt'）：必须优先匹配指向此人的那条，绝不误用明确指向别人的那条
            for r in cands:
                tgts = _ask_targets(r)
                if any(_target_matches(a, tgts) for a in at_names):
                    return r
            for r in cands:
                if not _ask_targets(r):
                    return r
            return None
        if prefer_target:
            for r in cands:
                if _target_matches(prefer_target, _ask_targets(r)):
                    return r
        return cands[0]

    def _source_msg(self, p):
        """返回 (图片消息, 怎么找到的, 补充信息)。"""
        rs, rt, rimgs = self._reply_parts(p)
        pt = _ts(p)
        # ① 提示词直接引用了一张图
        if rs and rimgs:
            got = self._image_msg_of(p["chat"], rs, p["id"], pt, CHAIN_WITHIN, _ar(rimgs[0]))
            if got:
                return got, "quote", {"poster": rs}
        # ② 提示词引用了别人的追问（kkt 之类），顺着追问往上找
        if rs and rt:
            q = self._find_quoted(p["chat"], rs, rt, p["id"], pt, prefer_target=p.get("sender") or "")
            if q:
                qs, qt, qimgs = self._reply_parts(q)
                extra = {"asker": rs, "ask": (q.get("text") or rt)[:30]}
                if qs and qimgs:
                    got = self._image_msg_of(p["chat"], qs, q["id"], _ts(q), CHAIN_WITHIN, _ar(qimgs[0]))
                    if got:
                        return got, "chain", {**extra, "poster": qs}
                if is_ask(q.get("text") or rt or ""):
                    got = self._image_msg_of(p["chat"], p["sender"], q["id"], _ts(q), CHAIN_WITHIN)
                    if got:
                        return got, "ask", {**extra, "poster": p["sender"]}
        # ②-b 没有正式引用，但 @ 了刚求过词的群友：顺着那条求词追图
        if not rs and p.get("mentions"):
            try:
                mentions = json.loads(p["mentions"]) if isinstance(p["mentions"], str) else list(p["mentions"])
            except ValueError:
                mentions = []
            q = self.store.recent_ask_by(p["chat"], mentions, before_ts=pt, within=1800, before_id=p["id"],
                                         prefer_target=p.get("sender") or "")
            if q:
                qs, qt, qimgs = self._reply_parts(q)
                extra = {"asker": q["sender"], "ask": (q.get("text") or "")[:30]}
                if qs and qimgs:
                    got = self._image_msg_of(p["chat"], qs, q["id"], _ts(q), CHAIN_WITHIN, _ar(qimgs[0]))
                    if got:
                        return got, "at_chain", {**extra, "poster": qs}
                if q.get("mentions"):
                    try:
                        q_mentions = json.loads(q["mentions"]) if isinstance(q["mentions"], str) else list(q["mentions"])
                    except ValueError:
                        q_mentions = []
                    for poster in q_mentions:
                        if poster and poster != q["sender"]:
                            got = self._image_msg_of(p["chat"], poster, q["id"], _ts(q), SOURCE_WITHIN)
                            if got:
                                return got, "at_mention", {**extra, "poster": poster}
                got = self._image_msg_of(p["chat"], p["sender"], q["id"], _ts(q), CHAIN_WITHIN)
                if got:
                    return got, "at_ask", {**extra, "poster": p["sender"]}
        # ③ 默认：同一个人在这条提示词之前发的图（含这条消息自己带的图）
        got = self._image_msg_of(p["chat"], p["sender"], p["id"] + 1, pt, SOURCE_WITHIN)
        return got, "sender", {"poster": p["sender"]}

    def _link_one(self, p, now):
        src, via, extra = self._source_msg(p)
        if not src:
            self.store.update(p["id"], src_state="none")
            return
        t0, acct = _ts(src), src["acct"] or ""
        md5s, how = [], "shape"
        if src["img_md5"]:
            matches = json.loads(src["img_md5"])
            index = src.get("quoted_index")
            if index is not None and index < len(matches):
                matches.insert(0, matches.pop(index))
            md5s = [m for m in matches if m]
        elif src["imgs"]:
            if now - p["captured_at"] < 600:
                self.store.update(p["id"], src_state="wait")
                return
        else:
            # 旧消息没有比例信息，只在时间上唯一时才认。
            c = self.cache.candidates(t0 - 3, t0 + 30, acct)
            if len(c) == 1:
                md5s = [c[0][1]]
                how = "time"
        # 用原图里的生成参数核对；附近有更吻合的原图就换成它
        best, best_sim = None, 0.0
        pool = dict.fromkeys(md5s + [m for _, m in self.cache.candidates(t0 - 5, t0 + 300, acct)])
        for md5 in pool:
            f = self.cache.files.get(md5)
            if not f or not f.get("ori") or not f["ori"].lower().endswith(".png"):
                continue
            sim = text_similarity(png_text_prompt(f["ori"]), p["text"])
            if sim >= 0.5 and sim > best_sim and self._animated(md5) is False:
                best, best_sim = md5, sim
        if best:
            md5s = [best] + [m for m in md5s if m != best]
        # 动图占用对应的消息位置，但不收录。按优先级存好第一张静图就停止。
        saved = next((m for m in md5s if self.save(m)), None)
        if not saved:
            wait = now - p["captured_at"] < 600 and any(self._animated(m) is not True for m in md5s)
            self.store.update(p["id"], src_state="wait" if wait else "none")
            return
        if saved == best:
            how = "meta"
        info = {"md5s": [saved], "how": how, "via": via, "from": src["id"],
                "sender": extra.get("poster") or p["sender"], "ts": t0,
                **{k: v for k, v in extra.items() if k in ("asker", "ask")}}
        if not (self.cache.files.get(saved) or {}).get("ori"):
            info["thumb"] = True
        self.store.update(p["id"], src=json.dumps(info, ensure_ascii=False), src_state="linked")
        self.status["linked"] += 1
        log.info("提示词 #%s 对上了图 %s（%s / %s）", p["id"], saved[:8], via, how)

    # ------------------------------------------------ 存图
    def saved_path(self, md5):
        for ext in (".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"):
            p = os.path.join(self.img_dir, md5 + ext)
            if os.path.exists(p):
                return p
        return None

    def plain_path(self, md5):
        """打乱过的图还原后的那份；没有返回 None。"""
        p = os.path.join(self.plain_dir, md5 + ".png")
        return p if os.path.exists(p) else None

    def shown_path(self, md5, plain):
        """页面上要显示的那份。plain：要还原后的。"""
        return (plain and self.plain_path(md5)) or self.saved_path(md5) or self.cache.best_path(md5)

    def _copies(self, md5, path):
        f = self.cache.files.get(md5) or {}
        return list(dict.fromkeys(p for p in (f.get("ori"), path, *(f.get("thumbs") or [])) if p))

    def _animated(self, md5):
        """只要有一份是动图，就不能用静态缩略图代替。文件还没写好时返回 None。"""
        checked = False
        for path in self._copies(md5, self.saved_path(md5)):
            try:
                st = os.stat(path)
                if _animated_file(path, st.st_size, st.st_mtime_ns):
                    return True
                checked = True
            except FileNotFoundError:
                continue
            except Exception:
                return None
        return False if checked else None

    def vision_image(self, md5):
        """看图专用。独立于页面的「不还原」选择，也不依赖后台扫描已完成。"""
        if self._animated(md5) is not False:
            return None
        plain = self.plain_path(md5)
        if plain:
            with open(plain, "rb") as f:
                return f.read()
        # 只发送检查过的这份内容。后台可能正用原图替换缩略图，不能检查后再按路径重读。
        original = None
        for content in untangle.candidates(self._copies(md5, self.saved_path(md5)), for_vision=True):
            if original is None:
                original = content
            png = untangle.restore(content, strict=True)
            if png:
                return png
        if self.store.img_meta.get(md5, ("", "", 0))[2]:
            # 已识别为混淆图，但还原副本丢失且本次没能恢复。不能退回混淆原图。
            return None
        return original

    def save(self, md5):
        if self._animated(md5) is not False:
            return False
        if self.saved_path(md5):
            return True
        src = self.cache.best_path(md5)
        if not src:
            return False
        ext = os.path.splitext(src)[1].lower() or ".jpg"
        try:
            shutil.copy2(src, os.path.join(self.img_dir, md5 + ext))
            return True
        except OSError:
            return False

    def _skip_animated_thumb(self, md5):
        """原图晚到才发现是动图。撤下本版临时配上的静态缩略图，重新选同条消息里的静图。"""
        with self.store.lock:
            rows = self.store.db.execute(
                "SELECT id, src FROM messages WHERE src_state IN ('linked','off') AND instr(src,?)>0", (md5,)
            ).fetchall()
            for rid, raw in rows:
                src = json.loads(raw)
                if src.get("thumb") and (md5 in src["md5s"] or any(o["m"] == md5 for o in src.get("off", []))):
                    self.store.update(rid, src=None, src_state="wait")

    def upgrade(self):
        """先存的是缩略图、后来 QQ 下载了原图（比如有人点开了）：换成原图。每 5 分钟看一次。"""
        if time.time() - self.status.get("upgraded_at", 0) < 300:
            return
        self.status["upgraded_at"] = time.time()
        try:
            names = os.listdir(self.img_dir)
        except OSError:
            return
        for name in names:
            md5, ext = os.path.splitext(name)
            f = self.cache.files.get(md5)
            if not f or not f.get("ori") or not os.path.exists(f["ori"]):
                continue
            cur = os.path.join(self.img_dir, name)
            try:
                animated = self._animated(md5)
                if animated:
                    self._skip_animated_thumb(md5)
                if animated is not False:
                    continue
                if os.path.getsize(f["ori"]) <= os.path.getsize(cur):
                    continue
                new = os.path.join(self.img_dir, md5 + (os.path.splitext(f["ori"])[1].lower() or ext))
                shutil.copy2(f["ori"], new)
                if new != cur:
                    os.remove(cur)
                log.info("图 %s 换成了原图", md5[:8])
            except OSError:
                pass

    # ------------------------------------------------ 看存下来的图带不带生图元数据、是不是打乱过的
    def _untangle(self, md5, path, source, was):
        """打乱过的图：还原一份另存，元数据从还原后的图里读。返回 (元数据来源, mix)。"""
        png = untangle.restore_best(self._copies(md5, path))
        if png:
            found = (imgmeta.read_meta(png) or {}).get("source", "none").replace("none", "")
            if source and not found and not was:  # 避免改变之前已确认的混淆标记
                return source, 0
            os.makedirs(self.plain_dir, exist_ok=True)
            out = os.path.join(self.plain_dir, md5 + ".png")
            with open(out + ".tmp", "wb") as w:
                w.write(png)
            os.replace(out + ".tmp", out)
            log.info("图 %s 是打乱过的，已还原", md5[:8])
        elif was:
            # 副本丢失也保留混淆标记，防止看图时把混淆原图当普通图发出去。
            plain = self.plain_path(md5)
            found = imgmeta.has_meta(plain) if plain else source
        else:
            return source, 0
        return (source, 2) if was == 2 else (found, 1)

    def set_plain(self, md5, on):
        """大图里点「不还原 / 解混淆」。返回换了没有。"""
        path = self.plain_path(md5) if on else self.saved_path(md5)
        old = self.store.img_meta.get(md5)
        if not path or not old or not old[2]:
            return False
        if self.store.set_img_meta(md5, old[0], imgmeta.has_meta(path), 1 if on else 2):
            with self.store.lock:
                self.store.version["prompts"] += 1
        return True

    def scan_meta(self):
        """每张只看一次；换成了原图、或者读法更新了才重看。一轮最多看几秒，剩下的下一轮接着看。"""
        changed, t0, ver = 0, time.time(), f"{imgmeta.VERSION}.{untangle.version()}"
        with os.scandir(self.img_dir) as it:
            files = [(e.name, e.path, e.stat()) for e in it if e.is_file()]
        for name, path, st in files:
            md5 = os.path.splitext(name)[0]
            sig = f"{ver}:{st.st_size}:{int(st.st_mtime)}"
            old = self.store.img_meta.get(md5, ("", "", 0))
            if old[0] == sig:
                continue
            if time.time() - t0 > 4:
                break
            mix = old[2]
            try:
                source, mix = self._untangle(md5, path, imgmeta.has_meta(path), old[2])
            except OSError:
                continue                 # 正在被占用：下一轮再看
            except Exception:
                log.exception("读元数据出错：%s", name)
                source = ""
            changed += self.store.set_img_meta(md5, sig, source, mix)
        if changed:
            with self.store.lock:
                self.store.version["prompts"] += 1      # 让页面把角标画出来

    def run_once(self):
        self.cache.scan()
        self.match()
        self.link()
        self.upgrade()
        self.scan_meta()
