"""AI 只核对图文关联。明确无关才移出卡片，拒答保留，详情里能放回去。

设置里默认关着。打开后只管新收到的提示词：
- 图里自带生成参数、和提示词对得上的，直接算对，不问 AI
- 提示词里有成人内容的跳过，图不发给 AI，照旧放在卡片上
- 动图跳过。其余的先检查混淆，必要时还原，再缩小到最长 512 发送
结果记在 messages.src 里：chk = 看过了；off = [{"m": 图的 MD5, "why": 移出原因}]。
"""
import io
import json
import logging
import re
import time

log = logging.getLogger("imgcheck")

SIZE = 512          # 发给 AI 的图最长边：够认出画的是什么，一张约 250 token
MAX_IMAGES = 10     # 一次最多送几张
MAX_TRIES = 2       # 同一张图失败这么多次就不再试，图照旧放着

ADULT = re.compile(
    r"(?<![a-z0-9])(?:nsfw|r-?18|nude|nudity|naked|topless|bottomless|nipples?|areolae?|pussy|vagina\w*|vulva|clitoris|penis\w*|cock|dick|testicles|"
    r"anus|anal|cum\w*|semen|sex|sexual|sexually|hetero|fellatio|blow ?job|hand ?job|paizuri|cunnilingus|masturbat\w*|fingering|orgasm|ahegao|"
    r"creampie|bukkake|gangbang|futanari|futa|dildo|vibrator|sex toy|bondage|bdsm|rape|penetration|missionary|doggystyle|cowgirl position|"
    r"spread legs|spread pussy|pubic hair|cameltoe|uncensored|censored|mosaic censoring|explicit|erotic|hentai|porn\w*|lewd|loli\w*|shota\w*|"
    r"breasts out|breast sucking|grabbing (?:own )?breasts?|no panties|no bra|pussy juice|see-through|undress\w*|topless male|tentacle sex)(?![a-z0-9])"
    r"|色情|涉黄|成人向|成人内容|裸体|全裸|半裸|赤裸|裸露|乳头|乳首|乳晕|露点|阴部|阴道|阴茎|小穴|肉棒|精液|射精|内射|中出|性交|性爱|做爱|口交|自慰|高潮|"
    r"调教|触手|捆绑|淫|情趣|走光|不穿内|没穿内|无码|萝莉|幼女|正太", re.I)


def is_adult(*texts):
    return any(ADULT.search(str(t or "").replace("_", " ")) for t in texts)


def local_only(row):
    return row.get("images_local") or is_adult(row.get("text"), row.get("title"), row.get("summary"), row.get("tags"))


def keep_local_images(row, fields):
    """文字复核或编辑后命中词表，保留原图。配图尚未完成时也记住不外发。"""
    if not local_only({**row, **fields}):
        return
    fields["images_local"] = 1
    src = json.loads(row.get("src") or "null")
    if not src or row.get("src_state") not in ("linked", "off"):
        return
    md5s = list(src.get("md5s") or [])
    for removed in src.pop("off", None) or []:
        if removed.get("m") and removed["m"] not in md5s:
            md5s.append(removed["m"])
    if md5s:
        src.update(md5s=md5s, chk=1)
        fields.update(src=json.dumps(src, ensure_ascii=False), src_state="linked")


def small_jpeg(src, size=SIZE):
    """只压缩静图。发送前再检查一次，禁止截取动图首帧。"""
    from PIL import Image, ImageOps
    from untangle import is_animated
    with Image.open(io.BytesIO(src) if isinstance(src, bytes) else src) as im:
        if is_animated(im):
            return None
        im = ImageOps.exif_transpose(im).convert("RGBA")
        bg = Image.new("RGB", im.size, (255, 255, 255))
        bg.paste(im, mask=im.split()[-1])
        k = size / max(bg.size)
        if k < 1:
            bg = bg.resize((max(1, round(bg.width * k)), max(1, round(bg.height * k))), Image.LANCZOS)
        out = io.BytesIO()
        bg.save(out, "JPEG", quality=85)
        return out.getvalue()


def test_items():
    """「测试一下」用的两张图：现画的简单图形，一张对得上、一张对不上。"""
    from PIL import Image, ImageDraw
    out = []
    for i, (shape, text) in enumerate((
            ("circle", "a single big red circle in the center, plain white background, flat vector poster, minimalist"),
            ("bars", "a fluffy orange cat sleeping on a sofa, cozy living room, warm afternoon light, detailed fur")), 1):
        im = Image.new("RGB", (320, 320), (255, 255, 255))
        d = ImageDraw.Draw(im)
        if shape == "circle":
            d.ellipse((70, 70, 250, 250), fill=(220, 30, 30))
        else:
            for n, w in enumerate((250, 180, 220, 120)):
                d.rectangle((30, 50 + n * 60, 30 + w, 74 + n * 60), fill=(50, 110, 220))
        b = io.BytesIO()
        im.save(b, "JPEG", quality=85)
        out.append({"id": i, "text": text, "image": b.getvalue()})
    return out


class ImageChecker:
    def __init__(self, store, linker, ai, settings):
        self.store, self.linker, self.ai, self.settings = store, linker, ai, settings
        self.next_look = self.pause_until = self.first_seen = 0
        self.fails = 0
        self.tries = {}         # 图 → 失败过几次

    def step(self):
        """AI 空闲时调用。真的问了一次 AI 才返回 True。"""
        now = time.time()
        if now < self.next_look or now < self.pause_until or not self.settings.get("ai_vision"):
            return False
        self.next_look = now + 5
        if not self.ai.can_see():
            return False
        jobs = self._waiting()
        if not jobs:
            self.first_seen = 0
            return False
        self.first_seen = self.first_seen or now
        batch = max(1, min(MAX_IMAGES, int(self.settings.get("ai_batch") or 6)))
        n = sum(len(j["ask"]) for j in jobs)
        if n < batch and now - self.first_seen < float(self.settings.get("ai_wait", 300) or 0):
            return False
        again = [j for j in jobs if any(self.tries.get(m) for m in j["ask"])]
        take, k = [], 0
        for j in (again[:1] or jobs):           # 失败过的单独再试一次，免得一张图连累别的
            if take and k + len(j["ask"]) > batch:
                break
            take.append(j)
            k += len(j["ask"])
        called = self._ask(take)
        self.first_seen = 0
        return called

    # ---- 挑出还没核对过、需要问 AI 的
    def _waiting(self):
        since = int(self.settings.get("ai_vision_since") or 0)
        with self.store.lock:
            rows = [dict(r) for r in self.store.db.execute(
                """SELECT id, text, text_hash, title, summary, tags, images_local, src FROM messages
                   WHERE is_prompt=1 AND src_state='linked' AND captured_at>=? AND COALESCE(ai_state,'')<>'pending'
                     AND src NOT LIKE '%"chk"%' ORDER BY id LIMIT 40""", (since,))]
        jobs, seen = [], set()
        protected = {r["text_hash"] for r in rows if local_only(r)}
        for r in rows:
            src = json.loads(r["src"])
            md5s = src.get("md5s") or []
            if (r["text_hash"], tuple(md5s)) in seen:       # 转发的同一条：跟着第一条的结果走
                continue
            seen.add((r["text_hash"], tuple(md5s)))
            if r["text_hash"] in protected:
                self._done(r, md5s, {})
                continue
            # 只核对卡片展示的那张群友图。旧版存下的其它图仅留在详情中。
            candidates = [] if src.get("how") == "meta" else md5s[:1]
            ask = [m for m in candidates if self.tries.get(m, 0) < MAX_TRIES]
            if ask:
                jobs.append({"row": r, "md5s": md5s, "ask": ask})
            else:
                self._done(r, md5s, {})
        return jobs

    @staticmethod
    def _same_params(content, text):
        """从真正用于看图的那份文件读参数，包括解混淆后才恢复的元数据。"""
        try:
            from imgmeta import read_meta
            from qqcache import text_similarity
            m = read_meta(content) or {}
            return text_similarity(str(m.get("positive") or ""), text) >= 0.5
        except Exception:
            return False

    # ---- 问 AI、记下结果
    def _ask(self, jobs):
        items, where = [], {}
        for j in jobs:
            r = j["row"]
            # 同一张卡片可能有多条转发记录，排队期间也可能刚被编辑。
            with self.store.lock:
                protected = self.store.db.execute(
                    "SELECT 1 FROM messages WHERE text_hash=? AND images_local=1 LIMIT 1", (r["text_hash"],)
                ).fetchone()
            if protected:
                continue
            for md5 in j["ask"]:
                try:
                    content = self.linker.vision_image(md5)
                    if not content or self._same_params(content, r["text"]):
                        continue
                    img = small_jpeg(content)
                    if not img:
                        continue
                except Exception as e:
                    log.info("读取或解混淆失败，图片只留在本地：%s（%s）", md5[:8], e)
                    continue
                i = len(items) + 1
                items.append({"id": i, "text": r["text"], "image": img})
                where[i] = (j, md5)
        got = {}
        if items:
            try:
                got = self.ai.check_images(items)
                self.fails = 0
            except Exception as e:
                self.fails += 1
                self.pause_until = time.time() + min(900, 20 * 2 ** self.fails)
                log.warning("AI 看图失败：%s", e)
                if not re.search(r"额度|余额|登录|连不上|\b(?:401|402|429|5\d\d)\b|limit|quota|timed? ?out", str(e), re.I):
                    for _, md5 in where.values():       # 不是额度、网络的问题：多半是这张图它不看
                        self.tries[md5] = self.tries.get(md5, 0) + 1
                return True
        off = 0
        for j in jobs:
            drop = {md5: "与提示词无关" for i, (jj, md5) in where.items()
                    if jj is j and i in got and got[i].get("related") is False}
            off += len(drop)
            self._done(j["row"], j["md5s"], drop)
        log.info("核对配图：看了 %d 张，%d 张和提示词不相关，没放进卡片", len(items), off)
        return bool(items)

    def _done(self, row, md5s, drop):
        for i in self.store.same_hash_ids(row["id"]):
            with self.store.lock:
                current = self.store.get(i)
                src = json.loads(current["src"]) if current and current["src"] else None
                if not src or current["src_state"] != "linked" or "chk" in src or src.get("md5s") != md5s:
                    continue
                src["chk"] = 1
                if drop and not local_only(current):
                    src["md5s"] = [m for m in md5s if m not in drop]
                    src["off"] = [{"m": m, "why": why} for m, why in drop.items()]
                self.store.update(i, src=json.dumps(src, ensure_ascii=False), src_state="linked" if src["md5s"] else "off")


def put_back(store, row_id, md5):
    """详情里点「放回卡片」。"""
    n = 0
    for i in store.same_hash_ids(row_id):
        with store.lock:
            r = store.db.execute("SELECT src FROM messages WHERE id=?", (i,)).fetchone()
        src = json.loads(r[0]) if r and r[0] else {}
        if not any(o["m"] == md5 for o in src.get("off") or []):
            continue
        src["off"] = [o for o in src["off"] if o["m"] != md5]
        # 放回的图片要出现在卡片上，旧图仍可从详情访问。
        src["md5s"] = [md5] + [m for m in src.get("md5s") or [] if m != md5]
        src["chk"] = 1
        store.update(i, src=json.dumps(src, ensure_ascii=False), src_state="linked")
        n += 1
    return n
