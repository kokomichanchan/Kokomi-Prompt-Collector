"""提示词识别（规则打分）。候选消息交给 AI 复核是否为绘画提示词。

没有 AI 时也能独立工作；开了 AI 后，规则分数用来筛选值得交给 AI 判断的候选消息。
"""
import json
import os
import re

from tagdict import TAGS


# ---------------------------------------------------------------- 从真实提示词里学到的词表（build_lexicon.py 生成）
def _load_lexicon():
    import paths
    for cand in (
        os.path.join(paths.res_dir(), "lexicon.json"),
        os.path.join(os.path.dirname(os.path.abspath(__file__)), "lexicon.json"),
    ):
        try:
            with open(cand, encoding="utf-8") as f:
                return json.load(f)
        except Exception:
            continue
    return {}


_LEX = _load_lexicon()
TAGS2 = set(_LEX.get("tags") or [])            # 真实提示词里常见、聊天里没有的绘画标签
ZW, ZU = _LEX.get("zh_w") or {}, _LEX.get("zh_unknown", 0.0)   # 中文双字：正 = 像提示词，负 = 像聊天；没见过的按 ZU 算
EW = _LEX.get("en_w") or {}                    # 英文词：正 = 像画面描述，负 = 像普通英文；没见过的算 0
EN_AT, CHAT_AT = 0.4, -0.7                     # 英文平均到多少算画面描述；中文平均低到多少算聊天

MIN_LEN = 60       # 不到这么多字的不收（用户定的：26 字、50 字的都嫌太短）
CAT = "绘画"       # 只收 AI 绘画的提示词，数据库里「类型」一栏固定写它

# QQ 的占位文字，不是方括号加权
RE_HOLD = re.compile(r"\[(图片|表情|动画表情|视频|语音|文件|链接|卡片|回复|位置|红包)[^\[\]\n]{0,30}\]")
# 铁证：聊天里几乎从不出现、只有提示词才这么写的记号（出现一种就够 50 分）
RE_PROOF = [re.compile(p) for p in (
    r"(?<![\w:.])-?\d+(\.\d+)?::\s*[^\s:]",                      # 1.2::xx::
    r"\([^()\n]*[^\d\s:(]\s*:\s*\d\.\d+\)",                      # (xx:1.2)
    r"(?i)<(lora|lyco|hypernet):",
    r"\w ?\\\([^()\n]+\\\)",                                     # ganyu \(genshin impact\)
    r"\bartist:\s?\w",
    r"\bscore_\d\b",
    r"(?i)(^|[,，\n|])\s*year[ _]?20\d\d\s*($|[,，\n|])",
    r"(?i)\b(?:source|target|mutual)#[a-z0-9_]+",                # NAI V4.5/V5 角色互动标签
    r"(?i)(?:^|[\s,，\n|])text:\s*\S",                           # NAI V5 teXt: 画面文字块
    r"(?:^|\n)\s*\[(?:主提示词|角色\d+(?:\s*负向)?|UC)\]",         # 检索器/NAI 多栏格式
    r"(?im)(?:^|\n)\s*(?:char\d+|角色\d+|主提示词|v4_prompt)\s*[:：]",
    r'"(caption|scene_type|gen_brief|bbox_\w+)"\s*:|"(summary|canvas)"\s*:\s*(\{\s*"(meta|width|canvas)"|"single")',
)]
# 单独出现还不能认定，两种以上才够 50 分：质量词、数人数、外貌词、镜头词
RE_HINT = [re.compile(p, re.I) for p in (
    r"\b(masterpiece|best[ _]quality|amazing quality|very aesthetic|absurdres|worst[ _]quality|bad anatomy)\b",
    r"\b\d\+?(girl|boy)s?\b",
    r"\b\w+[ _](hair|eyes)\b",
    r"looking at viewer|\bfrom (above|below|side|behind)\b|cowboy shot|full body|upper body",
)]
RE_CARD = re.compile(r"(UP主|播放|弹幕|点赞|投币|收藏)\s*[:：]", re.I)      # B 站分享卡片
RE_ROLE = re.compile(r"^\s*(你是一[个位名]|你现在是一|请?你?扮演)")
RE_TALK = re.compile(r"格式|写法|语法|什么意思|还有|是不是|有没有|吗|呢|吧|啊|我觉得|感觉|为什么|怎么|那你|话说|你加|你用")
RE_HOWTO = re.compile(r"(格式|写法|语法|权重)\s*(是|为|就是|怎么|用)")
RE_COMMA = re.compile(r"[A-Za-z0-9_)\]}:.]\s*,|,\s*[A-Za-z(\[{@<]")      # 挨着英文的半角逗号
RE_NOCOMMA = re.compile(r"https?://\S+|\d,\d{3}\b")                       # 网址和 1,000 里的逗号不算
RE_DRAW = re.compile(r"(画|生成|来)(一|两|几)?(张|幅|个).{12,}")

# 新模型常用的结构化（JSON）提示词：caption / bbox / char_captions ...
RE_JSON_KEYS = re.compile(r'"(caption|base_caption|char_captions|bbox|canvas|scene_type|summary|negative_prompt|prompt|'
                          r'style|composition|lighting|character_\d+|subject|background|pose|outfit|camera|mood|scene)"\s*:', re.I)
# 图像编辑（改图）指令
RE_EDIT = re.compile(r"(把(图|图片|画面|人物|角色|她|他)|将.{0,12}(替换|换成|改成|改为)|保持.{0,12}不变|其[他余]不变|参考图|图[一二三四1-4]|"
                     r"输出为|生成一张|turn (it|this|her|him) into|keep the|replace the|change the|maintain the|"
                     r"transform (the|this)|convert (the|this)|make (her|him|it|the) )", re.I)
# 文本里的 @画风 / @画师（QQ 的 @某人 在采集时已经去掉了）
RE_AT_STYLE = re.compile(r"(?:^|[\s,，(（])@[\w\-]{2,}")


def en_density(t):
    """英文平均每个词像画面描述（正）还是像普通英文（负），和不同的词有几个。"""
    ws = set(re.findall(r"[a-z]{2,}", re.sub(r"https?://\S+|[a-z]:\\\S+", " ", t.lower())))
    return (sum(EW.get(w, 0.0) for w in ws) / len(ws), len(ws)) if ws else (0.0, 0)


def zh_density(t):
    """中文平均每个双字像提示词（正）还是像聊天（负），和不同的双字有几个。"""
    b = _zh_bigrams(t)
    return (sum(ZW.get(g, ZU) for g in b) / len(b), len(b)) if b else (0.0, 0)


def _zh_bigrams(t):
    out = set()
    for run in re.findall(r"[\u4e00-\u9fff]+", t):
        for i in range(len(run) - 1):
            out.add(run[i:i + 2])
    return out

# ---------------------------------------------------------------- 特征
RE_SPLIT = re.compile(r"[,，\n|]+")
RE_SD_WEIGHT = re.compile(r"\([^()\n]{1,80}:\s*-?\d+(\.\d+)?\)")
RE_NAI_WEIGHT = re.compile(r"-?\d+(\.\d+)?::")
RE_BRACES = re.compile(r"\{\{?[^{}\n]{1,80}\}\}?|\[\[?[^\[\]\n]{1,80}\]\]?")
RE_LORA = re.compile(r"<(lora|lyco|hypernet):[^>]+>", re.I)
RE_MJ = re.compile(r"(^|\s)--(ar|v|niji|style|s|stylize|chaos|c|q|no|seed|sref|cref|p|w|weird|tile)\b", re.I)
RE_PARAMS = re.compile(
    r"(negative prompt|neg prompt|v4_prompt|char\d+|uc|steps|sampler|cfg scale|cfg|seed|size|model hash|denoising strength|clip skip|"
    r"主提示词|角色\d+|负面提示词|反向提示词|正向提示词|正面提示词|负面词|正面词|反向词|负向|画质词)\s*[:：]", re.I)
RE_ARTIST = re.compile(r"(artist\s*:|\(artist\)|\bby [a-z][a-z_\-]+)", re.I)
RE_SHARE = re.compile(r"(提示词|咒语|prompt|tag|tags|词条|关键词|魔咒|元素法典|预设|角色卡)\s*(如下|在这|在下面|分享|[:：](?!:)|是[:：]?\s*\n)", re.I)
RE_ASK = re.compile(r"(求|有没有|谁有|要|发下|发一下|分享下|什么|啥|哪来的|怎么写|能给|给个|给一下).{0,6}(提示词|咒语|prompt|tag|词条)", re.I)
RE_URL = re.compile(r"https?://\S+")
RE_CODE = re.compile(r"(^|\n)\s*(def |class |import |from \S+ import|function |const |let |var |#include|public |private )|Traceback|Exception|Error:|\bat line\b|=>|\);\s*$", re.M)

EN_IMG_WORDS = [
    "illustration", "lighting", "composition", "style", "rendered", "render", "close-up", "closeup", "depicting",
    "featuring", "cinematic", "photorealistic", "anime", "background", "wearing", "detailed", "texture", "shadow",
    "highlight", "palette", "hues", "glow", "atmosphere", "aesthetic", "portrait", "shot", "camera", "lens",
    "bokeh", "depth of field", "soft", "vibrant", "illuminated", "silhouette", "pose", "posture", "hair", "eyes",
    "skin", "skirt", "dress", "jacket", "realistic", "painterly", "digital painting", "artwork", "scene",
    "foreground", "framing", "angle", "lit ", "light", "color", "colour", "tones", "gradient", "sharp focus",
    "masterpiece", "best quality", "highly detailed", "ultra", "8k", "4k", "octane", "unreal engine", "concept art",
    "she ", "her ", "he ", "his ", "vertical", "horizontal", "aspect ratio", "photograph", "film", "studio",
]
ZH_IMG_WORDS = [
    "画面", "镜头", "构图", "光影", "光线", "色调", "风格", "高清", "细节", "景深", "特写", "全身", "半身", "二次元",
    "写实", "插画", "背景", "服装", "发型", "穿着", "身穿", "手持", "姿势", "表情", "氛围", "质感", "渲染", "8K", "4K",
    "超高清", "大师", "杰作", "主体", "视角", "俯视", "仰视", "侧脸", "摄影", "电影感", "胶片", "比例", "竖版", "横版",
    "画风", "线条", "上色", "厚涂", "赛璐璐", "光泽", "皮肤", "眼睛", "头发", "长发", "短发", "少女", "女孩", "人物",
    "场景", "前景", "远景", "近景", "柔光", "逆光", "霓虹", "梦幻", "唯美", "国风", "水墨", "海报", "壁纸", "图一", "图二",
    "参考图", "保持", "替换", "生成", "一张", "一幅",
]
LLM_PATTERNS = [
    r"你(是|现在是|将|要|需要)(扮演|成为)?(一个|一位|一名|一只)", r"(请|现在|你将|你要|让你|由你)你?来?扮演|扮演(一[个位名]|以下|如下)", r"#+\s*(role|角色|profile|skills?|技能|rules?|规则|constraints?|约束|"
    r"workflow|工作流|initialization|初始化|goals?|目标|background|背景|output|输出|examples?|示例)", r"(system|系统)\s*(prompt|提示词)",
    r"\{\{\s*(char|user)\s*\}\}", r"</?(system|instruction|rules?|example|context|output)>", r"你的任务是", r"输出格式", r"回复格式",
    r"注意事项", r"(要求|规则|限制|步骤|约束)\s*[:：]", r"\bstep\s*1\b", r"\byou are (a|an|the)\b", r"\bact as\b", r"\byour task is\b",
    r"\brespond (in|with)\b", r"\bdo not\b.*\b(mention|reveal)\b", r"以下是.{0,10}(设定|规则|要求)", r"(角色|人物)设定", r"世界观", r"开场白",
    r"(破限|越狱|jailbreak)", r"不要(输出|解释|重复|提及)", r"(用户|user)\s*[:：]", r"(助手|assistant)\s*[:：]",
]
RE_LLM = [re.compile(p, re.I) for p in LLM_PATTERNS]
RE_LLM_HEAD = re.compile(r"(^|\n)\s*#{1,4}\s*(role|角色|profile|skills?|技能|rules?|规则|constraints?|约束|workflow|工作流|"
                         r"initialization|初始化|goals?|目标|background|背景|output|输出|examples?|示例|format|格式)", re.I)
RE_VIDEO = re.compile(
    r"(运镜|镜头(推进|拉远|跟随|环绕|摇|缓慢|快速)|推镜|拉镜|慢动作|延时摄影|tracking shot|dolly|camera (pans|zooms|moves|follows|orbits|slowly)|"
    r"slow motion|time-lapse|\bsora\b|可灵|\bkling\b|veo\s*\d|runway|即梦|海螺|hailuo|vidu|wan\s*2|视频提示词|秒(钟)?内|(?<!\d)(?:[1-5]?\d)\s*s\b|\d+\s*秒|画面(缓缓|慢慢|逐渐)|first frame|last frame|首帧|尾帧)", re.I)
RE_MUSIC = re.compile(r"(\[(verse|chorus|bridge|intro|outro|pre-chorus|hook|主歌|副歌)[^\]]*\]|\bsuno\b|\budio\b|\bbpm\b|歌词|作曲|编曲|曲风|音乐风格)", re.I)


def _ascii_ratio(t):
    letters = [c for c in t if not c.isspace()]
    if not letters:
        return 0.0
    return sum(1 for c in letters if ord(c) < 128) / len(letters)


def _clean_tag(tok):
    tok = tok.strip().strip("()[]{}<>").strip()
    tok = re.sub(r":\s*-?\d+(\.\d+)?$", "", tok)  # (tag:1.2)
    tok = re.sub(r"^-?\d+(\.\d+)?::", "", tok)      # 1.3::tag
    tok = tok.strip(":").strip().strip("()[]{}").strip()
    return tok.lower().replace("_", " ")


def analyze(text: str, kind: str = "text"):
    """返回 (score 0-100, 猜测类别, 理由列表)。"""
    if kind != "text" or not text:
        return 0, None, []
    t = text.strip()
    at_style = len(RE_AT_STYLE.findall(t))
    t_noat = RE_HOLD.sub(" ", re.sub(r"@\S+", "", t)).strip()      # [图片] [表情] 不是权重写法
    L = len(t_noat)
    if L < MIN_LEN:
        return 0, None, []
    low = t_noat.lower()
    why = []
    ar = _ascii_ratio(t_noat)

    # ---- 绘画：标签式
    toks = [x.strip() for x in RE_SPLIT.split(t_noat) if x.strip()]
    short = [x for x in toks if len(x) <= 50]
    vocab = sum(1 for x in toks if _clean_tag(x) in TAGS or _clean_tag(x) in TAGS2)
    weights = len(RE_SD_WEIGHT.findall(t_noat)) + len(RE_NAI_WEIGHT.findall(t_noat)) + len(RE_LORA.findall(t_noat)) \
        + min(len(RE_BRACES.findall(t_noat)), 5)
    mj = len(RE_MJ.findall(t_noat))
    params = len(RE_PARAMS.findall(t_noat))
    artist = len(RE_ARTIST.findall(t_noat))
    tag_score = 0
    strong = vocab >= 2 or weights or mj or params or artist
    if (len(toks) >= 4 or vocab >= 3) and ar > 0.5 and len(short) / max(len(toks), 1) > 0.6:
        # 一行一个的兑换码、链接列表也长这样：没命中真正的绘画标签就几乎不给分
        tag_score = (min(35, len(short) * 3) if strong else min(8, len(short))) + min(40, vocab * 7) + min(25, weights * 8) + min(36, mj * 12) \
            + min(30, params * 15) + min(15, artist * 8)
        if vocab:
            why.append(f"命中{vocab}个常见绘画标签")
        if weights:
            why.append("含权重语法")
    elif params or mj >= 2 or weights >= 3:
        tag_score = min(30, params * 15) + min(20, mj * 10) + min(25, weights * 8)

    # ---- 绘画：英文自然语言描述
    en_hits = sum(1 for w in EN_IMG_WORDS if w in low)
    nl_score = 0
    if ar > 0.6 and L >= 80:
        nl_score = min(70, en_hits * 6) + (10 if L > 300 else 0)
        if en_hits >= 4:
            why.append(f"英文画面描述（{en_hits}个画面词）")

    # ---- 绘画：中文描述
    zh_hits = sum(1 for w in ZH_IMG_WORDS if w in t_noat)
    zh_score = 0
    if zh_hits >= 3:
        zh_score = min(55, zh_hits * 7) + (10 if L > 120 else 0)
        why.append(f"中文画面描述（{zh_hits}个画面词）")

    # ---- 写给聊天 AI 的指令（不收，只用来扣分）
    llm_hits = sum(1 for r in RE_LLM if r.search(t_noat))
    llm_hits += min(3, max(0, len(RE_LLM_HEAD.findall(t_noat)) - 1))

    # ---- 学到的词表（看平均，不看总数：以前加总数，文章一长就能凑到 50 分）
    learned_en = learned_zh = 0
    # 英文句子：平均每个词像画面描述还是像普通英文（报错、说明文字、聊天）
    ed, en_n = en_density(t_noat)
    if en_n >= 6 and ed >= EN_AT and ar > 0.5:
        learned_en = min(70, (50 if en_n >= 11 else 40 if en_n >= 8 else 30) + (ed - EN_AT) * 12)
        why.append("英文用词像画面描述")
    elif en_n >= 8 and ed > EN_AT - 0.5:
        learned_en = 30
        why.append("英文用词有点像画面描述")
    if en_n >= 8 and ed < EN_AT - 0.9 and ar > 0.7:
        nl_score = min(nl_score, 20)

    # 中文：看平均每个双字像提示词还是像聊天，不看总数（以前加总数，长文章都能凑到 50 分）
    dens, nb = zh_density(t_noat)
    zh_share = len(re.findall(r"[\u4e00-\u9fff]", t_noat)) / max(1, len(re.sub(r"\s", "", t_noat)))
    if nb >= 8 and dens > -0.4:
        learned_zh = (50 + min(20, dens * 12) if dens >= 0 else 50 + dens * 50) - (10 if nb < 12 else 0)
        why.append("中文用词像提示词")
    chatty = nb >= 10 and dens < CHAT_AT and zh_share > 0.5
    if RE_DRAW.search(t_noat) and dens > -0.9 and nb >= 15:
        learned_zh = max(learned_zh, 50)
        why.append("让 AI 画图的说法")

    # ---- 结构化（JSON）提示词、改图指令、@画风
    json_keys = len({m.group(1).lower() for m in RE_JSON_KEYS.finditer(t)})
    json_score = 70 if json_keys >= 2 else (40 if json_keys == 1 and "{" in t else 0)
    if json_score:
        why.append("JSON 结构的提示词")
    edit_hits = len(RE_EDIT.findall(t_noat))
    if edit_hits >= 2:
        edit_score = min(55, edit_hits * 20)
    elif edit_hits == 1 and (len(re.findall(r"[\u4e00-\u9fff]", t_noat)) >= 12 or len(t_noat.split()) >= 6):
        edit_score = 26   # 单句改图指令（“……其他保持不变”）：送 AI 看看
    else:
        edit_score = 0
    if edit_score:
        why.append("改图指令")

    # ---- 视频/音乐
    vid = len(RE_VIDEO.findall(t_noat))
    mus = len(RE_MUSIC.findall(t_noat))

    draw = max(tag_score, nl_score, zh_score, learned_en, learned_zh, json_score, edit_score)
    # 英文逗号：隔开的都是短词才给满分，整句整句的英文（文章、歌词）减半
    t_c = RE_NOCOMMA.sub(" ", t_noat)
    commas, commas_en = t_c.count(","), len(RE_COMMA.findall(t_c))      # 所有半角逗号 / 其中挨着英文的
    if commas >= 2:
        seg = sorted(max(len(x.split()), len(re.findall(r"[\u4e00-\u9fff]", x)) // 2) for x in re.split(r"[,\n]+", t_noat) if x.strip())
        pts = min(65, {2: 25, 3: 40, 4: 50}.get(commas, 50 + (commas - 4) * 3))
        if seg[len(seg) // 2] > 5 or (en_n >= 8 and ed < 0):
            pts //= 2
        if (en_n >= 5 and ed >= EN_AT) or (nb >= 5 and dens >= 0) or vocab >= 2:
            pts = max(pts, 50)                     # 逗号不多，但用词就是提示词的用词
        draw = max(draw, pts) + (min(10, commas * 2) if draw >= 20 else 0)
        why.append(f"{commas} 个半角逗号")
    if chatty and commas_en < 4 and not (weights >= 2 or params or vocab >= 3 or json_keys >= 2 or (edit_hits >= 2 and L < 400)):
        draw = min(draw, 20)
        why.append("中文用词像聊天")
    if at_style >= 2 and (draw > 0 or at_style >= 3):
        draw += min(20, at_style * 6)
        why.append("带 @画风/画师")
    proof = sum(1 for r in RE_PROOF if r.search(t))
    hint = sum(1 for r in RE_HINT if r.search(t_noat)) if ar > 0.5 and not (en_n >= 5 and ed < 0) else 0
    if proof:
        draw = max(draw, 50 + min(20, (proof - 1) * 10 + hint * 5))
        why.append("有提示词专用的写法")
    elif hint:
        draw = max(draw, 50 if hint >= 2 else 35)
        why.append("有质量词、人数、外貌或镜头词")

    # ---- 只收 AI 绘画的：写给聊天 AI 的指令、歌词、视频提示词不要；有绘画专用写法的照常
    solid = proof or weights or params or mj or vocab >= 3
    if (llm_hits or RE_ROLE.search(t_noat)) and not (solid or vocab or hint or json_score or edit_score or zh_hits >= 3 or en_hits >= 4 or commas >= 2):
        draw = min(draw, 20)
        why.append("写给聊天 AI 的指令")
    elif llm_hits >= 3 and not (solid or json_score):
        draw = min(draw, 45)                       # 拿不准：让 AI 看，或放「待定」
        why.append("像写给聊天 AI 的指令")
    if mus >= 2 and not (proof or params or vocab >= 3):      # [Verse] 不是加权
        draw = min(draw, 20)
        why.append("像歌词或音乐提示词")
    if vid >= 2 and not solid:
        draw = min(draw, 45)
        why.append("像视频提示词")
    score = draw

    # ---- 加减分
    if RE_SHARE.search(t_noat):
        score += 20
        why.append("有分享提示词的说法")
    if RE_ASK.search(t_noat) and L < 120 and not solid:
        score -= 40
        why.append("像是在求提示词")
    if RE_URL.fullmatch(t_noat) or (RE_URL.search(t_noat) and L < 150 and not solid):
        score -= 30
    if RE_CODE.search(t_noat):
        score -= 25
        why.append("像代码/报错")
    if len(set(RE_CARD.findall(t_noat))) >= 2:
        score -= 40
        why.append("B 站分享卡片")
    if L < 150 and zh_share > 0.1 and RE_HOWTO.search(t_noat):
        score -= 30
        why.append("在讲写法")
    elif L < 150 and zh_share > 0.1 and weights < 2 and not params and RE_TALK.search(t_noat) and (commas >= 2 or proof or hint):
        score -= 15
        why.append("夹着聊天的话")
    q_marks = t_noat.count("?") + t_noat.count("？")
    if q_marks >= 2 and L < 120:
        score -= 15
    score = max(0, min(100, int(score)))
    return score, (CAT if score > 0 else None), why

