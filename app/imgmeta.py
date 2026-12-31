"""读图片里的生图元数据：用的模型、正向 / 负向提示词、角色词、LoRA、参数。

照着 扣扣米原图检索器 的读法改写（MetadataReader / MetadataClassify / MetaForeign / PromptDetail / StealthPng），认得：
· NovelAI（PNG 文字块、JPEG / WebP 的 EXIF、藏在像素里的隐写）
· ComfyUI（从主采样器往上找正向 / 负向和模型；只有界面格式的工作流也行）
· WebUI / Forge，以及 SwarmUI、Fooocus、InvokeAI、Draw Things、Easy Diffusion、Midjourney（统一整理成 WebUI 的写法再拆）

只读不写，也不联网。入口：read_meta(路径或图片内容) → 字典，source 为 "none" 就是没有元数据。
"""
import gzip
import html
import io
import json
import logging
import re
import struct
import zlib

log = logging.getLogger("imgmeta")

VERSION = 1                      # 读法改了就加 1：存下来的图会自动重新看一遍
MAX_SEG = 16 * 1024 * 1024
MAX_PIXELS = 120_000_000         # 隐写要解码整张图，太大的不看
RAW_LIMIT = 20000


# ============================================================ 小工具
class Chunks:
    """「名字 → 文字」，名字不分大小写（和 PNG 文字块一样用）。"""

    def __init__(self):
        self.m = {}

    def get(self, k):
        v = self.m.get(k.lower())
        return v[1] if v else ""

    def has(self, k):
        return k.lower() in self.m

    def set(self, k, v):
        self.m[k.lower()] = (k, v)

    def add(self, k, v):          # 已经有了就不动
        if not self.has(k):
            self.set(k, v)

    def items(self):
        return list(self.m.values())

    def __len__(self):
        return len(self.m)


def _s(v):
    """数字、文字 → 显示用的文字；列表和字典不算。"""
    if v is None or isinstance(v, (dict, list)):
        return ""
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, float):
        return str(int(v)) if v == int(v) and abs(v) < 1e15 else repr(v)
    v = str(v).strip()
    return "" if v == "null" else v


def _num(v):
    try:
        return float(_s(v))
    except ValueError:
        return None


def _path(d, *keys):
    for k in keys:
        if not isinstance(d, dict):
            return None
        d = d.get(k)
    return d


def _dict(v):
    return v if isinstance(v, dict) else {}


def _list(v):
    return v if isinstance(v, list) else []


def _first(*vals):
    for v in vals:
        v = _s(v)
        if v:
            return v
    return ""


def _text(b):
    try:
        return b.decode("utf-8")
    except UnicodeDecodeError:
        return b.decode("latin-1")


def _fix_escapes(s):
    """JSON 字符串里不合规的反斜杠（Danbooru 的 \\( 之类）再转义一次。"""
    return re.sub(r'\\(?:(["\\/bfnrt]|u[0-9a-fA-F]{4})|)', lambda m: m.group(0) if m.group(1) else "\\\\", s)


def _json(s):
    """尽量读懂的 JSON：允许字符串里直接换行、NaN；读不懂返回 None。"""
    s = (s or "").strip().strip("\0")
    if not s or s[0] not in "{[":
        return None
    for t in (s, _fix_escapes(s)):
        try:
            return json.loads(t, strict=False)
        except (ValueError, RecursionError):
            pass
    return None


def _json_objects(text, most=8):
    """从一段文字里把一个个 {…} 挑出来。"""
    out, i = [], 0
    while len(out) < most:
        a = text.find("{", i)
        if a < 0:
            break
        depth, end, ins = 0, -1, False
        for m in re.compile(r'\\.|["{}]', re.S).finditer(text, a):
            c = m.group(0)
            if ins:
                ins = c != '"'
            elif c == '"':
                ins = True
            elif c == "{":
                depth += 1
            elif c == "}":
                depth -= 1
                if not depth:
                    end = m.end()
                    break
        if end < 0:
            break
        out.append(text[a:end])
        i = end
    return out


# ============================================================ 从文件里取出文字
def _png_chunks(b):
    ch, exif, info = Chunks(), [], {"w": 0, "h": 0, "ctype": -1, "depth": 0}
    p = 8
    while p + 8 <= len(b):
        n, t = struct.unpack(">I4s", b[p:p + 8])
        p += 8
        if t == b"IEND" or p + n > len(b):
            break
        d = b[p:p + n] if t != b"IDAT" else b""
        p += n + 4
        if t == b"IHDR" and n == 13:
            info["w"], info["h"], info["depth"], info["ctype"] = struct.unpack(">IIBB", d[:10])
        elif t == b"eXIf" and n < MAX_SEG:
            exif.append(d)
        elif t in (b"tEXt", b"zTXt", b"iTXt") and n < MAX_SEG:
            try:
                k, rest = d.split(b"\0", 1)
                if t == b"zTXt":
                    rest = _inflate(rest[1:])
                elif t == b"iTXt":
                    comp = rest[0]
                    rest = rest[2:].split(b"\0", 2)[2]
                    if comp:
                        rest = _inflate(rest)
                if k and rest:
                    ch.set(k.decode("latin-1"), _text(rest))
            except (ValueError, IndexError, zlib.error):
                pass
    texts = _xmp_texts(ch.get("XML:com.adobe.xmp"))
    for k in ("Raw profile type exif", "Raw profile type APP1", "Raw profile type xmp"):   # ImageMagick 转存的
        raw = _raw_profile(ch.get(k))
        if raw:
            if raw[:4] == b"Exif" or raw[:2] in (b"II", b"MM"):
                exif.append(raw)
            else:
                texts += _xmp_texts(_text(raw))
    if exif or texts:
        for k, v in _from_exif(exif, texts).items():
            ch.add(k, v)
    _unescape(ch)
    return ch, info


def _inflate(b, wbits=15):
    return zlib.decompressobj(wbits).decompress(b, 64 * 1024 * 1024)   # 限制解出来的大小，防止异常文件


def _raw_profile(s):
    lines = s.strip("\n\r ").split("\n", 2)
    if len(lines) < 3 or not re.fullmatch(r"\s*[0-9]{1,9}\s*", lines[1]):
        return None
    try:
        b = bytes.fromhex(re.sub(r"[^0-9a-fA-F]", "", lines[2]))
    except ValueError:
        return None
    return b if len(b) >= int(lines[1]) else None


def _jpeg_chunks(b):
    exif, texts, ext, blob, p = [], [], {}, [], 2
    while p + 4 <= len(b):
        if b[p] != 0xFF:
            p += 1
            continue
        m = b[p + 1]
        if m == 0xFF:
            p += 1
            continue
        if m in (0xDA, 0xD9, 0x00):
            break
        if 0xD0 <= m <= 0xD7 or m == 0x01:
            p += 2
            continue
        n = struct.unpack(">H", b[p + 2:p + 4])[0]
        d = b[p + 4:p + 2 + n]
        if n < 2 or p + 2 + n > len(b):
            break
        p += 2 + n
        if not (0xE0 <= m <= 0xEF or m == 0xFE) or not d:
            continue
        t = d.decode("utf-8", "replace").replace("\0", "")
        if re.search(r'novelai|parameters|steps:|class_type|"nodes"', t, re.I):
            blob.append(t)
        if m == 0xE1 and d[:5] == b"Exif\0":
            exif.append(d)
        elif m == 0xE1 and d.startswith(b"http://ns.adobe.com/xap/1.0/"):
            texts += _xmp_texts(_text(d))
        elif m == 0xE1 and d.startswith(b"http://ns.adobe.com/xmp/extension/") and len(d) > 75:   # 超过 64KB 会拆成几段
            total, off = struct.unpack(">II", d[67:75])
            if total <= MAX_SEG and off + len(d) - 75 <= total:
                whole = ext.setdefault(d[35:67], bytearray(total))
                if len(whole) == total:
                    whole[off:off + len(d) - 75] = d[75:]
        elif m == 0xFE:
            texts.append(_text(d).rstrip("\0"))
    for whole in ext.values():
        texts += _xmp_texts(_text(bytes(whole)))
    return _from_exif(exif, texts), "\n".join(blob)


def _webp_chunks(b):
    exif, texts, blob, lossless, p = [], [], [], False, 12
    while p + 8 <= len(b):
        t, n = b[p:p + 4], struct.unpack("<I", b[p + 4:p + 8])[0]
        if p + 8 + n > len(b):
            break
        d = b[p + 8:p + 8 + n] if t in (b"EXIF", b"XMP ") else b""
        p += 8 + n + (n & 1)
        if t == b"VP8L":
            lossless = True
        elif d:
            blob.append(d.decode("utf-8", "replace").replace("\0", ""))
            if t == b"EXIF":
                exif.append(d)
            else:
                texts += _xmp_texts(_text(d))
    return _from_exif(exif, texts), "\n".join(blob), lossless


def _avif_chunks(b):
    """AVIF：EXIF 和 XMP 是原样放在文件里的，直接找它们的开头。"""
    exif = [b[m.start():m.start() + MAX_SEG] for m in re.finditer(rb"II\*\0|MM\0\*", b)][:20]
    texts = []
    for m in re.finditer(rb"<x:xmpmeta.*?</x:xmpmeta>", b, re.S):
        texts += _xmp_texts(_text(m.group(0)))
    return _from_exif(exif, texts)


_XMP_LI = re.compile(r"<rdf:li[^>]*>([^<]*)</rdf:li>")
_XMP_ATTR = re.compile(r'(?:UserComment|description|ImageDescription|parameters|prompt|workflow)="([^"]*)"', re.I)
_XMP_EL = re.compile(r"<(?:\w+:)?(?:UserComment|description|ImageDescription|parameters|prompt|workflow)\b[^>]*>([^<]+)</", re.I)


def _xmp_texts(x):
    return [html.unescape(m) for r in (_XMP_LI, _XMP_ATTR, _XMP_EL) for m in r.findall(x or "")]


# ---------------------------------------------- EXIF：只取文字类的标签
def _exif_tags(d, tags):
    base = 6 if d[:6] == b"Exif\0\0" else 0
    e = {b"II": "<", b"MM": ">"}.get(d[base:base + 2])
    if not e or len(d) < base + 8 or struct.unpack(e + "H", d[base + 2:base + 4])[0] != 42:
        return
    todo, seen = [struct.unpack(e + "I", d[base + 4:base + 8])[0]], set()
    while todo and len(seen) < 6:
        off = todo.pop()
        p = base + off
        if not off or off in seen or p + 2 > len(d):
            continue
        seen.add(off)
        cnt = struct.unpack(e + "H", d[p:p + 2])[0]
        if cnt > 512:
            continue
        for i in range(cnt):
            q = p + 2 + 12 * i
            if q + 12 > len(d):
                break
            tag, typ, n, val = struct.unpack(e + "HHII", d[q:q + 12])
            if tag == 0x8769:                     # Exif 子目录
                todo.append(val)
                continue
            size = n * {3: 2, 8: 2, 4: 4, 9: 4, 11: 4, 5: 8, 10: 8, 12: 8}.get(typ, 1)
            xp = 0x9C9B <= tag <= 0x9C9F
            if not 0 < size <= MAX_SEG or not (typ == 2 or tag == 0x9286 or xp or (typ in (1, 7) and tag in (0x010E, 0x0131, 0x010F, 0x0110))):
                continue
            a = q + 8 if size <= 4 else base + val
            raw = d[a:a + size]
            if len(raw) < size:
                continue
            t = _user_comment(raw, e) if tag == 0x9286 else raw[:len(raw) & ~1].decode("utf-16-le", "replace") if xp else _text(raw)
            t = t.rstrip("\0").strip()
            if t:
                tags.setdefault(tag, t)


def _user_comment(b, e):
    head, body = b[:8], b[8:]
    if head == b"ASCII\0\0\0":
        return _text(body)
    if head == b"UNICODE\0":
        return _utf16(body, e)
    if head == b"JIS\0\0\0\0\0":
        return body.decode("cp932", "replace")
    if head == b"\0" * 8:
        b = body
    if b[:3] == b"\xef\xbb\xbf":
        return _text(b[3:])
    if b[:2] in (b"\xff\xfe", b"\xfe\xff") or (len(b) >= 4 and b[:4096].count(0) * 4 >= len(b[:4096])):
        return _utf16(b, e)
    return _text(b)


def _utf16(b, e):
    b = b[:len(b) & ~1]
    if b[:2] == b"\xff\xfe":
        return b[2:].decode("utf-16-le", "replace")
    if b[:2] == b"\xfe\xff":
        return b[2:].decode("utf-16-be", "replace")
    even, odd = b[:8192:2].count(0), b[1:8192:2].count(0)
    if even > odd * 2:
        return b.decode("utf-16-be", "replace")
    if odd > even * 2:
        return b.decode("utf-16-le", "replace")
    be, le = b.decode("utf-16-be", "replace"), b.decode("utf-16-le", "replace")   # 全是中日文：两种都解，常见字多的那个对
    common = lambda s: len(re.findall(r"[\x20-\x7e\n\r\u3000-\u30ff\u4e00-\u9fff\uac00-\ud7af\uff00-\uffef]", s[:4096]))
    cb, cl = common(be), common(le)
    return (le if e == "<" else be) if cb == cl else be if cb > cl else le


def _from_exif(exif, texts):
    """EXIF / XMP / 注释里的文字 → 整理成和 PNG 文字块一样的名字。"""
    ch, tags, desc_used = Chunks(), {}, False
    for d in exif:
        try:
            _exif_tags(d, tags)
        except struct.error:
            pass
    for t in (0x9286, 0x9C9C, 0x010F, 0x0110, 0x010E, 0x9C9B, 0x9C9F, 0x013B, 0x8298):
        if t in tags and _absorb(tags[t], ch) and t == 0x010E:
            desc_used = True
    for t in texts:
        _absorb(t, ch)
    sw, title, desc = tags.get(0x0131, ""), tags.get(0x010D, ""), tags.get(0x010E, "")
    if sw and len(sw) < 300 and sw[0] != "{":
        ch.add("Software", sw)
    if title and len(title) < 300:
        ch.add("Title", title)
    if desc and not desc_used and desc[0] != "{" and "novelai" in (ch.get("Software") + ch.get("Source")).lower():
        ch.add("Description", desc)
    _unescape(ch)
    return ch


def _absorb(raw, ch):
    t = (raw or "").strip().strip("\0").strip()
    if len(t) < 2:
        return False
    forced = None
    m = re.match(r"\s*(prompt|workflow)\s*:\s*(?=\{)", t, re.I)      # ComfyUI 写进 EXIF 时带的前缀
    if m:
        forced, t = m.group(1).lower(), t[m.end():]
    got = False
    if t[0] == "{" or ("{" in t and re.search(r'class_type|"nodes"|"uc"', t)):
        for js in _json_objects(t):
            got |= _absorb_json(js, forced, ch)
        if got and t[0] == "{":
            return True
    if not ch.has("parameters") and "Steps:" in t and ("Sampler:" in t or "Seed:" in t):
        ch.set("parameters", t)
        return True
    return got


def _absorb_json(js, forced, ch):
    o = _json(js)
    if not isinstance(o, dict):
        return False
    if forced == "workflow" or ("nodes" in o and "links" in o):
        ch.add("workflow", js)
        return True
    if forced == "prompt" or any(isinstance(v, dict) and "class_type" in v for v in o.values()):
        ch.add("prompt", js)
        return True
    if ("Comment" in o or "Source" in o) and sum(k in o for k in ("Title", "Description", "Software", "Source", "Generation time", "Comment")) >= 2:
        _fill(ch, o)                                                 # NovelAI 的 WebP / JPEG：外面多包了一层
        return True
    f = _foreign_json(o)
    if f:
        ch.add("parameters", f[0])
        return True
    if "uc" in o or "v4_prompt" in o or ("prompt" in o and ("steps" in o or "sampler" in o or "scale" in o)):
        ch.add("Comment", js)
        return True
    return False


def _fill(ch, o):
    for k, v in o.items():
        if v is not None and k and not k.startswith("_"):
            ch.set(k, json.dumps(v, ensure_ascii=False) if isinstance(v, (dict, list)) else str(v))


def _unescape(ch):
    """整段文字被转义过（中文写成 \\u6700、换行写成 \\n）的解回来；提示词里正常的 \\( 不动。"""
    for k in ("Description", "parameters", "Comment"):
        v = ch.get(k)
        if "\\" not in v or (v.lstrip()[:1] in ("{", "[") and _json(v) is not None):
            continue
        nl = "\n" in v
        uni = v.isascii() and re.search(r"\\u(?!00[0-7])[0-9a-fA-F]{4}", v)
        if not uni and (nl or not re.search(r"\\n(Negative prompt:|Steps: )", v)):
            continue
        simple = {} if nl else {"n": "\n", "r": "", "t": "\t", '"': '"'}
        t = re.sub(r"\\(u[0-9a-fA-F]{4}|.)", lambda m: chr(int(m.group(1)[1:], 16)) if len(m.group(1)) == 5 else simple.get(m.group(1), m.group(0)), v, flags=re.S)
        ch.set(k, t.encode("utf-16", "surrogatepass").decode("utf-16", "replace"))


# ============================================================ 藏在像素里的（隐写）
_LSB = bytes(48 + (i & 1) for i in range(256))


def _stealth(data):
    """NovelAI 会把同一份信息再藏进透明通道（或 RGB）每个像素的最低位：从上到下、一列一列地放。"""
    from PIL import Image
    try:
        im = Image.open(io.BytesIO(data))
        w, h = im.size
        if im.mode not in ("RGBA", "RGB") or not 160 <= w * h <= MAX_PIXELS:
            return None
        im.load()
        for alpha in ((True, False) if im.mode == "RGBA" else (False,)):
            per = 1 if alpha else 3

            def read(start, nbytes):
                bits = nbytes * 8
                c0, c1 = start // (h * per), -(-(start + bits) // (h * per))
                if c1 > w:
                    return None
                part = im.crop((c0, 0, c1, h))
                part = part.getchannel("A") if alpha else part.convert("RGB")
                raw = part.transpose(Image.Transpose.TRANSPOSE).tobytes()[start - c0 * h * per:][:bits]
                return int(raw.translate(_LSB), 2).to_bytes(nbytes, "big")

            sig = read(0, 15)
            comp = {b"stealth_pngcomp": True, b"stealth_pnginfo": False} if alpha else {b"stealth_rgbcomp": True, b"stealth_rgbinfo": False}
            if sig not in comp:
                continue
            n = struct.unpack(">I", read(120, 4))[0] // 8
            body = read(152, n) if 0 < n <= 4 * 1024 * 1024 else None
            if not body:
                continue
            if comp[sig]:
                try:
                    body = _inflate(body, 31)
                except zlib.error:
                    body = _inflate(body)
            t = body.decode("utf-8", "replace").strip()
            ch, o = Chunks(), _json(t)
            if isinstance(o, dict):
                _fill(ch, o)
                _unescape(ch)
            else:
                ch.set("parameters", re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f]+", " ", t)[:4000])
            return ch
    except Exception:            # 图坏了、解不开：当作没有
        return None
    return None


# ============================================================ 模型名
_EXT = (".safetensors", ".ckpt", ".sft", ".pt", ".pth", ".bin", ".gguf")
_GENERIC = re.compile(r"^(?:models?|transformers?|diffusion_pytorch_model|diffusion_model|pytorch_model|unet|dit|turbo|base|main|checkpoint|ckpt|weights?|model[\-_.]fp16|.*-\d{5}-of-\d{5})$", re.I)
_GENERIC_DIR = re.compile(r"^(?:models?|diffusion_models|unets?|checkpoints?|transformers?|dit|stable-diffusion|comfyui|[a-z]:)$", re.I)


def _strip_ext(s):
    for e in _EXT:
        if s.lower().endswith(e) and len(s) > len(e):
            return s[:-len(e)]
    return s


def _name(raw):
    """文件名去掉路径和扩展名。"""
    return _strip_ext((raw or "").strip().strip("\"'").replace("/", "\\").rstrip("\\").split("\\")[-1]).strip()[:80]


def _model(raw):
    """主模型名；文件名是 model / turbo 这种通用名时带上上一级文件夹名。"""
    segs = [x for x in (raw or "").strip().strip("\"'").replace("/", "\\").split("\\") if x.strip()]
    if not segs:
        return ""
    last = _strip_ext(segs[-1]).strip()
    if _GENERIC.match(last):
        for seg in reversed(segs[:-1]):
            if not _GENERIC_DIR.match(seg.strip()):
                return f"{seg.strip()}/{last}"[:80]
    return last[:80]


def _model_in_text(t):
    m = re.search(r"(?:^|[,\r\n])[ \t]*Model[ \t]*:[ \t]*([^,\r\n]+)", t, re.I) or re.search(r'"model_name"\s*:\s*"([^"]+)"', t, re.I)
    if m:
        return _model(m.group(1))
    m = re.search(r'"type"\s*:\s*"checkpoint"[^{}]*?"modelName"\s*:\s*"([^"]+)"(?:[^{}]*?"modelVersionName"\s*:\s*"([^"]*)")?', t)   # Civitai 站内生成
    if m:
        return f"{m.group(1)} {m.group(2) or ''}".strip()[:80]
    return ""


def _not_main_model(name):
    """放大、检测、打标、控制网、语言模型这些不是出图的主模型。"""
    flat = re.sub(r"[^a-z0-9]", "", name.lower())
    if re.search(r"yolo|groundingdino|esrgan|seedvr|upscale|remacri|ultrasharp|swinir|vosr|nmkd|birefnet|rmbg|depthanything|dwpose|openpose|controlnet|lllite|"
                 r"ipadapter|clipvision|florence|wd14|tagger|joycaption|llava|gemma|huihui|segmentanything|^[24]x", flat):
        return True
    t = " " + re.sub(r"[^a-z0-9]+", " ", name.lower()) + " "
    if re.search(r" (sam|sam2|sr|segm|bbox|4x|llama) ", t):
        return True
    return bool(re.search(r"qwen", flat)) and bool(re.search(r"vl|instruct|qwen[23]\d*b", flat)) and not re.search(r"mage|edit", flat)


# ============================================================ 别的软件 → 统一整理成 WebUI 的写法
def _norm(o):
    out = {}
    for k, v in o.items():
        k = re.sub(r"[\W_]", "", str(k)).lower()
        if k:
            out.setdefault(k, v)
    return out


def _k(d, *names):
    for n in names:
        s = _s(d.get(n))
        if s and s != "None":
            return s
    return ""


def _name_of(v):
    if isinstance(v, str):
        return v.strip()
    if isinstance(v, dict):
        for n in ("model_name", "name", "key", "file", "path"):
            if _s(v.get(n)):
                return _s(v[n])
        for n in ("model", "lora"):
            if v.get(n):
                return _name_of(v[n])
    return ""


def _val(v):
    v = re.sub(r"[\r\n]", " ", v).strip()
    v = v[:400] + "…" if len(v) > 400 else v
    return '"' + v.replace("\\", "/").replace('"', "'") + '"' if re.search(r'[,":]', v) else v


def _loras_text(k):
    o = next((k[n] for n in ("loras", "lora", "uselora", "useloramodel") if n in k), None)
    if o is None:
        return ""
    w = next((k[n] for n in ("loraweights", "loraalpha") if n in k), [])
    w = [_s(x) for x in w] if isinstance(w, list) else [x.strip() for x in _s(w).split(",")]
    if not isinstance(o, list):
        o = [x.strip() for x in str(o).strip("[] ").split(",") if x.strip()] if isinstance(o, str) else []
    out = []
    for i, x in enumerate(o[:30]):
        weight = w[i] if i < len(w) else ""
        if isinstance(x, list):
            name, weight = _name_of(x[0]) if x else "", _s(x[1]) if len(x) > 1 else weight
        elif isinstance(x, dict):
            name, weight = _name_of(x), _s(x.get("weight")) or weight
        else:
            name = _name_of(x)
        if not name or name == "None":
            continue
        m = re.match(r"^(.+?):(-?[\d.]+)(?::-?[\d.]+)*$", name)
        if m:
            name, weight = m.group(1), weight or m.group(2)
        out.append(_model(name) + (f" {weight}" if weight else ""))
    return ", ".join(out)


def _flat(o, software):
    """一层的「名字: 值」→（WebUI 写法的文字, 模型名）；没有提示词返回 None。"""
    k = _norm(o)
    pos, neg = _k(k, "prompt", "positiveprompt"), _k(k, "negativeprompt")
    if not pos and not neg:
        return None
    model = next((x for x in (_name_of(k.get(n)) for n in ("basemodel", "model", "modelname", "sdmodel", "usestablediffusionmodel", "stablediffusionmodel", "modelweights")) if x), "")
    w, h = _k(k, "width"), _k(k, "height")
    size = f"{w}x{h}" if w and h else ""
    if not size:
        m = re.search(r"(\d{2,5})\D{1,4}(\d{2,5})", _k(k, "resolution", "size"))
        size = f"{m.group(1)}x{m.group(2)}" if m else ""
    strength = _k(k, "denoisingstrength", "strength", "promptstrength")
    vae = _k(k, "vae", "vaename", "usevaemodel", "vaemodel")
    styles = ", ".join(x for x in k["styles"] if isinstance(x, str)) if isinstance(k.get("styles"), list) else _k(k, "styles")
    line = ["Steps: " + _val(_k(k, "steps", "numinferencesteps", "samplingsteps") or "?")]
    for label, v in (
            ("Sampler", _k(k, "sampler", "samplername")), ("Schedule type", _k(k, "scheduler", "schedule", "scheduletype")),
            ("CFG scale", _k(k, "cfgscale", "cfg", "guidancescale", "scale")), ("Seed", _k(k, "seed")), ("Size", size), ("Model", _model(model)),
            ("Denoising strength", strength if 0 < (_num(strength) or 0) < 1 else ""), ("Clip skip", _k(k, "clipskip")),
            ("VAE", _model(vae) if vae and "default" not in vae.lower() else ""), ("LoRA", _loras_text(k)),
            ("Styles", re.sub(r"['\"]", "", styles.strip("[] "))), ("Performance", _k(k, "performance")), ("Software", software),
            ("Version", _k(k, "version", "swarmversion", "appversion"))):
        if v:
            line.append(f"{label}: {_val(v)}")
    return "\n".join(x for x in (pos, "Negative prompt: " + neg if neg else "", ", ".join(line)) if x), _model(model)


def _brackets(p):
    """InvokeAI 2.x：方括号里的是负面提示词。"""
    neg = [x.strip() for x in re.findall(r"\[([^\[\]]*)\]", p) if x.strip()]
    return (re.sub(r"\s*,(\s*,)+", ",", re.sub(r"\[[^\[\]]*\]", " ", p)).strip(" ,\n\r\t") if neg else p.strip()), ", ".join(neg)


def _foreign_json(o):
    if not isinstance(o, dict) or not o or "nodes" in o or "v4_prompt" in o:
        return None
    if isinstance(o.get("sui_image_params"), dict):
        return _flat(o["sui_image_params"], "SwarmUI")
    k = _norm(o)
    if isinstance(k.get("positiveprompt"), str):
        return _flat({**o, "prompt": k["positiveprompt"]}, "InvokeAI")
    im = o.get("image")
    if isinstance(im, dict) and "prompt" in im and ("modelweights" in k or "appid" in k):
        p = im["prompt"]
        if isinstance(p, list):
            p = _s(_dict(p[0] if p else None).get("prompt"))
        pos, neg = _brackets(_s(p))
        f = {**im, "prompt": pos, "negative_prompt": neg, "model": _s(o.get("model_weights"))}
        if im.get("type") != "img2img":
            f.pop("strength", None)
        return _flat(f, "InvokeAI")
    if isinstance(o.get("c"), str) and "prompt" not in o and ("model" in o or "sampler" in o) and ("steps" in o or "seed" in o):
        return _flat({**{a: b for a, b in o.items() if a not in ("c", "uc")}, "prompt": o["c"], "negative_prompt": _s(o.get("uc"))}, "Draw Things")
    if "uc" in o or any(isinstance(v, dict) and "class_type" in v for v in o.values()) or not isinstance(k.get("prompt"), str):
        return None
    if "basemodel" in k:
        return _flat(o, "SimpAI（Fooocus）" if "simpai" in _k(k, "version").lower() or "backendengine" in k else "Fooocus")
    if "usestablediffusionmodel" in k:
        return _flat(o, "Easy Diffusion")
    known = sum(n in k for n in ("negativeprompt", "steps", "numinferencesteps", "sampler", "samplername", "scheduler", "cfgscale", "cfg", "guidancescale", "seed", "width", "height"))
    return _flat(o, "") if known >= 3 else None


def _foreign(ch):
    """认得出是哪家软件写的 →（WebUI 写法的文字, 模型名）；认不出返回 None。"""
    for key in ("parameters", "sui_image_params", "invokeai_metadata", "sd-metadata", "Comment", "UserComment"):
        o = _json(ch.get(key)) if ch.get(key).lstrip()[:1] == "{" else None
        r = isinstance(o, dict) and (_flat(o, "SwarmUI") if key == "sui_image_params" else _foreign_json(o))
        if r:
            return r
    p = ch.get("prompt").strip()
    if p and p[0] != "{" and (ch.has("negative_prompt") or ch.has("Negative Prompt")):
        return _flat(dict(ch.items()), "Easy Diffusion" if ch.has("use_stable_diffusion_model") or ch.has("Stable Diffusion model") else "")
    m = re.match(r'^\s*"(.*)"\s*(-.*)?$', ch.get("Dream"), re.S)       # InvokeAI 2.x 的一行命令
    if m:
        f = {n: v for a, v in re.findall(r'(?:^|\s)-(\w)\s*([^\s"-][^\s"]*)', m.group(2) or "")
             for n in [{"s": "steps", "S": "seed", "W": "width", "H": "height", "C": "cfg_scale", "A": "sampler", "f": "strength"}.get(a)] if n}
        f["prompt"], f["negative_prompt"] = _brackets(m.group(1))
        return _flat(f, "InvokeAI")
    d = ch.get("Description")
    i = d.lower().find("job id:")
    if i > 0 and d[:i].strip():
        t = d[:i].strip()
        m = re.search(r"--(v|version|niji)\s+([\d.]+)", t, re.I)
        return t, "Midjourney" + ((" niji " if m.group(1).lower() == "niji" else " v") + m.group(2) if m else "")
    return None


# ============================================================ 各家的详细内容
_KEYS = {"steps": "步数", "sampler": "采样器", "schedule type": "调度器", "cfg scale": "CFG", "seed": "种子", "size": "尺寸", "model": "模型",
         "model hash": "模型哈希", "denoising strength": "重绘幅度", "clip skip": "Clip Skip", "hires upscale": "高清放大倍数", "hires upscaler": "高清放大算法",
         "hires steps": "高清步数", "vae hash": "VAE 哈希", "version": "版本", "software": "软件", "styles": "风格", "performance": "性能"}


class Out:
    def __init__(self):
        self.source, self.model, self.pos, self.neg = "none", "", "", ""
        self.chars, self.loras, self.params, self.gens = [], [], [], []

    def param(self, label, v):
        v = _s(v)
        if v and all(p[0] != label for p in self.params):
            self.params.append([label, v[:500]])

    def lora(self, name, weight=""):
        name = (name or "").strip()
        if name and all(x["name"].lower() != name.lower() for x in self.loras):
            self.loras.append({"name": name, "weight": _s(weight)})


def _a1111(text, d):
    text = (text or "").replace("\r\n", "\n").strip()
    if text[:1] == "{" and "\nSteps: " not in text:
        d.pos = text                        # 认不出的 JSON：原样显示
        return
    i = 0 if text.startswith("Steps: ") else text.rfind("\nSteps: ")
    head, line = (text[:i], text[i:].strip()) if i >= 0 else (text, "")
    j = 0 if head.startswith("Negative prompt:") else head.find("\nNegative prompt:")
    d.pos = (head[:j] if j >= 0 else head).strip()
    d.neg = head[j:].strip()[16:].strip() if j >= 0 else ""
    for k, v in re.findall(r'\s*([A-Za-z][\w \-/.()]{0,60}?)\s*:\s*("(?:\\.|[^\\"])*"|[^,]*)(?:,|$)', line[:20000]):
        v = v.strip()
        if len(v) >= 2 and v[0] == v[-1] == '"':
            v = v[1:-1].replace('\\"', '"')
        if v and v != "?":
            d.param(_KEYS.get(k.strip().lower(), k.strip()), v)


def _nai_model(ch, c):
    blank = lambda s: s.strip().lower() in ("", "novelai", "cleaned")
    src = ch.get("Source").strip()
    if not blank(src):
        return src[:80]
    if not blank(_s(c.get("source"))):
        return _s(c["source"])[:80]
    mn, mh = _s(c.get("model_name")), _s(c.get("model_hash"))
    if mn:
        return (f"{mn} {mh}" if mh and mh.lower() not in mn.lower() else mn)[:80]
    if not blank(_s(c.get("model"))):
        return _s(c["model"])[:80]
    if "v4_prompt" in c and not src:
        return "NovelAI V4+"
    sw = ch.get("Software").strip()
    return sw[:80] if "diffusion" in sw.lower() and "novelai" in sw.lower() else src or "NovelAI"


def _nai_cell(cc):
    c0 = _dict((_list(cc.get("centers")) or [None])[0])
    x, y = _num(c0.get("x")), _num(c0.get("y"))
    if x is None or y is None:
        return ""
    col, row = (max(0, min(4, round((v - 0.1) / 0.2))) for v in (x, y))
    cell = "ABCDE"[col] + str(row + 1)
    if abs(x - (0.1 + col * 0.2)) < 0.011 and abs(y - (0.1 + row * 0.2)) < 0.011:
        return cell
    return f"约 {cell}（x {x:.2f} · y {y:.2f}）"


def _novelai(ch, d):
    c = _json(ch.get("Comment"))
    c = c if isinstance(c, dict) else {}
    d.model = _nai_model(ch, c)
    d.pos = _first(_path(c, "v4_prompt", "caption", "base_caption"), c.get("prompt"), ch.get("Description"), ch.get("prompt"))
    d.neg = _first(_path(c, "v4_negative_prompt", "caption", "base_caption"), c.get("uc"), ch.get("uc"))
    neg = _list(_path(c, "v4_negative_prompt", "caption", "char_captions"))
    coords = _path(c, "v4_prompt", "use_coords") is True      # false = 官网的「AI 自动决定位置」，坐标只是默认值
    for i, pc in enumerate(_list(_path(c, "v4_prompt", "caption", "char_captions"))):
        pc = _dict(pc)
        d.chars.append({"prompt": _s(pc.get("char_caption")), "negative": _s(_dict(neg[i] if i < len(neg) else None).get("char_caption")),
                        "position": _nai_cell(pc) if coords else "AI 自动"})
    if _s(c.get("width")) and _s(c.get("height")):
        d.param("尺寸", f"{_s(c['width'])} × {_s(c['height'])}")
    for label, k in (("步数", "steps"), ("CFG", "scale"), ("CFG Rescale", "cfg_rescale"), ("采样器", "sampler"), ("噪声调度", "noise_schedule"), ("种子", "seed")):
        d.param(label, c.get(k))
    if c.get("sm") is True:
        d.param("SMEA", "SMEA + DYN" if c.get("sm_dyn") is True else "SMEA")
    _nai_gens(c, d)
    d.param("软件", ch.get("Software"))


def _nai_gens(c, d):
    """图生图 / 放大增强 / 局部重绘 / 精准参考 / Vibe：图里只写了用没用、强度多少，不写参考的是哪张图。"""
    def num(label, v):
        v = _num(v)
        return "" if v is None else f"{label} {round(v, 2):g}"

    dots = lambda *a: " · ".join(x for x in a if x)
    many = lambda a: a[0] if len(a) == 1 else f"{len(a)} 张：" + "；".join(f"{i + 1}) {x}" for i, x in enumerate(a))
    items = lambda k: [x for x in _list(c.get(k)) if x is not None]
    at = lambda a, i: a[i] if i < len(a) else None
    rt = _s(c.get("request_type")).lower()
    if "infill" in rt:
        o = c["img2img"] if isinstance(c.get("img2img"), dict) else c
        d.gens.append(["局部重绘", dots(num("强度", o.get("strength")), num("噪声", o.get("noise")))])
    elif "img2img" in rt:
        how = dots(num("强度", c.get("strength")), num("噪声", c.get("noise")))
        if c.get("upscaled_enhance") is True:
            w, h = _s(c.get("upscaled_width")), _s(c.get("upscaled_height"))
            d.gens.append(["放大增强", dots(how, f"放大到 {w} × {h}" if w and h else "")])
        else:
            d.gens.append(["图生图", how])
    st, de, s2 = items("director_reference_strengths"), items("director_reference_descriptions"), items("director_reference_secondary_strengths")
    n = max(len(st), len(de)) or max(len(items("director_references")), len(items("director_reference_images")))
    if n:
        kind = {"character": "角色", "style": "画风", "outfit": "服装", "costume": "服装", "clothing": "服装"}
        each = []
        for i in range(n):
            names = []
            for x in _s(_path(at(de, i), "caption", "base_caption")).split("&"):
                low, tail = x.strip().lower(), ""
                for suf, t in (("_mainoutfit", "（同一套服装）"), ("_anyoutfit", "（服装不限）")):
                    if low.endswith(suf):
                        low, tail = low[:-len(suf)], t
                names.append(kind[low] + tail if low in kind else x.strip())
            fid = _num(at(s2, i))
            each.append(dots(" + ".join(x for x in names if x), num("强度", at(st, i)), num("还原度", 1 - fid) if fid else ""))
        d.gens.append(["精准参考", many(each)])
    vs, vi = items("reference_strength_multiple"), items("reference_information_extracted_multiple")
    n = max(len(vs), len(vi), len(items("reference_image_multiple")))
    if n:
        d.gens.append(["Vibe Transfer", many([dots(num("强度", at(vs, i)), num("信息提取", at(vi, i))) for i in range(n)])])
    elif (_num(c.get("reference_strength")) or 0) > 0:
        d.gens.append(["Vibe Transfer", dots(num("强度", c["reference_strength"]), num("信息提取", c.get("reference_information_extracted")))])


# ============================================================ ComfyUI
_NO_TEXT = re.compile(r"clip|model|vae|mask|latent|upscale|control|image|^(samples|pixels|ipadapter|noise|sigmas|sampler|guider|unet)$")
_SIDE = re.compile(r"upscale|clip|vae|patch|sam|bbox|segm|control|ipadapter|style|lllite|llm|llama|birefnet|detector|vision|tagger|refiner|face")
_NO_MODEL = re.compile(r"^(positive|negative|samples|noise|sigmas|sampler|steps|cfg|denoise)$|conditioning|latent|image|pixels|mask|seed|text|prompt|string|width|height|guider|audio|context")
_LOADER_KEYS = {"ckpt_name", "unet_name", "base_ckpt_name", "checkpoint_name", "diffusion_model", "model_name", "model_path", "dit", "dit_name", "transformer",
                "gguf_name", "model_file", "ckpt", "model", "modelname", "unet", "base_model_name"}


def _inputs(n):
    return n["inputs"] if isinstance(n, dict) and isinstance(n.get("inputs"), dict) else None


def _ctype(n):
    return _s(n.get("class_type")) if isinstance(n, dict) else ""


def _link(v):
    if isinstance(v, list) and len(v) == 2 and v[0] is not None and re.fullmatch(r"[0-9]{1,6}", _s(v[1])):
        return _s(v[0]) or None
    return None


def _ordered(g):
    head = lambda k: str(k).split(":")[0]
    return sorted(g.items(), key=lambda kv: int(head(kv[0])) if re.fullmatch(r"[0-9]{1,15}", head(kv[0])) else 1 << 60)


def _is_sampler(n):
    i = _inputs(n)
    return i is not None and "sampler" in _ctype(n).lower() and any(k in i for k in ("positive", "guider", "pipe", "basic_pipe"))


def _reach(g):
    """「保存 / 预览图片」往上能走到的节点；没有这种节点就不限制。"""
    todo = [k for k, n in g.items() if _inputs(n) and re.search("save|preview", _ctype(n).lower()) and (_link(_inputs(n).get("images")) or _link(_inputs(n).get("image")))]
    if not todo:
        return None
    seen = set()
    while todo:
        k = todo.pop()
        if k not in seen:
            seen.add(k)
            todo += [x for x in map(_link, (_inputs(g.get(k)) or {}).values()) if x]
    return seen


def _samplers(g, reach):
    """采样器排队：第一轮出图的最前（条件不来自别的采样器、重绘幅度是 1），高清修复靠后，没接到输出的最后。"""
    out = []
    for k, n in _ordered(g):
        if not _is_sampler(n):
            continue
        i, r = _inputs(n), 0
        if _is_sampler(g.get(_link(i.get("positive")) or "")):
            r += 2
        dn, st = _num(i.get("denoise")), _num(i.get("start_at_step"))
        if (dn is not None and dn < 0.999) or (st or 0) > 0:
            r += 1
        if reach is not None and k not in reach:
            r += 10
        out.append((k, r))
    return sorted(out, key=lambda x: x[1])


def _cond_source(g, i):
    gi = _inputs(g.get(_link(i.get("guider")) or ""))
    if gi:
        return gi
    cur = i
    for _ in range(8):
        if cur is None or "positive" in cur:
            break
        cur = _inputs(g.get(_link(cur.get("pipe") or cur.get("basic_pipe")) or ""))
    return cur if cur and "positive" in cur else i


def _text_key(k):
    k = k.lower()
    if k.startswith("temp") or re.search(r"device|mode|format|method|delimiter|separator|path|file|dir|_type|lang|encoder|seed|count|length|weight|strength|token|system|instruction|rule", k):
        return False
    return bool(re.search(r"text|prompt|string|wildcard|^value$|^positive|^clip_[lg]$|^t5xxl$", k))


def _is_text(s):
    t = s.strip().lower()
    return bool(t) and not t.endswith((*_EXT, ".png", ".jpg", ".jpeg", ".webp"))


def _texts(g, link, neg):
    if isinstance(link, str) and link.strip():
        return [link.strip()]
    out, seen = [], set()

    def walk(k, depth):
        i = _inputs(g.get(k))
        if depth > 30 or k in seen or i is None:
            return
        seen.add(k)
        ct = _ctype(g[k]).lower()
        if "zeroout" in ct:
            return
        put = lambda s: out.append(s.strip()) if s.strip() not in out else None
        if "positive" in i and "negative" in i:        # 正负都接着的中转节点：只走这一边
            v = i["negative" if neg else "positive"]
            if _link(v):
                walk(_link(v), depth + 1)
            elif isinstance(v, str) and _is_text(v):
                put(v)
            return
        for key, v in i.items():
            if isinstance(v, str):
                if "loader" not in ct and _text_key(key) and _is_text(v):
                    put(v)
            elif _link(v) and not _NO_TEXT.search(key.lower()):
                walk(_link(v), depth + 1)

    if _link(link):
        walk(_link(link), 0)
    return out


def _model_file(s):
    low = s.strip().lower()
    return 3 <= len(low) <= 260 and low.endswith((".safetensors", ".ckpt", ".gguf", ".sft", ".pt", ".pth")) and not re.search(r"vae|t5xxl|clip_l|clip_g|umt5", low)


def _loader_model(g, n, i):
    ct = _ctype(n).lower()
    if "lora" in ct and "checkpoint" not in ct:
        return ""
    tams = i.get("tams_ckpt_name")                       # 吐司的加载器：ckpt_name 只是编号
    if isinstance(tams, str) and tams.strip() and (not _s(i.get("ckpt_name")) or re.match(r"^EMS-\d+-EMS$", _name(_s(i.get("ckpt_name"))), re.I)):
        return _model(tams)
    for first in (True, False):                           # 先找像模型文件的，再找别的名字（比如网上的仓库名）
        for key, v in i.items():
            k = key.lower()
            strict = k in _LOADER_KEYS
            if k.startswith("_") or not (strict or (k.endswith(("_model", "model_name", "ckpt_name", "unet_name")) and not _SIDE.search(k) and not re.search("text|lora|tams", k))):
                continue
            if not isinstance(v, str):                    # 名字由另一个节点给
                v = next((x for x in (_inputs(g.get(_link(v) or "")) or {}).values() if isinstance(x, str) and _model_file(x)), None)
                if v is None:
                    continue
            low = v.strip().lower()
            if not 2 <= len(low) <= 300 or low in ("none", "default", "auto", "true", "false") or low.startswith("disabled") or re.fullmatch(r"[\d.\-]+", low):
                continue
            filelike = low.endswith(_EXT) or "\\" in low or "/" in low
            if filelike if first else strict and (k != "model" or (" " not in low and len(low) >= 4)):
                return _model(v)
    if n.get("_ui") and not re.search("vae|clip|upscale|controlnet", ct):      # 界面格式的值没有名字：取第一个像模型文件的
        return next((_model(v) for k, v in i.items() if k.startswith("widget_") and isinstance(v, str) and _model_file(v)), "")
    return ""


def _trace_model(g, k, depth=0, seen=None, start=True):
    seen = set() if seen is None else seen
    n = g.get(k)
    i = _inputs(n)
    if depth > 40 or k in seen or i is None:
        return ""
    seen.add(k)
    go = lambda v: _trace_model(g, _link(v), depth + 1, seen, False) if _link(v) else ""
    for key in ("model", "unet", "MODEL", "base_model", "model1", "diffusion_model", "model_a"):
        r = go(i.get(key))
        if r:
            return r
    for key, v in i.items():
        if "model" in key.lower() and not _SIDE.search(key.lower()):
            r = go(v)
            if r:
                return r
    ct = _ctype(n).lower()
    if re.search("switch|if ?else|selector", ct) or any(x in i for x in ("on_true", "any_01", "input1")):    # 开关：按现在的选项走
        sw = next((i[x] for x in ("boolean", "switch", "Input", "condition", "value") if isinstance(i.get(x), (bool, str, int))), None)
        off = sw is False or (isinstance(sw, str) and sw.strip().lower() in ("false", "off"))
        pick = ["on_false", "on_true"] if off else ["on_true", "on_false"]
        if "on_true" not in i and "on_false" not in i:
            pick = [f"input{_s(i.get('select'))}"] + sorted(i)
        return next((r for r in (go(i.get(x)) for x in pick) if r), "")
    if not start:
        r = _loader_model(g, n, i)
        if r:
            return r
    for key, v in i.items():
        if not _NO_MODEL.search(key.lower()) and not _SIDE.search(key.lower()):
            r = go(v)
            if r:
                return r
    return ""


def _sampler_model(g, k):
    i = _inputs(g.get(k)) or {}
    return _trace_model(g, _link(i["guider"]) if "model" not in i and _link(i.get("guider")) else k)


def _guess_model(g):
    """找不到采样器时：挑一个像主模型的文件名。"""
    skip = re.compile(r"lora|vae|clip|controlnet|upscale|ipadapter|embedding|hypernet|style|pulid|instantid|insightface|detailer|yolo|sam|seedvr|detector|tagger|llm|llama|qwente|vosr|caption")
    main = re.compile(r"checkpoint|unet|diffusion_?model|model_?loader|loadmodel|eff(icient|\.) loader|ckpt|hfloader|ditloader")
    nodes = [(n, _inputs(n), _ctype(n).lower()) for _, n in _ordered(g) if _inputs(n)]
    nodes = [x for x in nodes if not skip.search(x[2])]
    for n, i, ct in nodes:
        r = _loader_model(g, n, i) if main.search(ct) else ""
        if r and not _not_main_model(r):
            return r
    for n, i, ct in nodes:
        for k, v in i.items():
            if isinstance(v, str) and _model_file(v) and "lora" not in k.lower() and not _SIDE.search(k.lower()) and not _not_main_model(_model(v)):
                return _model(v)
    return ""


_API = re.compile(r"gpt[_-]?image|dalle|openai_?image|gemini_?image|nano_?banana|imagen|seedream|seededit|bytedanceimage|doubao|jimeng|dreamina|flux_?pro|fluxkontext(pro|max)|fluxultra|bfl_|"
                  r"ideogram|recraft|kling_?image|kolors|minimaximage|hailuoimage|stabilitystableimage|stableimageultra|lumaimage|runwaytexttoimage|midjourney|mj_imagine|generatenaid|"
                  r"(texttoimage|imagetoimage|image|image_)api|^(customendpoint|rh_|comfly|grsai|bizyair).*(image|img|banana|gpt|flux|draw|paint)")
_API_NOT = re.compile(r"llm|chat|stream|caption|tagger|enhancer|prompt|translate|describe|vision|video|sora|tts|audio|speech|3d|mesh|upscale|provider|config|removebg|background|music|lipsync|loader")


def _api_model(g, i, depth=0):
    for x in ("model", "model_name", "model_id", "model_version", "modelname", "api_model"):
        if isinstance(i.get(x), str) and i[x].strip().lower() not in ("", "none", "auto"):
            return i[x].strip()
    if depth < 3:                                        # 写在连着的「服务商 / 配置」节点里
        for k, v in i.items():
            if re.search("provider|config|option|client|^api$|setting|model", k.lower()) and _link(v):
                r = _api_model(g, _inputs(g.get(_link(v))) or {}, depth + 1)
                if r:
                    return r
    return ""


def _api_node(g, reach):
    """用网上接口出图的节点（GPT Image、Gemini 之类）→（节点号, 名字）。"""
    for k, n in _ordered(g):
        ct = _ctype(n)
        if (reach is None or k in reach) and _API.search(ct.lower()) and not _API_NOT.search(ct.lower()):
            name = _api_model(g, _inputs(n) or {})
            return k, (name or re.sub(r"(?<=[a-z0-9])(?=[A-Z])", " ", re.sub(r"(Image2?To?Image|Text2?To?Image|Node)$", "", ct).replace("_", " ")).strip())[:70]
    return None, ""


def _junk(s):
    if len(s) < 2 or re.fullmatch(r"[\d.\-]+", s) or "base64," in s or "b64_json" in s or (s[0] in "{[" and '":' in s):
        return True
    return "\n" not in s and bool(re.match(r"^(?:[A-Za-z]:[\\/]|\\\\|/\S*$|https?://\S+$)", s) or re.search(r"%(date|time|seed%)", s, re.I) or re.fullmatch(r"\S+\.(png|jpe?g|webp|txt|json|mp3|mp4)", s, re.I))


def _comfy_loras(g, d):
    for _, n in _ordered(g):
        i = _inputs(n)
        if i is None or "lora" not in _ctype(n).lower():
            continue
        ok = lambda s: isinstance(s, str) and s.strip() and s.strip().lower() != "none"
        if ok(i.get("lora_name")):
            wm, wc = _s(i.get("strength_model")) or _s(i.get("strength")), _s(i.get("strength_clip"))
            d.lora(_name(i["lora_name"]), f"{wm} / clip {wc}" if wc and wc != wm else wm)
        for k, v in i.items():
            if isinstance(v, str) and v.lstrip()[:1] == "[" and "name" in v.lower() and not k.lower().startswith("temp"):
                for x in _list(_json(v)):               # 有的节点把一串 LoRA 存成一段 JSON
                    if isinstance(x, dict) and all(x.get(f) is not False for f in ("on", "enabled", "active")):
                        d.lora(_name(_first(x.get("name"), x.get("lora"), x.get("lora_name"))), _first(x.get("weight"), x.get("strength"), x.get("model_weight")))
            elif isinstance(v, dict) and v.get("on") is not False and ok(v.get("lora")):
                d.lora(_name(v["lora"]), v.get("strength"))
            elif k.lower().startswith("lora_name_") and ok(v):
                d.lora(_name(v), _s(i.get("lora_wt_" + k[10:])) or _s(i.get("model_str_" + k[10:])))


def _comfyui(ch, d):
    api = _json(ch.get("prompt"))
    if not (isinstance(api, dict) and any(isinstance(v, dict) and "class_type" in v for v in api.values())):
        api = None
    params, ui = ch.get("parameters").strip(), None
    if api:
        _comfy_graph(api, d)
    elif params:
        _a1111(params, d)
    if not d.model or not (d.pos or d.neg):              # 接口格式里没找全：用界面格式的工作流再找一遍
        ui = _ui_graph(ch.get("workflow"))
        if ui and (api or not params):
            d2 = d if not api else Out()
            _comfy_graph(ui, d2)
            d.model = d.model or d2.model
            if not (d.pos or d.neg):
                d.pos, d.neg = d2.pos, d2.neg
                for x in d2.params:
                    d.param(*x)
                for x in d2.loras:
                    d.lora(**x)
    if not d.model:
        m = _model_in_text(params)
        d.model = (m if m and not _not_main_model(m) else "") or (_guess_model(api) if api else "") or (_guess_model(ui) if ui else "")
    if not (d.pos or d.neg) and params and api:
        _a1111(params, d)
    if not (d.pos or d.neg) and (api or ui):             # 找不到主采样器：把像提示词的文字都列出来
        out = []
        for _, n in _ordered(api or ui):
            loader = "loader" in _ctype(n).lower()
            for k, v in (_inputs(n) or {}).items():
                if isinstance(v, str) and (re.match("positive|negative", k.lower()) or (_text_key(k) and not loader)) and _is_text(v) and not _junk(v.strip()) and v.strip() not in out:
                    out.append(v.strip())
        d.pos = "\n---\n".join(out)


def _comfy_graph(g, d):
    reach = _reach(g)
    ranked = _samplers(g, reach)
    api_id, api_name = (None, "") if ranked and ranked[0][1] < 10 else _api_node(g, reach)
    if ranked and not (ranked[0][1] >= 10 and api_id):
        sid = ranked[0][0]
        for k, r in ranked:                              # 并列时跳过拿来放大的那个
            m = _sampler_model(g, k) if r == ranked[0][1] else ""
            if m and not _not_main_model(m):
                sid, d.model = k, m
                break
        i = _inputs(g[sid])
        src = _cond_source(g, i)
        d.pos = "\n\n".join(_texts(g, src.get("positive", src.get("conditioning")), False))
        d.neg = "\n\n".join(_texts(g, src.get("negative"), True))
        sources = [i] + [x for x in (_inputs(g.get(_link(i.get(k)) or "")) for k in ("noise", "sampler", "sigmas", "guider")) if x]
        for label, keys in (("种子", ("seed", "noise_seed")), ("步数", ("steps",)), ("CFG", ("cfg",)), ("采样器", ("sampler_name",)),
                            ("调度器", ("scheduler",)), ("重绘幅度", ("denoise",))):
            d.param(label, next((_s(x[k]) for x in sources for k in keys if _s(x.get(k))), ""))
        if len(ranked) > 1:
            d.param("采样节点", f"{len(ranked)} 个（取的是 #{sid}）")
        if not d.model:
            api_name = _api_node(g, reach)[1]
            d.model = "API: " + api_name if api_name else ""
    elif api_id:
        i = _inputs(g[api_id]) or {}
        d.model = "API: " + api_name
        d.pos = "\n\n".join(dict.fromkeys(t for k in ("prompt", "positive", "text", "positive_prompt", "user_prompt") if k in i for t in _texts(g, i[k], False)))
        d.neg = "\n\n".join(dict.fromkeys(t for k in ("negative", "negative_prompt") if k in i for t in _texts(g, i[k], True)))
        for label, k in (("种子", "seed"), ("尺寸", "size"), ("比例", "aspect_ratio")):
            d.param(label, i.get(k))
    for _, n in _ordered(g):
        i, ct = _inputs(n), _ctype(n).lower()
        if i is None:
            continue
        if "fluxguidance" in ct:
            d.param("Flux Guidance", i.get("guidance"))
        if "latent" in ct and "empty" in ct and _s(i.get("width")) and _s(i.get("height")):
            d.param("尺寸", f"{_s(i['width'])} × {_s(i['height'])}")
    _comfy_loras(g, d)


def _ui_graph(workflow):
    """界面格式的工作流（nodes + links）→ 和接口格式一样的图。停用的丢掉，绕过的跳过去，子图展开。"""
    wf = _json(workflow) if '"nodes"' in (workflow or "") else None
    if not isinstance(wf, dict):
        return None
    defs = {_s(x.get("id")): x for x in _list(_path(wf, "definitions", "subgraphs")) if isinstance(x, dict)}
    scopes, sets = {}, {}
    mode = lambda n: _num(n.get("mode")) or 0
    widgets = lambda n: n.get("widgets_values") if isinstance(n.get("widgets_values"), list) else []
    scalar = lambda v: isinstance(v, (str, int, float))

    def scope(src, prefix, parent, inst, depth):
        nodes = {_s(n.get("id")): n for n in _list(src.get("nodes")) if isinstance(n, dict)}
        links = {}
        for x in _list(src.get("links")):
            if isinstance(x, dict):
                links[_s(x.get("id"))] = (_s(x.get("origin_id")), _s(x.get("origin_slot")), _s(x.get("type")))
            elif isinstance(x, list) and len(x) >= 3:
                links[_s(x[0])] = (_s(x[1]), _s(x[2]), _s(x[5]) if len(x) > 5 else "")
        sc = {"nodes": nodes, "links": links, "prefix": prefix, "parent": parent, "inst": inst, "def": src}
        scopes[prefix] = sc
        for k, n in nodes.items():
            if n.get("type") == "SetNode" and widgets(n):
                sets.setdefault(_s(widgets(n)[0]), (sc, n))
            if depth < 4 and _s(n.get("type")) in defs and mode(n) not in (2, 4):
                scope(defs[_s(n["type"])], f"{prefix}{k}:", sc, n, depth + 1)

    def first_input(sc, n, want, depth):
        for x in _list(n.get("inputs")):
            if isinstance(x, dict) and _s(x.get("link")) and (want in ("", "*", None) or _s(x.get("type")).lower() == want.lower()):
                return resolve(sc, _s(x["link"]), depth + 1)
        return None

    def resolve(sc, lid, depth=0):
        if depth > 40 or sc is None or lid not in sc["links"]:
            return None
        nid, slot, typ = sc["links"][lid]
        slot = int(slot) if re.fullmatch(r"[0-9]{1,6}", slot) else 0
        if nid == "-10":                                 # 子图的入口：接到外面那一层
            if not sc["parent"]:
                return None
            di = _list(sc["def"].get("inputs"))
            name = _s(_dict(di[slot] if slot < len(di) else None).get("name"))
            ins = [x for x in _list(sc["inst"].get("inputs")) if isinstance(x, dict)]
            x = next((x for x in ins if name and _s(x.get("name")) == name), None)
            if x and _s(x.get("link")):
                return resolve(sc["parent"], _s(x["link"]), depth + 1)
            named = _dict(sc["inst"].get("widgets_values_named"))
            if scalar(named.get(name)):
                return named[name]
            wv = widgets(sc["inst"])
            wi = [x for x in ins if isinstance(x.get("widget"), dict)] if x else [
                y for y in di if _s(_dict(y).get("type")).upper() in ("COMBO", "INT", "FLOAT", "STRING", "BOOLEAN")]
            hit = next((j for j, y in enumerate(wi) if _s(y.get("name")) == name), -1)
            return wv[hit] if hit >= 0 and len(wi) == len(wv) and scalar(wv[hit]) else None
        n = sc["nodes"].get(nid)
        if n is None or mode(n) == 2:
            return None
        t = _s(n.get("type"))
        if t == "Reroute":
            return first_input(sc, n, None, depth)
        if t == "GetNode":
            hit = sets.get(_s((widgets(n) or [""])[0]))
            return first_input(hit[0], hit[1], None, depth) if hit else None
        if t == "PrimitiveNode":
            return (widgets(n) or [None])[0]
        if mode(n) == 4:
            return first_input(sc, n, typ, depth)
        child = scopes.get(f"{sc['prefix']}{nid}:")
        if child:                                        # 子图的出口：接到里面连着出口的那条线
            outs = _list(child["def"].get("outputs"))
            ids = _list(_dict(outs[slot] if slot < len(outs) else None).get("linkIds"))
            if ids:
                return resolve(child, _s(ids[0]), depth + 1)
        return [sc["prefix"] + nid, slot]

    scope(wf, "", None, None, 0)
    g = {}
    for sc in list(scopes.values()):
        for k, n in sc["nodes"].items():
            t = _s(n.get("type"))
            if mode(n) in (2, 4) or t in ("Reroute", "GetNode", "SetNode", "PrimitiveNode", "Note", "MarkdownNote"):
                continue
            i, wv = {}, n.get("widgets_values")
            ins = [x for x in _list(n.get("inputs")) if isinstance(x, dict)]
            if isinstance(wv, dict):
                i.update({a: b for a, b in wv.items() if scalar(b)})
            else:
                wv = _list(wv)
                names = [_s(x["widget"].get("name")) for x in ins if isinstance(x.get("widget"), dict) and _s(x["widget"].get("name"))]
                if names and len(names) == len(wv):
                    i.update({a: b for a, b in zip(names, wv) if scalar(b)})
                else:                                    # 值没有名字：像提示词的记成 text，别的按顺序编号
                    texty, c = bool(re.search("text|prompt|string|wildcard", t.lower())), 0
                    for j, v in enumerate(wv):
                        if isinstance(v, str) and _is_text(v) and not _model_file(v) and (texty or re.search(r"[ ,\n]", v.strip()) or len(v.strip()) >= 16):
                            i[f"text_{c}" if c else "text"] = v
                            c += 1
                        elif scalar(v):
                            i[f"widget_{j}"] = v
            for x in ins:
                r = resolve(sc, _s(x.get("link"))) if _s(x.get("name")) and _s(x.get("link")) else None
                if r is not None:
                    i[_s(x["name"])] = r
            g[sc["prefix"] + k] = {"class_type": t, "inputs": i, "_ui": True}
    return g or None


# ============================================================ 入口
def _classify(ch, d):
    """看文字块是哪家写的，填好 d；认不出来 d.source 保持 none。"""
    if not ch or not len(ch):
        return
    cmt = ch.get("Comment")
    if ("novelai" in (ch.get("Software") + " " + ch.get("Source")).lower()
            or (ch.has("uc") and (ch.has("prompt") or ch.has("Description")))
            or ('"uc"' in cmt and ('"prompt"' in cmt or '"v4_prompt"' in cmt))):
        d.source = "novelai"
        return _novelai(ch, d)
    if "class_type" in ch.get("prompt") or '"nodes"' in ch.get("workflow"):
        d.source = "comfyui"
        return _comfyui(ch, d)
    f = _foreign(ch)
    text = f[0] if f else ch.get("parameters") or ch.get("invokeai_metadata") or ch.get("Dream")
    if text:
        d.source = "other_ai"
        d.model = (f[1] if f else "") or _model_in_text(text)
        _a1111(text, d)


def read_meta(src):
    """src：路径，或者图片内容（bytes）。返回可以直接发给网页的字典；不是图片返回 None。"""
    if isinstance(src, (bytes, bytearray)):
        b = bytes(src)
    else:
        with open(src, "rb") as f:
            b = f.read()
    try:
        return _read(b)
    except (ValueError, TypeError, KeyError, IndexError, AttributeError, RecursionError, struct.error, zlib.error, OverflowError):
        log.warning("这张图的元数据没读懂", exc_info=True)
        return {**_result(Out(), "", False, "", ""), "format": _format(b)}


def _format(b):
    if b[:8] == b"\x89PNG\r\n\x1a\n":
        return "PNG"
    if b[:2] == b"\xff\xd8":
        return "JPEG"
    if b[:4] == b"RIFF" and b[8:12] == b"WEBP":
        return "WebP"
    if b[4:8] == b"ftyp" and b[8:11] == b"avi":
        return "AVIF"
    return "GIF" if b[:3] == b"GIF" else "BMP" if b[:2] == b"BM" else ""


def _result(d, fmt, hidden, raw, wf):
    return {"source": d.source, "format": fmt, "stealth": hidden, "model": d.model, "positive": d.pos, "negative": d.neg, "characters": d.chars,
            "loras": d.loras, "params": d.params, "gens": d.gens, "raw": raw, "workflow": wf}


def _read(b):
    d, ch, blob, look, hidden, fmt = Out(), None, "", False, False, _format(b)
    if fmt == "PNG":
        ch, info = _png_chunks(b)
        look = info["ctype"] in (2, 6) and info["depth"] == 8
    elif fmt == "JPEG":
        ch, blob = _jpeg_chunks(b)
    elif fmt == "WebP":
        ch, blob, look = _webp_chunks(b)
    elif fmt == "AVIF":
        ch = _avif_chunks(b)
    elif not fmt:
        return None
    _classify(ch, d)
    if d.source == "none" and look:                  # 没写在明面上：看看是不是藏在像素里
        st = _stealth(b)
        if st:
            _classify(st, d)
            if d.source != "none":
                ch, hidden = st, True
    if d.source == "none" and blob:                  # 整理不出来的 EXIF：从原始文字里再捞一次
        ch2 = Chunks()
        for js in _json_objects(blob):
            _absorb_json(js, None, ch2)
        if not len(ch2) and re.search("steps:", blob, re.I) and re.search("sampler:", blob, re.I):
            ch2.set("parameters", re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f]+", " ", blob).strip()[:RAW_LIMIT])
        _classify(ch2, d)
        ch = ch2 if d.source != "none" else ch
    for name, w in re.findall(r"<(?:lora|lyco|lycoris|hypernet):([^:>]+)(?::([\-+]?[\d.]+))?[^>]*>", d.pos, re.I):
        d.lora(name, w)
    if d.model:
        d.params = [["模型", d.model]] + [p for p in d.params if p[0] != "模型"]
    has = d.source != "none"
    raw = "\n\n".join(f"{k}:\n{v[:RAW_LIMIT]}" for k, v in ch.items() if not (k.lower() == "workflow" and ch.has("prompt"))) if has else ""
    wf = ""
    if d.source == "comfyui":
        wf = next((x.strip() for x in (ch.get("workflow"), ch.get("prompt")) if x.strip()[:1] == "{"), "")
    return _result(d, fmt, hidden, raw, wf)


def has_meta(path):
    """有没有元数据：返回来源（novelai / comfyui / other_ai），没有返回空字符串。"""
    m = read_meta(path)
    return m["source"] if m and m["source"] != "none" else ""
