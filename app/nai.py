"""用 NovelAI（或 NovelAI 中转站 Takoma）给收集到的提示词生成一张预览图。

两个服务商，请求和返回格式相同（Takoma 是 NovelAI 的兼容接口）：
  NovelAI 官方  https://image.novelai.net  密钥：永久 API Token（pst-...），花 Anlas（Opus 有免费规格）
  Takoma       https://api.takoma.app     密钥：Takoma 登录码（XXXX-XXXX-XXXX-XXXX），用 Takoma 套餐额度
    文档：https://staging.takoma.app/image/docs/#/api 、#/api-limits

接口（NovelAI 官方文档 https://image.novelai.net/docs/index.html）：
  POST https://image.novelai.net/ai/generate-image
  请求头 Authorization: Bearer pst-...（账号的永久 API Token，在 NovelAI 网页「设置 → 账号」里生成）
  返回一个 zip，里面是生成的 PNG

三种模式（设置里选）：
  off    关闭
  manual 手动：在详情 / 卡片上点「生成」才生成
  auto   自动：收到提示词就生成（有频率上限；参数限制在 Opus 一般免费的范围内）
注意：NovelAI 的接口条款写着每次生成都应由人触发，自动模式由用户自己决定开不开。
"""
import http.client
import io
import json
import logging
import math
import os
import random
import re
import struct
import threading
import time
import urllib.error
import urllib.request
import zipfile
import zlib

log = logging.getLogger("nai")

ENDPOINT = "https://image.novelai.net/ai/generate-image"
SUB_ENDPOINT = "https://image.novelai.net/user/subscription"
FREE_MAX_PIXELS = 1024 * 1024      # Opus 一般免费：单张、面积不超过 1024×1024、步数不超过 28
FREE_MAX_STEPS = 28

NEG_RE = re.compile(r"(^|\n)\s*(negative prompt|neg prompt|负面提示词|反向提示词|负面词|反向词|undesired content|uc)\s*[:：]", re.I)
PARAM_RE = re.compile(r"(^|\n)\s*(steps|sampler|cfg scale|seed|size|model hash|clip skip)\s*[:：]", re.I)
SIZE_RE = re.compile(r"size\s*[:：]\s*(\d{3,4})\s*[x×*]\s*(\d{3,4})", re.I)
SD_WEIGHT_RE = re.compile(r"\(([^():\n]+?):\s*(-?\d+(?:\.\d+)?)\)")
LORA_RE = re.compile(r"<(?:lora|lyco|hypernet):[^>]+>", re.I)
CHAR_RE = re.compile(r"(?:^|\n)\s*(?:char(?:acter)?\s*\d+|角色\s*\d+)\s*[:：]", re.I)
V5_CHAR_LIMIT = 22


# 生图模型（ID 和 NovelAI 官方一致，Takoma 也一样）
MODELS = [
    ("nai-diffusion-5-full", "NAI V5 Full"),
    ("nai-diffusion-5-full-medium", "NAI V5 Full Turbo"),
    ("nai-diffusion-5-curated", "NAI V5 Curated"),
    ("nai-diffusion-4-5-full", "NAI V4.5 Full"),
    ("nai-diffusion-4-5-curated", "NAI V4.5 Curated"),
    ("nai-diffusion-4-full", "NAI V4 Full"),
    ("nai-diffusion-4-curated-preview", "NAI V4 Curated"),
    ("nai-diffusion-3", "NAI V3 Anime"),
]
PROVIDERS = {
    "nai": {"name": "NovelAI 官方", "base": "https://image.novelai.net"},
    "takoma": {"name": "Takoma", "base": "https://api.takoma.app"},
}
TAKOMA_CODE_RE = re.compile(r"^[A-HJ-NP-Z2-9]{16}$")   # 登录码字母表去掉了 I / O / 0 / 1


def normalize_takoma_code(value):
    """规整成 XXXX-XXXX-XXXX-XXXX；大小写、空格、横杠、Bearer 前缀、全角都不影响。不是登录码返回 ''。"""
    import unicodedata
    v = unicodedata.normalize("NFKC", value or "")
    v = re.sub(r"^\s*(?:bearer[\s:]+)*", "", v, flags=re.I)
    v = re.sub(r"[^A-Za-z0-9]", "", v).upper()
    return "-".join(v[i:i + 4] for i in range(0, 16, 4)) if TAKOMA_CODE_RE.match(v) else ""


TAKOMA_CODE_TEXT = {
    "E_AUTH_INVALID": "登录码无效、已冻结或已吊销", "E_API_TIER_FORBIDDEN": "当前套餐不含兼容 API",
    "E_RATE_LIMIT": "请求太频繁", "E_RATE_LIMIT_DAILY_QUOTA": "今天的额度已用完",
    "E_RATE_LIMIT_LEGACY_COOLDOWN": "旧模型免费张数冷却中", "E_RATE_LIMIT_API_BURST": "连续出图太久，正在退避",
    "E_RATE_LIMIT_API_UPSTREAM_ERROR": "连续报错，暂停一会儿",
    "E_JOB_ALREADY_DELIVERED": "这张图已经生成并扣费，但结果没收到",
    "E_UPSTREAM_QUOTA": "Takoma 那边出图用的账号余额不够了（不是你的额度，你的 Anlas 没被扣）",
}
# Takoma 后台出图账号的问题（不是用户自己的额度）：不停下，等一会儿自动再试
UPSTREAM_CODES = {"E_UPSTREAM_QUOTA"}
# 自动生成遇到服务器太忙、后台账号没额度这类问题：这条先放回去，过一会儿再试（不原地干等，队列不会被它占住）。
# 往往很快就好，所以前几次隔得短；一直不行才拉长。成功一次就从头算
LATER_WAITS = [60, 120, 300, 600, 1800]   # 连续第 1～4 次失败等 1 / 2 / 5 / 10 分钟，之后每次 30 分钟
LATER_MAX = 3    # 服务器出错、超时可能是这条提示词自己的问题：最多放回去这么多次，免得一直卡住后面的


class NaiError(RuntimeError):
    def __init__(self, msg, code=0, retry=False, wait=0, fatal=False, preflight=False, quota_wait=0, upstream=False):
        super().__init__(msg)
        self.code = code
        self.retry = retry
        self.wait = wait      # 服务器要求等多少秒（Retry-After）
        self.fatal = fatal    # 换图重试也没用（密钥无效、额度用完）：自动模式应该停下
        self.preflight = preflight    # 发请求之前就拦下了（没有发出去，不算一次出图）
        self.quota_wait = quota_wait  # 额度快用完：等这么多秒再试（自动模式到时自动继续）
        self.upstream = upstream      # Takoma 后台出图账号的问题：等多久由 NovelAI._later_wait 决定

    @property
    def busy(self):
        """服务器太忙、没有空闲名额、连不上：和哪条提示词没关系，等一会儿再试就行。"""
        return self.upstream or (self.retry and self.code in (0, 429, 503))


def _json_caption(t):
    """群友常发的结构化 JSON 提示词 → (总体描述, [角色描述])。"""
    try:
        j = json.loads(t)
    except ValueError:
        return None
    if not isinstance(j, dict):
        return None
    cap = j.get("caption")
    if not cap and isinstance(j.get("v4_prompt"), dict):
        cap = j["v4_prompt"].get("caption")
    if not cap and isinstance(j.get("summary"), dict):
        cap = j["summary"].get("caption")
    base, chars = "", []
    if isinstance(cap, dict):
        base = cap.get("base_caption") or ""
        chars = [c.get("char_caption", "") for c in cap.get("char_captions") or [] if isinstance(c, dict)]
    elif isinstance(cap, str):
        base = cap
    base = base or j.get("base_caption") or j.get("prompt") or ""
    for k, v in j.items():
        if re.fullmatch(r"character_?\d+", k) and isinstance(v, dict):
            c = v.get("caption") or v.get("char_caption") or v.get("description")
            if c:
                chars.append(str(c))
    if not base and not chars:
        return None
    return str(base), [c for c in chars if c]


_LOOSE_V4_RE = re.compile(r'(?i)(?:["\']?char_captions["\']?\s*:\s*\[|["\']?char_caption["\']?\s*:\s*["\'])')
_LOOSE_NEG_SPLIT = re.compile(r'(?i)["\']?v4_negative_prompt["\']?\s*:')
_LOOSE_CC_HDR = re.compile(r'(?i)["\']?char_captions["\']?\s*:\s*\[')
_LOOSE_CHAR_KEY = re.compile(r'(?i)["\']?char_caption["\']?\s*:\s*')
_LOOSE_BASE_KEY = re.compile(r'(?is)^.*?["\']?base_caption["\']?\s*:\s*')
_LOOSE_CHAR_END = re.compile(
    r'(?im)(?:^\s*["\']?centers["\']?\s*:|'
    r'^\s*\d+\s*:\s*\{|'
    r'^\s*[\}\]]+\s*,?\s*$|'
    r'(?:\r?\n){2,}\s*(?:nai\s*[345](?:\.\d+)?(?:\s*(?:full|curated|turbo))?|v[345](?:\.\d+)?)\s*$)'
)


def _strip_loose_quote(s, opened=""):
    """去掉控制台残缺对象里的外层引号和尾部逗号，保留正文中成对的英文/中文引号。"""
    s = s.strip()
    if opened and s.startswith(opened):
        s = s[1:]
    s = re.sub(r'[\s,，]+$', '', s)
    if opened:
        if s.endswith(opened) and s.count(opened) % 2 == 1:
            s = s[:-1]
    else:
        for q in ('"', "'"):
            if s.startswith(q) and s.endswith(q) and len(s) >= 2:
                s = s[1:-1]
                break
            if s.endswith(q) and s.count(q) % 2 == 1:
                s = s[:-1]
                break
            if s.startswith(q) and s.count(q) % 2 == 1:
                s = s[1:]
                break
    return re.sub(r'[\s,，]+$', '', s).strip()


def _extract_loose_block(block):
    """从残缺 JS/控制台对象块里拆出 (base_caption, [char_caption...])。"""
    hdr = _LOOSE_CC_HDR.search(block)
    first_char = _LOOSE_CHAR_KEY.search(block)
    if not hdr and not first_char:
        return "", []
    split_at = min(m.start() for m in (hdr, first_char) if m)
    raw_base = block[:split_at].strip()
    if _LOOSE_BASE_KEY.search(raw_base):
        raw_base = _LOOSE_BASE_KEY.sub("", raw_base, count=1)
    else:
        raw_base = re.sub(r'(?is)^[\s\{\[]*(?:["\']?(?:v4_prompt|caption)["\']?\s*:\s*\{\s*)*', "", raw_base)
    base = _strip_loose_quote(raw_base)
    if re.fullmatch(r'[\{\}\[\],\s]*', base):
        base = ""

    rest = block[split_at:]
    ms = list(_LOOSE_CHAR_KEY.finditer(rest))
    chars = []
    for idx, m in enumerate(ms):
        chunk = rest[m.end():ms[idx + 1].start() if idx + 1 < len(ms) else len(rest)]
        chunk = chunk.lstrip()
        opened = chunk[0] if chunk[:1] in ('"', "'") else ""
        if opened:
            chunk = chunk[1:]
        em = _LOOSE_CHAR_END.search(chunk)
        if em:
            chunk = chunk[:em.start()]
        cleaned = _strip_loose_quote(chunk, opened=opened)
        if cleaned:
            chars.append(cleaned)
    return base, chars


def _loose_v4_caption(t):
    """兼容群友从浏览器控制台/DevTools 复制出来的残缺 char_captions:[ 0:{ char_caption:"..." } 格式。"""
    if not _LOOSE_V4_RE.search(t):
        return None
    nm = _LOOSE_NEG_SPLIT.search(t)
    pos_blk = t[:nm.start()] if nm else t
    neg_blk = t[nm.end():] if nm else ""
    base, chars = _extract_loose_block(pos_blk)
    if not chars:
        return None
    neg_base, neg_chars = _extract_loose_block(neg_blk) if neg_blk else ("", [])
    return base, chars, neg_base, {i: c for i, c in enumerate(neg_chars) if c}


def to_nai(text, conv_weight=True, strip_lora=True):
    """把群里贴的提示词整理成 NovelAI 能用的：正向、负向、角色描述、尺寸。
    conv_weight：SD 的权重 (tag:1.2) 换成 NovelAI 的 1.2::tag::；strip_lora：去掉 <lora:...> 这类 NovelAI 用不了的标签"""
    t = (text or "").strip()
    size = None
    m = SIZE_RE.search(t)
    if m:
        size = (int(m.group(1)), int(m.group(2)))
    js = _json_caption(t) if t.startswith("{") else None
    if js:
        return {"positive": js[0], "negative": "", "chars": js[1], "size": size}
    def conv(s):
        if strip_lora:
            s = LORA_RE.sub("", s)
        if conv_weight:
            s = SD_WEIGHT_RE.sub(lambda x: f"{float(x.group(2)):g}::{x.group(1).strip()}::", s)
        return s
    tidy = lambda s: re.sub(r"(,\s*){2,}", ", ", s).strip(" ,\n")
    loose = _loose_v4_caption(t)
    if loose:
        base, lchars, lneg, _ = loose
        return {"positive": tidy(conv(base)), "negative": tidy(conv(lneg)),
                "chars": [tidy(conv(c)) for c in lchars if c.strip()], "size": size}
    neg = ""
    m = NEG_RE.search(t)
    if m:
        pos, rest = t[:m.start()], t[m.end():]
        pm = PARAM_RE.search(rest)
        neg = (rest[:pm.start()] if pm else rest).strip()
    else:
        pm = PARAM_RE.search(t)
        pos = t[:pm.start()] if pm else t
    pos = re.sub(r"^\s*(positive prompt|正面提示词|正向提示词|prompt)\s*[:：]\s*", "", pos.strip(), flags=re.I)
    # NovelAI 多角色写法：正文后面跟着 char1: ... / char2: ...，拆成各个角色的描述
    chars = []
    parts = CHAR_RE.split(pos)
    if len(parts) > 1:
        pos = parts[0]
        chars = [tidy(conv(c)) for c in parts[1:] if c.strip()]
    return {"positive": tidy(conv(pos)), "negative": tidy(conv(neg)), "chars": chars, "size": size}


_COLUMN = re.compile(r"(?im)^[ \t]*\[(主提示词|UC|角色\s*\d+(?:\s*负向)?)\][ \t]*")
_PIPE = re.compile(r'''(?:"[^"]*"|“[^”]*”|「[^」]*」|\|\|.*?\|\|)|(?P<bar>(?<![\\|])\|(?!\|))''')


def _edit_columns(text, cfg):
    """兼容检索器的分栏、官网竖线写法、charN 和结构化 JSON。负面词不交给 LLM。"""
    from promptedit import EditError
    t = text.strip().removeprefix("[隐写识别]").strip()
    char_neg = {}
    if _COLUMN.search(t):
        pieces = _COLUMN.split(t)
        base, chars, neg = pieces[0].strip(), {}, []
        for label, value in zip(pieces[1::2], pieces[2::2]):
            value = value.strip()
            if label == "主提示词":
                base = value
            elif label.upper() == "UC":
                neg.append(value)
            else:
                num = int(re.search(r"\d+", label).group())
                (char_neg if "负向" in label else chars)[num] = value
        indices = sorted(chars)
        # 显式分栏的优先级高于正文中再次出现的 char1:、UC: 等文字。
        if chars:
            return {"positive": base, "negative": ", ".join(neg), "chars": [chars[i] for i in indices],
                    "char_neg": {j: char_neg.get(i, "") for j, i in enumerate(indices)}}
        t = base + ("\nUC: " + ", ".join(neg) if neg else "")
        char_neg = {num - 1: val for num, val in char_neg.items()}
    p = to_nai(t, cfg.get("nai_conv_weight", True), cfg.get("nai_strip_lora", True))
    if t.startswith("{") and _json_caption(t):
        obj = json.loads(t)
        neg = (obj.get("v4_negative_prompt") or {}).get("caption") or {}
        p["negative"] = neg.get("base_caption") or obj.get("uc") or obj.get("negative_prompt") or ""
        char_neg = {i: c.get("char_caption", "") for i, c in enumerate(neg.get("char_captions") or [])}
    else:
        loose = _loose_v4_caption(t)
        if loose and loose[3]:
            char_neg = loose[3]
    if not p["chars"]:
        pos = p["positive"]
        bars = [m.start() for m in _PIPE.finditer(pos) if m.group("bar")]
        columns = [pos[a+1:b].strip() for a, b in zip(bars, bars[1:]+[len(pos)])]
        if columns and all(columns):
            p["positive"] = pos[:bars[0]].strip()
            p["chars"] = columns
    if any(not c for c in p["chars"]):
        raise EditError("角色栏中有空栏，无法确定角色顺序")
    p["char_neg"] = char_neg
    return p


def edit_for_generation(settings, text, rewrite, *, preview_only=False):
    import promptedit
    limit = V5_CHAR_LIMIT if settings.get("nai_model", "").startswith("nai-diffusion-5") else 6
    fallback = "stop" if preview_only or not promptedit.needs_ai(settings) else promptedit.fallback_mode(settings)
    try:
        issue = "" if preview_only else promptedit.configuration_issue(settings)
        if issue:
            raise promptedit.EditError(issue)
        if not preview_only and promptedit.needs_ai(settings) and not rewrite:
            raise promptedit.EditError("未接入换角色用的 AI")
    except promptedit.EditError as exc:
        raise NaiError(f"替换未完成，未生图。{exc}", preflight=True) from None
    result = None
    try:
        result = _edit_columns(text, settings)
        if len(result["chars"]) > limit:
            raise promptedit.EditError(f"当前模型最多支持 {limit} 个角色栏")
        if not preview_only and promptedit.needs_ai(settings):
            plan = promptedit.request(result, settings)
            result = promptedit.finish(result, rewrite(plan), settings)
    except promptedit.EditError as exc:
        if fallback == "stop":
            raise NaiError(f"替换未完成，未生图。{exc}", preflight=True) from None
        reason = str(exc)
        log.info("换角色未完成（%s），按设置回退：%s", reason, promptedit.FALLBACKS[fallback])
        if result is None:
            result = to_nai(text, settings.get("nai_conv_weight", True) is not False, settings.get("nai_strip_lora", True) is not False)
        result = {**result, "fallback": reason, "fallback_mode": fallback, "skip_style": fallback == "raw"}
    except Exception as exc:
        if fallback == "stop":
            raise NaiError("替换未完成，未生图。请检查 AI 连接及原提示词格式。", preflight=True) from None
        reason = "AI 连接或返回格式异常"
        log.info("换角色出错（%s），按设置回退：%s", exc, promptedit.FALLBACKS[fallback])
        if result is None:
            result = to_nai(text, settings.get("nai_conv_weight", True) is not False, settings.get("nai_strip_lora", True) is not False)
        result = {**result, "fallback": reason, "fallback_mode": fallback, "skip_style": fallback == "raw"}
    if settings.get("nai_model") == "nai-diffusion-3":
        result["positive"] = ", ".join(s for s in [result["positive"], *result["chars"]] if s)
        result["chars"] = []
    return result


# 免费尺寸档位：照抄 Takoma 生图页「图像设置」里的拖动条（Normal、Small 两类各 9 档，面积都在 1024×1024 以内）。
# 只要尺寸是这里面的、步数不超过 28，就不会扣 Anlas。Large、Wallpaper 超过免费面积，会扣费，不放进来。
# 顺序：标准三档在最前（和 NovelAI 官网的 Normal Portrait / Landscape / Square 一样），其余按拖动条从竖到横。
FREE_SIZES = [
    (832, 1216, "2:3", "标准"), (1216, 832, "3:2", "标准"), (1024, 1024, "1:1", "标准"),
    (640, 1536, "9:21", "Normal"), (768, 1344, "9:16", "Normal"), (896, 1152, "3:4", "Normal"),
    (1152, 896, "4:3", "Normal"), (1344, 768, "16:9", "Normal"), (1536, 640, "21:9", "Normal"),
    (384, 960, "9:21", "Small"), (448, 832, "9:16", "Small"), (512, 768, "2:3", "Small"), (576, 704, "3:4", "Small"),
    (640, 640, "1:1", "Small"), (704, 576, "4:3", "Small"), (768, 512, "3:2", "Small"), (832, 448, "16:9", "Small"),
    (960, 384, "21:9", "Small"),
]
FREE_SIZE_SET = {(w, h) for w, h, _r, _c in FREE_SIZES}


def nearest_free_size(w, h):
    """不在免费档位里的尺寸（以前存的、或者别处传来的）：换成比例最接近的标准档 / Normal 档"""
    if (w, h) in FREE_SIZE_SET:
        return w, h
    r = math.log(max(w, 1) / max(h, 1))
    best = min((x for x in FREE_SIZES if x[3] != "Small"), key=lambda x: abs(math.log(x[0] / x[1]) - r))
    return best[0], best[1]


def pick_size(settings):
    return nearest_free_size(int(settings.get("nai_width") or 832), int(settings.get("nai_height") or 1216))


# 要传图的功能（精准参考每张扣 5 Anlas，其他的预览图也用不上）：一律不发
_PAID_KEYS = ("image", "mask", "reference_image", "reference_image_multiple", "reference_strength_multiple",
              "reference_information_extracted_multiple", "director_reference_images", "director_reference_descriptions",
              "director_reference_strength_values", "director_reference_secondary_strength_values",
              "director_reference_information_extracted")


# Takoma 的 V5 能量（n5_balance.available_credits）：一张标准图（1024×1024、23 步）= 26 点（只用来显示还剩约几张）
STD_CREDITS = 26


def paid_features(body, extra_headers=None):
    """这张图会不会扣 Anlas：按 NovelAI / Takoma 的付费规则看请求本身，返回原因列表（空 = 免费）"""
    p = body.get("parameters") or {}
    why = []
    w, h = int(p.get("width") or 0), int(p.get("height") or 0)
    if (w, h) not in FREE_SIZE_SET:
        why.append(f"尺寸 {w}×{h} 不是免费档位")
    if int(p.get("steps") or 0) > FREE_MAX_STEPS:
        why.append(f"{p.get('steps')} 步，超过 {FREE_MAX_STEPS} 步")
    if int(p.get("n_samples") or 1) != 1:
        why.append(f"一次 {p.get('n_samples')} 张")
    if any(p.get(k) not in (None, [], "", 0) for k in _PAID_KEYS):
        why.append("带参考图 / 底图")
    if body.get("action", "generate") != "generate":
        why.append(f"不是普通文生图（{body.get('action')}）")
    if any("paid" in str(k).lower() for k in (extra_headers or {})):
        why.append("带“额度用完改扣 Anlas”的请求头")
    return why


def enforce_free(params):
    """不管设置和额外参数怎么写，发出去的请求一定在免费规格内：一次一张、不超过 1024×1024、不超过 28 步、不带图。"""
    params["n_samples"] = 1
    params["steps"] = max(1, min(int(params.get("steps") or 23), FREE_MAX_STEPS))
    params["width"], params["height"] = nearest_free_size(int(params.get("width") or 832), int(params.get("height") or 1216))
    for k in _PAID_KEYS:
        params.pop(k, None)
    return params


# ---------------------------------------------------------------- V5
# 照着 NAI Task Editor（它照搬 takoma 对官网的逆向）的 V5 协议：质量词拼进正向、负面预设词拼进负面，
# 再用 tag_hint 告诉上游用了哪一档。预设词原文逐字照抄，不要“顺手规范化”。
V5_CURATED = "nai-diffusion-5-curated"
V5_TURBO = "nai-diffusion-5-full-medium"          # 官网叫 Turbo
TURBO_FIXED = {"steps": 14, "sampler": "k_euler_ancestral", "uc": "heavy"}   # 官网不给改；用户负面词不参与
V5_SAMPLERS = ["k_euler_ancestral", "k_euler", "k_dpmpp_2s_ancestral", "k_dpmpp_2m_sde", "k_dpmpp_2m", "k_dpmpp_sde"]
TAG_HINT_IDS = ["none", "standard", "heavy", "light", "humanFocus", "furryFocus",
                "lowQualityPlusBadAnatomy", "lowQuality", "badAnatomy"]
V5_QUALITY = {"standard": "very aesthetic, masterpiece, no text", "light": "very aesthetic, amazing quality, no text", "none": ""}
_UC_HEAVY = ("lowres, artistic error, film grain, scan artifacts, worst quality, bad quality, jpeg artifacts, very displeasing, "
             "chromatic aberration, dithering, halftone, screentone, multiple views, logo, too many watermarks, negative space, blank page")
V5_UC = {
    "heavy": _UC_HEAVY,
    "light": "lowres, bad hands, bad anatomy, artistic error, sepia, white haze, worst quality, very displeasing, jpeg artifacts, 0::ai-generated::",
    "furryFocus": "{worst quality}, distracting watermark, unfinished, bad quality, {widescreen}, upscale, {sequence}, {{grandfathered content}}, blurred foreground, chromatic aberration, sketch, everyone, [sketch background], simple, [flat colors], ych (character), outline, multiple scenes, [[horror (theme)]], comic",
    "humanFocus": _UC_HEAVY + ", @_@, mismatched pupils, glowing eyes, bad anatomy",
    "none": "",
}
UC_FROM_V4 = {0: "heavy", 1: "light", 2: "humanFocus", 3: "none"}   # 旧设置 nai_uc_preset 的编号 → V5 档位
_TEXT_BLOCK_RE = re.compile(r"(?:^|\s|[,.:\[\]{}、。])text:(?!:)", re.I)


def is_turbo(model):
    return model == V5_TURBO


TRANSPARENT_TAG = "transparent background"     # 透明背景：插在质量后缀最前面（质量词选“不加”时只剩它）


def v5_quality_suffix(preset, transparent=False):
    suffix = V5_QUALITY.get(preset, "")
    if transparent:
        suffix = f"{TRANSPARENT_TAG}, {suffix}" if suffix else TRANSPARENT_TAG
    return suffix


def v5_apply_quality(prompt, preset, transparent=False):
    """质量词拼在第一段的 text: 之前，不是整串末尾（否则会被当成要画的文字）。"""
    return v5_insert_before_text(prompt, v5_quality_suffix(preset, transparent))


def v5_insert_before_text(prompt, suffix):
    """把一串词拼到第一段画面描述的末尾（text: 文字块之前）。"""
    if not suffix:
        return prompt
    first = prompt.split("|")[0]
    m = _TEXT_BLOCK_RE.search(first)
    end = m.start() if m else len(first)
    desc, rest = prompt[:end], prompt[end:]
    at_start = bool(m) and m.start() == 0 and m.group(0).lower() == "text:"
    wrapped = f"{desc}, {suffix}" if desc else suffix
    return wrapped + (", " if at_start and wrapped else "") + rest


# 自动文字块（照 NAI Task Editor / 官网）：提示词里引号中的文字，自动在最后补一段 teXt: 文字块，模型才会把它画成字。
# 前缀就是大小写混写的 teXt:（实测 text: 不出字），不要改；提示词里已经手写了 text: 就不补。
AUTO_TEXT_PREFIX = "teXt:"
QUOTE_PAIRS = {'"': '"', "\u201c": "\u201d", "\u300c": "\u300d", "'": "'", "\u2018": "\u2019"}
CJK_RE = re.compile("[\u3000-\u303f\u3040-\u309f\u30a0-\u30ff\uff00-\uff9f\u4e00-\u9faf\u3400-\u4dbf]")


def _quoted_segments(text):
    found, i, n = [], 0, len(text)
    while i < n:
        closing = QUOTE_PAIRS.get(text[i])
        # 直单引号只有前面是开头 / 空白 / 逗号 / 句号时才算开引号（否则是 don't 的撇号）
        if closing is None or (text[i] == "'" and i > 0 and not re.match(r"[\s,.]", text[i - 1])):
            i += 1
            continue
        skip_apos = closing in ("'", "\u2019")      # 单引号收尾要跳过词内撇号：it's
        end = i + 1
        while end < n and (text[end] != closing or (skip_apos and end + 1 < n and (text[end + 1].isalnum()))):
            end += 1
        if end >= n:
            i += 1
            continue
        inner = text[i + 1:end].strip()
        if inner:
            found.append(inner)
        i = end + 1
    return found


def v5_text_block(prompt, chars=()):
    """要补的 teXt: 块；没有引号内容、或已经手写了 text: 时返回 None"""
    if _TEXT_BLOCK_RE.search(prompt) or any(_TEXT_BLOCK_RE.search(c) for c in chars):
        return None
    per = [_quoted_segments(prompt)] + [_quoted_segments(c) for c in chars if c]
    joined = "".join(x for seg in per for x in seg)
    if joined and len(CJK_RE.findall(joined)) / len(joined) > 0.3:     # 中日文：每段里的顺序反过来（官网行为）
        per = [list(reversed(seg)) for seg in per]
    segs = [x for seg in per for x in seg]
    return f"{AUTO_TEXT_PREFIX} " + "\n\n".join(segs) if segs else None


def v5_append_text_block(prompt, chars=()):
    block = v5_text_block(prompt, chars)
    if not block:
        return prompt
    trimmed = re.sub(r"[\s,]+$", "", prompt)
    return f"{trimmed}, {block}" if trimmed else block


def v5_negative(user_neg, uc, model, prompt_with_quality):
    """负面预设词拼在第一段最前面；Turbo 只用 Heavy、不带用户负面词；非 Curated 且提示词没提 nsfw 时最前面加 nsfw。"""
    if is_turbo(model):
        uc, user_neg = TURBO_FIXED["uc"], ""
    prefix = V5_UC.get(uc, "")
    segs = (user_neg or "").split("|")
    if prefix:
        segs[0] = prefix if segs[0] == "" else f"{prefix}, {segs[0]}"
    joined = "|".join(segs)
    add_nsfw = model != V5_CURATED and uc != "none" and prefix and "nsfw" not in prompt_with_quality.lower()
    return f"nsfw, {joined}" if add_nsfw else joined


def build_v5_payload(settings, p, model, w, h, steps, seed, user_neg):
    turbo = is_turbo(model)
    quality = settings.get("nai_quality_preset")
    quality = quality if quality in V5_QUALITY else "standard"
    uc = settings.get("nai_uc")
    uc = TURBO_FIXED["uc"] if turbo else (uc if uc in V5_UC else "heavy")
    transparent = bool(settings.get("nai_transparent"))
    # 编译顺序同官网：质量词（含透明词）→ 负面预设 → 自动文字块
    positive = v5_apply_quality(p["positive"], quality, transparent)
    negative = v5_negative(user_neg, uc, model, positive)
    if settings.get("nai_auto_text", True):
        positive = v5_append_text_block(positive, p["chars"][:V5_CHAR_LIMIT])
    sampler = settings.get("nai_sampler") or "k_euler_ancestral"
    sampler = TURBO_FIXED["sampler"] if turbo else (sampler if sampler in V5_SAMPLERS else "k_euler_ancestral")
    chars = [{"prompt": c, "negative": p.get("char_neg", {}).get(i, ""), "center": {"x": 0.5, "y": 0.5}}
             for i, c in enumerate(p["chars"][:V5_CHAR_LIMIT])]
    params = {"params_version": 4, "width": w, "height": h, "scale": float(settings.get("nai_scale") or 5),
              "sampler": sampler, "steps": TURBO_FIXED["steps"] if turbo else steps, "seed": seed, "n_samples": 1}
    if not turbo:
        params["cfg_rescale"] = cfg_rescale(settings)          # Turbo 不发 CFG Rescale
    params.update({
        "noise_schedule": "karras", "negative_prompt": negative,
        "qualityPresetId": quality, "ucPresetId": uc,
        "tag_hint_qt": TAG_HINT_IDS.index(quality), "tag_hint_uc_preset": TAG_HINT_IDS.index(uc),
        "straight_alpha": True, "autoSmea": False, "dynamic_thresholding": False, "controlnet_strength": 1,
        "legacy": False, "add_original_image": True, "legacy_v3_extend": False, "legacy_uc": False,
        "use_coords": False, "normalize_reference_strength_multiple": True, "inpaintImg2ImgStrength": 1,
        "image_format": "png",
        "v4_prompt": {"caption": {"base_caption": positive,
                                  "char_captions": [{"char_caption": c["prompt"], "centers": [c["center"]]} for c in chars]},
                      "use_coords": False, "use_order": True},
        "v4_negative_prompt": {"caption": {"base_caption": negative,
                                           "char_captions": [{"char_caption": c["negative"], "centers": [c["center"]]} for c in chars]},
                               "legacy_uc": False},
    })
    if transparent:
        params["tag_hint_transparent_background"] = True
    if sampler == "k_euler_ancestral":
        params.update(deliberate_euler_ancestral_bug=False, prefer_brownian=True)
    if chars:
        params["characterPrompts"] = [{"prompt": c["prompt"], "uc": c["negative"], "center": c["center"], "enabled": True} for c in chars]
    return {"input": positive, "model": model, "action": "generate", "parameters": params,
            "recaptcha_token": "", "use_new_shared_trial": True}


NOISE_SCHEDULES = ["native", "karras", "exponential", "polyexponential"]
SAMPLERS = V5_SAMPLERS + ["ddim"]     # ddim 只有 V3 能用


def cfg_rescale(settings):
    """提示词引导重缩放（官网 Prompt Guidance Rescale）：0～1"""
    try:
        return round(max(0.0, min(1.0, float(settings.get("nai_cfg_rescale") or 0))), 2)
    except (TypeError, ValueError):
        return 0.0


def fixed_seed(settings):
    """设置里填了种子就用它（0～4294967295），没填返回 None（每次随机）"""
    v = str(settings.get("nai_seed") or "").strip()
    if v.isdigit() and int(v) <= 4294967295:
        return int(v)
    return None


def add_affixes(prompt, settings, v5, *, skip_style=False):
    """画风串始终排在固定前缀之前。后缀在 V5 的 text: 文字块之前。"""
    from promptedit import style_prefix
    pre = (settings.get("nai_prefix") or "").strip().strip(",").strip()
    suf = (settings.get("nai_suffix") or "").strip().strip(",").strip()
    style = "" if skip_style else style_prefix(settings)
    prompt = ", ".join(part for part in (style, pre, prompt) if part)
    if suf:
        prompt = v5_insert_before_text(prompt, suf) if v5 else (f"{prompt}, {suf}" if prompt else suf)
    return prompt


def build_payload(settings, text, free_only=False, seed=None, *, edited=None):
    p = dict(edited) if edited is not None else to_nai(
        text, settings.get("nai_conv_weight", True) is not False, settings.get("nai_strip_lora", True) is not False)
    model = settings.get("nai_model") or "nai-diffusion-4-5-full"
    v5 = model.startswith("nai-diffusion-5")
    p["positive"] = add_affixes(p["positive"], settings, v5, skip_style=bool(p.get("skip_style")))
    if not p["positive"] and not p["chars"]:
        raise NaiError("这条内容整理不出能用的正向提示词")
    w, h = pick_size(settings)
    steps = min(int(settings.get("nai_steps") or 23), FREE_MAX_STEPS)
    if seed is None:
        seed = fixed_seed(settings)
    if seed is None:
        seed = random.randint(1, 4294967295)
    # 负面提示词 = 提示词里自带的 + 设置里填的
    user_neg = ", ".join(x for x in ((p["negative"] or "").strip(), (settings.get("nai_negative") or "").strip()) if x)
    if v5:
        body = build_v5_payload(settings, p, model, w, h, steps, seed, user_neg)
        _merge_extra(settings, body["parameters"])
        enforce_free(body["parameters"])
        return body
    v3 = model == "nai-diffusion-3"
    sampler = settings.get("nai_sampler") or "k_euler_ancestral"
    if sampler not in SAMPLERS or (sampler == "ddim" and not v3):
        sampler = "k_euler_ancestral"
    noise = settings.get("nai_noise") if settings.get("nai_noise") in NOISE_SCHEDULES else "karras"
    chars = [{"char_caption": c, "centers": [{"x": 0.5, "y": 0.5}]} for c in p["chars"][:6]]
    params = {
        "params_version": 3,
        "width": w, "height": h,
        "scale": float(settings.get("nai_scale") or 5),
        "sampler": sampler,
        "steps": steps,
        "n_samples": 1,
        "seed": seed,
        # 和 NAI Task Editor 一样：V3 / V4 / V4.5 的质量词、负面预设由网页端拼进提示词，接口不管，这里不开
        "ucPreset": 0, "qualityToggle": False,
        "cfg_rescale": cfg_rescale(settings),
        "sm": False, "sm_dyn": False, "autoSmea": False,
        "dynamic_thresholding": bool(settings.get("nai_decrisp")),        # 官网 Decrisper
        "legacy": False, "legacy_v3_extend": False, "add_original_image": True,
        "negative_prompt": user_neg,
        "v4_prompt": {"caption": {"base_caption": p["positive"], "char_captions": chars},
                      "use_coords": False, "use_order": True},
        "v4_negative_prompt": {"caption": {"base_caption": user_neg,
                                           "char_captions": [{"char_caption": p.get("char_neg", {}).get(i, ""),
                                                              "centers": c["centers"]} for i, c in enumerate(chars)]},
                               "legacy_uc": False},
    }
    if noise != "native":
        params["noise_schedule"] = noise
    if settings.get("nai_variety"):          # 官网 Variety+：前几步不用引导，构图更多变
        params["skip_cfg_above_sigma"] = round((w * h / 1011712) ** 0.5 * 19, 4)
    if sampler == "k_euler_ancestral" and noise != "native":
        params["prefer_brownian"] = True
    if v3:   # V3 没有结构化提示词，负面词放在 uc
        for k in ("v4_prompt", "v4_negative_prompt"):
            params.pop(k, None)
        params["params_version"] = 1
        params["uc"] = user_neg
    _merge_extra(settings, params)
    enforce_free(params)
    return {"input": p["positive"], "model": model, "action": "generate", "parameters": params}


def preview(settings, text):
    """不出图、不联网：按现在的设置把这段提示词整理成真正会发出去的样子，给设置页的「试一试」用。"""
    model = settings.get("nai_model") or "nai-diffusion-4-5-full"
    # 预览沿用实际生图的分栏和加词步骤，跳过需要模型参与的角色替换。
    local = None
    if settings.get("nai_edit_mode", "off") != "off":
        local = edit_for_generation(settings, text, None, preview_only=True)
    body = build_payload(settings, text, seed=fixed_seed(settings) or 0, edited=local)
    pr = body["parameters"]
    names = dict(MODELS)
    v4 = pr.get("v4_prompt", {}).get("caption", {})
    v4n = pr.get("v4_negative_prompt", {}).get("caption", {})
    chars = [{"prompt": c.get("char_caption", ""), "negative": (v4n.get("char_captions") or [{}] * 9)[i].get("char_caption", "")}
             for i, c in enumerate(v4.get("char_captions") or [])]
    want_w, want_h = int(settings.get("nai_width") or 832), int(settings.get("nai_height") or 1216)
    notes = []
    if settings.get("nai_edit_mode") in ("character", "both"):
        notes.append("这里只预览本地整理结果。正式生图时才调用 AI 换角色，卡片保留原文。")
    if (pr["width"], pr["height"]) != (want_w, want_h):
        notes.append(f"{want_w}×{want_h} 不是免费档位，会换成比例最接近的 {pr['width']}×{pr['height']}")
    if is_turbo(model):
        notes.append("V5 Full Turbo：步数固定 14、采样器固定 Euler Ancestral、负面预设固定 Heavy，你填的负面提示词不用")
    if AUTO_TEXT_PREFIX in body["input"]:
        notes.append("提示词里引号中的文字，已经在最后补成 teXt: 文字块（模型才会把它画成字）")
    return {"ok": True, "model": model, "model_name": names.get(model, model), "width": pr["width"], "height": pr["height"],
            "steps": pr["steps"], "sampler": pr["sampler"], "scale": pr["scale"], "seed": fixed_seed(settings),
            "positive": body["input"], "negative": pr.get("negative_prompt") or pr.get("uc") or "", "chars": chars,
            "notes": notes}


def _merge_extra(settings, params):
    extra = settings.get("nai_extra")
    if extra:
        try:
            params.update(json.loads(extra) if isinstance(extra, str) else extra)
        except ValueError:
            pass


def _request(url, token, body=None, timeout=180, extra_headers=None):
    """返回 (内容, 响应头)。"""
    headers = {"Authorization": f"Bearer {token}", "User-Agent": "PromptCatcher/1.0"}
    # 不管谁传进来，名字里带 paid 的请求头（比如 Takoma 的 X-Takoma-N5-Paid：额度用完改扣 Anlas）一律不发
    headers.update({k: v for k, v in (extra_headers or {}).items() if "paid" not in k.lower()})
    data = None
    if body is not None:
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method="POST" if body is not None else "GET")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return r.read(), r.headers
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        try:
            j = json.loads(raw)
        except ValueError:
            j = {}
        code = j.get("error_code") if isinstance(j, dict) else ""
        server_msg = j.get("message") if isinstance(j, dict) and isinstance(j.get("message"), str) and j.get("message") != code else ""
        text = TAKOMA_CODE_TEXT.get(code or "") or {
            400: "参数不对（模型、尺寸或采样器不认）", 401: "密钥无效、过期、冻结或吊销", 402: "额度或 Anlas 不够了",
            403: "没有权限（订阅或套餐不含 API）", 404: "这个服务不支持这个接口", 409: "这张图已经生成过了",
            413: "请求太大", 422: "参数和上一次请求对不上", 429: "请求太频繁（同时只能生成一张）",
            500: "服务器出错", 503: "暂时没有空闲的生图名额"}.get(e.code, "请求失败")
        try:
            wait = int(float(e.headers.get("Retry-After") or 0))
        except ValueError:
            wait = 0
        rid = j.get("request_id") if isinstance(j, dict) else ""
        tag = f"（{code} {rid}）".replace(" ）", "）") if code or rid else ""
        if code in UPSTREAM_CODES:   # 服务器原话是英文的“Anlas 不够”，容易误会成自己的余额没了，这里不带上
            raise NaiError(f"HTTP {e.code} {text}{tag}", e.code, wait=wait, upstream=True) from None
        msg = f"HTTP {e.code} {text}" + (f"：{server_msg[:160]}" if server_msg and server_msg not in text else "") + tag
        fatal = e.code in (401, 402, 403) or code == "E_RATE_LIMIT_DAILY_QUOTA"
        raise NaiError(msg, e.code, retry=e.code in (429, 500, 502, 503, 504) and not fatal, wait=wait, fatal=fatal) from None
    except urllib.error.URLError as e:
        raise NaiError(f"连不上服务器：{e.reason}（需要代理的话，请设置系统代理）", retry=True) from None
    except TimeoutError:
        raise NaiError(f"等了 {timeout} 秒服务器还没有回应", 504, retry=True) from None
    except (ConnectionError, http.client.HTTPException):
        raise NaiError("和服务器的连接中途断开了", 502, retry=True) from None


def _with_prompt(png, body):
    """服务丢失提示词时补入标准 PNG 文字块。已有完整参数时原文件直接落盘。"""
    import imgmeta
    data = imgmeta.read_meta(png) or {}
    params = body["parameters"]
    caption = params.get("v4_prompt", {}).get("caption", {})
    chars = [c["char_caption"] for c in caption.get("char_captions", [])]
    if data.get("positive") == body["input"] and [c["prompt"] for c in data.get("characters", [])] == chars:
        return png
    if not png.startswith(b"\x89PNG\r\n\x1a\n"):
        from PIL import Image
        out = io.BytesIO()
        with Image.open(io.BytesIO(png)) as im:
            im.save(out, "PNG")
        png = out.getvalue()
    if png[-8:-4] != b"IEND":
        raise NaiError("生成图片缺少 PNG 结束标记")
    # 仅存绘画参数。登录码、密钥、AI 会话和群聊来源不进入文件。
    keys = ("v4_prompt", "v4_negative_prompt", "width", "height", "seed", "scale", "steps", "sampler", "noise_schedule")
    comment = {k: params[k] for k in keys if k in params}
    comment.update(prompt=body["input"], uc=params.get("negative_prompt") or params.get("uc") or "",
                   model_name=body["model"])
    def chunk(key, value):
        blob = b"iTXt" + key + b"\0\0\0\0\0" + value.encode("utf-8")
        return struct.pack(">I", len(blob) - 4) + blob + struct.pack(">I", zlib.crc32(blob))
    blocks = chunk(b"Description", body["input"]) + chunk(b"Comment", json.dumps(comment, ensure_ascii=False))
    return png[:-12] + blocks + png[-12:]


class NovelAI:
    def __init__(self, settings, data_dir):
        import paths
        self.settings = settings
        self.dir = paths.previews_dir(data_dir)
        os.makedirs(self.dir, exist_ok=True)
        self._later_fails = 0          # 自动生成连续几次“过一会儿再试”了（决定下次等多久）
        self._put_back = {}            # 提示词编号 → 因为服务器出错放回去几次了
        self.status = {"busy": False, "done": 0, "failed": 0, "last_error": "", "last_at": 0, "auto_paused": "",
                       "anlas_stop": "",   # 旧版：发现 Anlas 变少后停止出图（现在不再按余额变化判断，留着兼容）
                       "quota_wait_until": 0, "quota_msg": "",   # 额度不够这张图：等到这个时间再试
                       "account": None}     # 最近一次查到的账号情况（给设置页显示）
        self._safe = None      # 确认过不会扣 Anlas 的 (出图服务, 地址, 密钥)


    def provider(self):
        p = self.settings.get("nai_provider") or "nai"
        return p if p in PROVIDERS else "nai"

    def base(self):
        return (self.settings.get("nai_base") or PROVIDERS[self.provider()]["base"]).rstrip("/")   # 测试时可以指到别的地址

    def token(self, provider=None, raw=None):
        """当前服务商的密钥：NovelAI 是 pst- Token，Takoma 是规整后的登录码。"""
        p = provider or self.provider()
        if p == "takoma":
            return normalize_takoma_code(raw if raw is not None else self.settings.get("takoma_code") or "")
        return (raw if raw is not None else self.settings.get("nai_token") or "").strip()

    def check(self, provider=None, raw=None):
        """测试密钥：只查一下订阅信息，不生成图、不花额度。"""
        p = provider or self.provider()
        tk = self.token(p, raw if raw else None)
        if not tk:
            return {"ok": False, "message": "Takoma 登录码格式不对（应该是 XXXX-XXXX-XXXX-XXXX）" if p == "takoma" and (raw or self.settings.get("takoma_code"))
                    else ("还没填 Takoma 登录码" if p == "takoma" else "还没填 NovelAI 的 API Token")}
        base = (self.settings.get("nai_base") or PROVIDERS[p]["base"]).rstrip("/")
        if not raw and p == self.provider():
            self.account()     # 查的是正在用的账号：顺便更新设置页上显示的额度和余额
        try:
            raw_body, _ = _request(base + "/user/subscription", tk, None, timeout=20)
            info = json.loads(raw_body.decode("utf-8", "replace") or "{}")
        except NaiError as e:
            if e.code in (404, 405):
                return {"ok": True, "message": "没法预先检查密钥（接口不同），可以直接点「生成」试试"}
            return {"ok": False, "message": str(e)}
        except ValueError:
            return {"ok": True, "message": "密钥可以用（订阅信息格式没看懂，不影响生成）"}
        tsl = info.get("trainingStepsLeft") if isinstance(info.get("trainingStepsLeft"), dict) else {}
        if p == "takoma":
            parts = ["登录码可以用", "Takoma " + ((info.get("takoma") or {}).get("tier_name") or "")]
            exp = info.get("expiresAt") or 0
            if exp >= 4102444800:
                parts.append("长期有效")
            elif exp:
                parts.append("到期 " + time.strftime("%Y-%m-%d", time.localtime(exp)))
            tko = info.get("takoma") if isinstance(info.get("takoma"), dict) else {}
            n5 = (tko.get("n5_balance") or {}).get("available_credits") if isinstance(tko.get("n5_balance"), dict) else None
            pct = (info.get("usage") or {}).get("percent")
            if isinstance(n5, (int, float)):
                parts.append(f"V5 约 {int(n5 // STD_CREDITS)} 张标准图")
            elif isinstance(pct, (int, float)):
                parts.append(f"V5 约 {round(17.3 * pct)} 张")
            cont = tko.get("api_anlas_continuation")
            parts.append("额度用完自动扣 Anlas：关（安全）" if cont is False else
                         "⚠ 额度用完自动扣 Anlas：开着！不会用它出图，请找 Takoma 客服关掉" if cont is True else
                         "⚠ 查不到「额度用完自动扣 Anlas」开关，为了安全不会出图")
            if isinstance(tsl.get("fixedTrainingStepsLeft"), (int, float)):
                parts.append(f"{tsl['fixedTrainingStepsLeft']} Anlas")
            return {"ok": True, "message": " · ".join(x.strip() for x in parts if x.strip())}
        tier = info.get("tier")
        names = {0: "免费账号", 1: "Tablet", 2: "Scroll", 3: "Opus"}
        msg = "Token 可以用。"
        if tier is not None:
            msg += f"订阅：{names.get(tier, tier)}。"
            if tier != 3:
                msg += "不是 Opus，出图会扣 Anlas，所以不会用这个账号出图。"
        total = sum(v for v in tsl.values() if isinstance(v, (int, float)))
        if tsl:
            msg += f"剩余 Anlas：{total}。"
        return {"ok": True, "message": msg, "tier": tier}

    def account(self):
        """查一下账号（这个接口不收费）：订阅档位、Anlas 余额；Takoma 还有 V5 能量和「额度用完自动扣 Anlas」开关。
        查不到返回 None。"""
        try:
            raw, _ = _request(self.base() + "/user/subscription", self.token(), None, timeout=20)
            info = json.loads(raw.decode("utf-8", "replace") or "{}")
        except Exception:
            return None
        if not isinstance(info, dict):
            return None
        tsl = info.get("trainingStepsLeft") if isinstance(info.get("trainingStepsLeft"), dict) else {}
        nums = [v for v in tsl.values() if isinstance(v, (int, float)) and not isinstance(v, bool)]
        acc = {"provider": self.provider(), "tier": info.get("tier"), "anlas": sum(nums) if nums else None, "at": int(time.time())}
        tk = info.get("takoma") if isinstance(info.get("takoma"), dict) else None
        if tk is not None:
            n5 = tk.get("n5_balance") if isinstance(tk.get("n5_balance"), dict) else {}
            num = lambda v: v if isinstance(v, (int, float)) and not isinstance(v, bool) else None
            daily = None
            for b in n5.get("buckets") or []:
                if isinstance(b, dict) and num(b.get("daily_recovery_credits")) is not None:
                    daily = (daily or 0) + b["daily_recovery_credits"]
            cont = tk.get("api_anlas_continuation")
            acc.update(continuation=cont if isinstance(cont, bool) else None,      # True = 额度用完后自动扣 Anlas
                       n5=num(n5.get("available_credits")), n5_reserved=num(n5.get("reserved_credits")),
                       n5_daily=daily, negative=bool((info.get("usage") or {}).get("isNegative")),
                       tier_name=tk.get("tier_name") if isinstance(tk.get("tier_name"), str) else "")
        self.status["account"] = acc
        if self._charges(acc):
            self._safe = None
        return acc

    @staticmethod
    def _charges(acc):
        """这个账号出免费规格的图也会扣 Anlas 吗？会就返回原因。（不看余额，用户自己在别处花了多少都不管）"""
        if acc["provider"] == "nai" and acc.get("tier") != 3:
            return "这个 NovelAI 账号不是 Opus（或者查不到订阅档位），出图会扣 Anlas，所以没有发出请求"
        if acc["provider"] == "takoma" and acc.get("continuation") is not False:
            return ("这个 Takoma 登录码开着「额度用完后自动扣 Anlas」（或者查不到这个开关），为了不扣 Anlas，不出图。"
                    "请找 Takoma 客服关掉，关掉后在「设置 → NAI 生成」点「恢复出图」")
        return ""

    def preflight(self, body, extra_headers=None):
        """发请求之前看这张图有没有“付费图”的特征，有一样就不发（不看余额变化、不管别处花了多少 Anlas）。
        账号会不会扣费几乎不变，同一个密钥确认过一次就不再查；换密钥、点「恢复出图」、重启后才再查一次。"""
        why = paid_features(body, extra_headers)
        if why:
            raise NaiError("这张图有付费的特征（" + "、".join(why) + "），会扣 Anlas，所以没有发出请求", 402, fatal=True, preflight=True)
        who = (self.provider(), self.base(), self.token())
        if self._safe == who:
            return {}
        acc = self.account()
        if not acc:
            raise NaiError("查不到账号情况，没法确认会不会扣 Anlas，这次没有发出请求（过几分钟自动再试）", preflight=True, quota_wait=300)
        why = self._charges(acc)
        if why:
            raise NaiError(why, 402, fatal=True, preflight=True)
        self._safe = who
        return acc

    def resume(self):
        """用户处理好以后恢复出图"""
        self._later_fails, self._safe = 0, None
        self.status.update(anlas_stop="", auto_paused="", quota_wait_until=0, quota_msg="")

    def _later_wait(self, server_wait, auto):
        """过多少秒再试。连着失败越多次等得越久；服务器说了等多久就听它的。"""
        left = int((self.status.get("quota_wait_until") or 0) - time.time())
        if not auto and left > 0:      # 自动生成正等着，这时手动点的又失败了：不改变原来的等待时间
            return left
        step = LATER_WAITS[min(self._later_fails, len(LATER_WAITS) - 1)]
        if auto:
            self._later_fails += 1
            step = max(step, int(float(self.settings.get("nai_auto_interval") or 120)))   # 不比两张之间的间隔更短
        return server_wait if 60 <= server_wait <= 6 * 3600 else step

    def generate(self, text, key, free_only=False, seed=None, meta=None, *, rewrite=None, title="", skip_edit=False):
        """生成一张，按手动/自动分目录保存成 previews/手动生成|自动生成/<日期_标题_短号>.png；返回预览信息 dict。失败抛 NaiError。
        只发不扣 Anlas 的请求：免费规格（build_payload 里强制）、不带“额度用完改扣 Anlas”的请求头；
        NovelAI 官方只给 Opus 出图；Takoma 开着“额度用完自动扣 Anlas”就不发。"""
        prov = self.provider()
        meta = meta if meta is not None else {}
        meta.update(provider=prov, asked_model=self.settings.get("nai_model") or "nai-diffusion-4-5-full")
        tk = self.token()
        if not tk:
            raise NaiError("还没填 Takoma 登录码（设置 → NAI 生成）" if prov == "takoma" else "还没填 NovelAI 的 API Token（设置 → NAI 生成）",
                           401, fatal=True)
        if self.status.get("anlas_stop"):
            raise NaiError(self.status["anlas_stop"], 402, fatal=True, preflight=True)
        cfg = dict(self.settings)
        if skip_edit:
            cfg["nai_edit_mode"] = "off"
        edit = cfg.get("nai_edit_mode", "off") != "off"
        edited = edit_for_generation(cfg, text, rewrite) if edit else None
        if edit and any(self.settings.get(k) != v for k, v in cfg.items() if k.startswith("nai_") or k == "takoma_code"):
            raise NaiError("替换期间生图设置有变动，请重新生成", preflight=True)
        body = build_payload(cfg, text, free_only, seed, edited=edited)
        bp = body["parameters"]
        meta.update(asked_model=body["model"], width=bp.get("width"), height=bp.get("height"), steps=bp.get("steps"))
        import uuid
        extra = {"Idempotency-Key": uuid.uuid4().hex} if prov == "takoma" else {}
        # 发之前：有付费特征、NovelAI 账号不是 Opus、Takoma 开着自动扣 Anlas、V5 额度不够这张——任何一样都不发
        before = self.preflight(body, extra)
        meta["anlas_before"] = before.get("anlas")
        # 手动点的：人在等着，原地多试几次。自动的：不原地等，放回去过一会儿再试
        waits = [] if free_only else self.settings.get("nai_retry_waits") or [30, 60, 90]
        for attempt in range(len(waits) + 1):
            try:
                raw, hdrs = _request(self.base() + "/ai/generate-image", tk, body, extra_headers=extra)
                break
            except NaiError as e:
                if e.retry and attempt < len(waits):
                    w = min(max(e.wait, 1), 180) if e.wait else waits[attempt]
                    log.info("%s 暂时不可用（%s），%d 秒后重试", PROVIDERS[prov]["name"], e, w)
                    time.sleep(w)
                    self.preflight(body, extra)
                    continue
                later = e.busy if free_only else e.upstream
                if free_only and e.retry and not e.busy and self._put_back.get(key, 0) < LATER_MAX:
                    self._put_back[key] = self._put_back.get(key, 0) + 1
                    later = True
                if later:
                    qw = self._later_wait(e.wait, auto=free_only)
                    tail = f"自动生成 {max(1, round(qw / 60))} 分钟后再试" if self.settings.get("nai_mode") == "auto" else "过一会儿再点一次试试"
                    raise NaiError(f"{e}，{tail}", e.code, quota_wait=qw) from None
                raise
        ctype = hdrs.get("Content-Type", "")
        effective = hdrs.get("X-Takoma-Effective-Model") or body["model"]
        png = None
        if raw[:2] == b"PK":
            with zipfile.ZipFile(io.BytesIO(raw)) as z:
                names = [n for n in z.namelist() if n.lower().endswith((".png", ".webp", ".jpg"))]
                if names:
                    png = z.read(names[0])
        elif raw[:8] == b"\x89PNG\r\n\x1a\n":
            png = raw
        if not png:
            raise NaiError(f"NovelAI 返回的不是图片（{ctype}）：{raw[:120]!r}")
        if edit:
            png = _with_prompt(png, body)
        self._later_fails = 0          # 出图成功：服务器好了，正在等的也不用等了
        self._put_back.pop(key, None)
        self.status.update(quota_wait_until=0, quota_msg="")
        now = int(time.time())
        rel = preview_relpath(self.dir, key, auto=free_only, title=title, at=now)
        path = os.path.join(self.dir, *rel.split("/"))
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as f:
            f.write(png)
        try:
            os.utime(path, (now, now))
        except OSError:
            pass
        p = body["parameters"]
        meta["model"] = effective
        info = {"file": rel, "seed": p["seed"], "model": effective, "asked_model": body["model"],
                "provider": prov, "width": p["width"],
                "height": p["height"], "steps": p["steps"], "at": now, "auto": free_only}
        if skip_edit:
            info["raw_once"] = True
        if edited and edited.get("fallback"):
            info["edit_fallback"] = edited["fallback"]
            info["edit_fallback_style"] = edited.get("fallback_mode") == "keep_style" and cfg.get("nai_edit_mode") == "both"
        return info

    def path_of(self, name):
        """解析预览图路径：兼容新版「手动生成/xxx.png」「自动生成/xxx.png」和旧版平铺的 <32位md5>[-时间].png。"""
        raw = (name or "").strip().replace("\\", "/")
        if not raw:
            return None
        low = raw.lower()
        if re.fullmatch(r"[0-9a-f]{32}", low):
            raw = low + ".png"
            low = raw
        if "/" not in raw:
            if not re.fullmatch(r"[0-9a-f]{32}(-\d{10,16})?\.png", low):
                return None
            p = os.path.join(self.dir, raw)
            return p if os.path.isfile(p) else None
        parts = raw.split("/")
        if len(parts) != 2 or parts[0] not in PREVIEW_SUBS:
            return None
        fname = parts[1]
        if not fname or not fname.lower().endswith(".png") or fname in (".", "..") or any(c in fname for c in '<>:"/\\|?*'):
            return None
        root = os.path.realpath(self.dir)
        target = os.path.realpath(os.path.join(self.dir, parts[0], fname))
        try:
            if os.path.commonpath([root, target]) != root:
                return None
        except ValueError:
            return None
        return target if os.path.isfile(target) else None


PREVIEW_SUB_MANUAL = "手动生成"
PREVIEW_SUB_AUTO = "自动生成"
PREVIEW_SUBS = (PREVIEW_SUB_MANUAL, PREVIEW_SUB_AUTO)
PREVIEW_REV_CEIL = 9_999_999_999   # 倒序时间戳基准（有效至 2286 年），让 Windows 默认按名称升序时新图排在最前
PREVIEW_REV_RE = re.compile(r"^\d{10}_\d{6}_\d{6}_")
_BAD_FNAME_RE = re.compile(r'[<>:"/\\|?*\x00-\x1f]+')


def safe_title_part(title, limit=28):
    """把卡片标题清理成适合 Windows 文件名的一段文字。"""
    s = _BAD_FNAME_RE.sub(" ", str(title or ""))
    s = re.sub(r"\s+", " ", s).strip(" .")
    if len(s) > limit:
        s = s[:limit].rstrip(" .")
    return s


def preview_relpath(root_dir, key, auto=False, title="", at=None, reserved=None):
    """生成不重名的相对路径：手动生成|自动生成/<倒序序号>_YYMMDD_HHMMSS[_标题]_短号.png。
    前缀用倒序时间戳（越新越小），因此 Windows 默认按名称升序与按修改日期降序都能让最新生成的图排在最前面。"""
    sub = PREVIEW_SUB_AUTO if auto else PREVIEW_SUB_MANUAL
    ts = int(at if at else time.time())
    inv = max(0, PREVIEW_REV_CEIL - ts)
    stamp = time.strftime("%y%m%d_%H%M%S", time.localtime(ts))
    short = re.sub(r"[^0-9a-f]", "", str(key or "").lower())[:6] or "img"
    clean = safe_title_part(title)
    stem = f"{inv:010d}_{stamp}_{clean}_{short}" if clean else f"{inv:010d}_{stamp}_{short}"
    taken = reserved if reserved is not None else set()
    for seq in range(1, 1000):
        name = f"{stem}.png" if seq == 1 else f"{stem}_{seq}.png"
        rel = f"{sub}/{name}"
        low = rel.lower()
        if low in taken:
            continue
        if not os.path.exists(os.path.join(root_dir, sub, name)):
            taken.add(low)
            return rel
    rel = f"{sub}/{stem}_{int(time.time() * 1000)}.png"
    taken.add(rel.lower())
    return rel


def preview_items(pv):
    """数据库里的 nai_preview → 预览图列表（新的在前）。兼容旧版只有一张的格式。"""
    if not isinstance(pv, dict):
        return []
    if isinstance(pv.get("items"), list):
        return [x for x in pv["items"] if isinstance(x, dict) and x.get("file")]
    if pv.get("file"):
        return [{k: v for k, v in pv.items() if k not in ("error", "error_at", "items")}]
    return []


def pack_previews(items, error=None):
    """预览图列表 → 存进数据库的样子：最新一张的信息放在最外层（列表、卡片的缩略图用），全部放在 items 里。"""
    d = dict(items[0]) if items else {}
    d["items"] = items
    if error:
        d["error"], d["error_at"] = error, int(time.time())
    return d
