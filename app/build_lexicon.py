"""从真实提示词里学“提示词词表”，生成 lexicon.json，给 detector.py 的初筛用。

数据来源：
- 正例：扣扣米原图检索器的 kokomi_index.db（优先，自动兼容旧版 tiefsee_filter_cache.jsonl）里带真实生成提示词的图片元数据，
  以及本程序 prompts.db 里由 AI 或用户确认过的绘画提示词
- 反例：本程序已经收集到、判定为“不是提示词”的群聊消息（规则排除 + AI/用户否决）

学到的东西：
- tags：真实提示词里常见（至少 20 条用过）、聊天里没出现过的绘画标签
- zh_w：每个中文双字像提示词（正）还是像聊天（负），打分时取平均；没见过的字按 zh_unknown 算
- en_w：每个英文词像画面描述（正）还是像普通英文（负）。普通英文取自 Python 自带的说明文字和群里的英文消息

用法：python build_lexicon.py [kokomi_index.db 或 tiefsee_filter_cache.jsonl 路径] [prompts.db 路径] [输出文件]
"""
import ast
import collections
import glob
import hashlib
import json
import math
import os
import re
import sqlite3
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_INDEX_DB = os.path.join(os.path.dirname(os.path.dirname(HERE)), "扣扣米原图检索器", "kokomi_index.db")
DEFAULT_CACHE = os.path.join(os.path.dirname(os.path.dirname(HERE)), "扣扣米原图检索器", "tiefsee_filter_cache.jsonl")
DEFAULT_DB = os.path.join(os.path.dirname(HERE), "data", "prompts.db")
TAG_MIN = 20     # 至少多少条提示词用过才算常见标签
TALK = set("""i you me my your we they please thanks sorry yes no ok okay lol think know want need why how what when where who does did can
cant could should would dont im ive its really just maybe actually anyone someone thing things work works working error try tried fix help
question answer today tomorrow yesterday love like hate say said tell told ask asked go going went come get got make sure good bad great""".split())


def zh_bigrams(t):
    out = set()
    for run in re.findall(r"[\u4e00-\u9fff]+", t):
        for i in range(len(run) - 1):
            out.add(run[i:i + 2])
    return out


def clean_prompt(pr):
    pr = (pr or "").strip()
    if pr.startswith("{"):
        try:
            j = json.loads(pr)
            for k in ("full_prompt", "prompt", "positive", "text"):
                v = j.get(k)
                if isinstance(v, list):
                    v = "\n".join(map(str, v))
                if v:
                    return str(v).strip()
        except Exception:
            pass
    return re.sub(r"^\[[^\]\n]{1,12}\]\s*\n", "", pr).strip()   # 去掉 [隐写识别] 之类的前缀


# ---------------------------------------------------------------- 检索器的「过滤图」：参数被人换成占位内容的，不学
# 照检索器 src/PlaceholderRules.cs 的默认规则写的；它只在显示时判断，缓存文件里没有标记
_QUOTES = str.maketrans({"’": "'", "‘": "'", "′": "'", "＇": "'", "“": '"', "”": '"', "″": '"', "＂": '"'})


def _norm(s):
    return re.sub(r"\s+", " ", (s or "").translate(_QUOTES).strip()).lower().rstrip(" .。…!！?？,，、~～;；").strip()


PLACEHOLDER = {_norm(x) for x in ("There's nothing here", "nothing", "nope", "19irl, 5olo", "fuckfuckfuck")}


def _positive(t):
    """按缓存的写法取出正向提示词，和角色提示词的字数、负向。"""
    t = t[6:] if t.startswith("[隐写识别]") else t
    pos, neg, main_, chars, sec = [], [], [], 0, "pos"
    for line in t.split("\n"):
        line = line.rstrip("\r")
        m = re.match(r"^\[角色\d+( 负向)?\]", line)
        if line.startswith("[UC]"):
            sec, line = "neg", line[4:].strip()
        elif m:
            sec, line = ("skip" if m.group(1) else "char"), line[m.end():]
        elif line.startswith("[主提示词]"):
            sec, line = "main", line[6:].strip()
        elif line.startswith("Negative prompt:"):
            sec, line = "neg", line[16:].strip()
        elif line.startswith("Steps: "):
            sec = "skip"
        if sec == "neg":
            neg.append(line)
        elif sec == "main":
            main_.append(line)
        elif sec == "char":
            chars += len(re.sub(r"\s", "", line))
        elif sec == "pos" and line.strip() != "---":
            pos.append(line)
    return "\n".join(main_ or pos).strip(), chars, "\n".join(neg).strip()


def load_params(path):
    """检索器读出的参数表：图片 -> [宽, 高, …, 种子, 采样器, 软件]；没有这个文件就不用。"""
    out = {}
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                c = line.rstrip("\n").split("\t")
                if len(c) >= 10:
                    out[c[0]] = (c[1], c[2], c[7].strip(), c[9])
    except OSError:
        pass
    return out


def is_placeholder(d, params):
    src, model = d.get("src") or "none", _norm(d.get("mdl"))
    if src == "none":
        return False
    pos, chars, neg = _positive(d.get("pr") or "")
    p = params.get(f"{(d.get('p') or '').lower()}|{d.get('t')}|{d.get('s')}")
    lines = [x for x in pos.split("\n") if x.strip()]
    return bool(model == "cleaned"
                or (pos and not any(c.isalnum() for c in pos))
                or _norm(pos) in PLACEHOLDER or (lines and all(_norm(x) in PLACEHOLDER for x in lines))
                or (p and "0" in p[:2])
                or (p and src == "novelai" and model == "novelai" and p[2] == "0")
                or (p and _norm(p[3]) == "图片管理器")
                or (src == "novelai" and not pos and not chars and not neg))


def _load_prompts_db(index_db_path, seen, out):
    """从原图检索器的新库 kokomi_index.db 读取真实提示词，同样跳过占位过滤图。"""
    skipped = 0
    db = sqlite3.connect("file:" + os.path.abspath(index_db_path).replace("\\", "/") + "?mode=ro", uri=True)
    try:
        rows = db.execute("""
            SELECT p.pr, COALESCE(s1.s, 'none'), COALESCE(s2.s, '')
            FROM prompts p
            JOIN files f ON f.k = p.k
            LEFT JOIN strs s1 ON s1.id = f.src
            LEFT JOIN strs s2 ON s2.id = f.mdl
        """)
        for pr, src, mdl in rows:
            t = clean_prompt(pr)
            if len(t) < 5:
                continue
            if is_placeholder({"src": src, "mdl": mdl, "pr": pr}, {}):
                skipped += 1
                continue
            h = hashlib.md5(re.sub(r"\s+", "", t).lower().encode()).hexdigest()
            if h not in seen:
                seen.add(h)
                out.append(t)
    finally:
        db.close()
    print(f"从 kokomi_index.db 读取完成，跳过过滤图 {skipped} 张")


def _load_confirmed_prompts(db_path, seen, out):
    """把收集器里由 AI 或用户确认过的真实提示词也并入正例（按内容去重）。"""
    added = 0
    try:
        db = sqlite3.connect("file:" + os.path.abspath(db_path).replace("\\", "/") + "?mode=ro", uri=True)
        try:
            for (text,) in db.execute(
                "SELECT DISTINCT text FROM messages WHERE kind='text' AND is_prompt=1 AND judged_by IN ('ai','user')"
            ):
                t = clean_prompt(text)
                if len(t) < 5:
                    continue
                h = hashlib.md5(re.sub(r"\s+", "", t).lower().encode()).hexdigest()
                if h not in seen:
                    seen.add(h)
                    out.append(t)
                    added += 1
        finally:
            db.close()
    except Exception as e:
        print("读不到已确认提示词：", e)
    if added:
        print(f"并入收集器已确认提示词 {added} 条")


def load_prompts(source_path, db_path=None):
    seen, out = set(), []
    if source_path.lower().endswith((".db", ".sqlite", ".sqlite3")):
        _load_prompts_db(source_path, seen, out)
    else:
        params = load_params(os.path.join(os.path.dirname(source_path), "image_params.tsv"))
        skipped = 0
        with open(source_path, encoding="utf-8", errors="replace") as f:
            for line in f:
                if '"pr"' not in line:
                    continue
                try:
                    d = json.loads(line)
                except ValueError:
                    continue
                t = clean_prompt(d.get("pr"))
                if len(t) < 5:
                    continue
                if is_placeholder(d, params):
                    skipped += 1
                    continue
                h = hashlib.md5(re.sub(r"\s+", "", t).lower().encode()).hexdigest()
                if h not in seen:
                    seen.add(h)
                    out.append(t)
        print(f"跳过过滤图 {skipped} 张")
    if db_path and os.path.isfile(db_path):
        _load_confirmed_prompts(db_path, seen, out)
    return out


def load_chat(db_path):
    """判定为不是提示词的群消息（规则直接排除 + AI/用户否决，只读打开）。"""
    try:
        db = sqlite3.connect("file:" + os.path.abspath(db_path).replace("\\", "/") + "?mode=ro", uri=True)
        try:
            return [r[0] for r in db.execute(
                "SELECT DISTINCT text FROM messages WHERE kind='text' AND is_prompt=0 AND ((judged_by='rule' AND score<25) OR judged_by IN ('ai','user'))")]
        finally:
            db.close()
    except Exception as e:
        print("读不到群消息：", e)
        return []


def plain_english():
    """普通英文的样子：Python 自带模块的说明文字和许可证。"""
    lib = os.path.dirname(os.__file__)
    out = []
    for path in sorted(glob.glob(lib + "/*.py"))[:200] + glob.glob(lib + "/LICENSE*") + glob.glob(lib + "/../LICENSE*"):
        try:
            with open(path, encoding="utf-8", errors="ignore") as f:
                s = f.read()
            if path.endswith(".py"):
                out += [ast.get_docstring(n) or "" for n in ast.walk(ast.parse(s))
                        if isinstance(n, (ast.Module, ast.FunctionDef, ast.ClassDef))]
            else:
                out += re.split(r"\n\s*\n", s)
        except (OSError, SyntaxError, ValueError):
            pass
    return [x for x in out if len(re.sub(r"\s+", " ", x)) > 40]


def _odds(pos, neg, cap):
    """每个词像提示词（正）还是像聊天（负）：两边出现率之比取对数，最多正负 cap。"""
    a, b = max(sum(pos.values()), 1), max(sum(neg.values()), 1)
    return lambda g: round(max(-cap, min(cap, math.log((pos[g] + .5) / a) - math.log((neg[g] + .5) / b))), 2)


def learn_tags(prompts, chat):
    from detector import _clean_tag
    used, said = collections.Counter(), collections.Counter()
    for t in prompts:
        used.update({_clean_tag(x) for x in re.split(r"[,，\n|]+", t) if 2 < len(x.strip()) <= 40})
    for t in chat:
        said.update({_clean_tag(x) for x in re.split(r"[,，\n|]+", t) if len(x) <= 40})
    return sorted(k for k, v in used.items() if v >= TAG_MIN and not said[k]
                  and re.fullmatch(r"[a-z0-9][a-z0-9 '\-():.&!?/]{2,}", k) and re.search("[a-z]{2}", k))


def build(prompts, chat):
    pz, cz = collections.Counter(), collections.Counter()
    for t in prompts:
        if len(re.findall(r"[\u4e00-\u9fff]", t)) >= 8:
            pz.update(zh_bigrams(t))
    for t in chat:
        cz.update(zh_bigrams(t))
    zh = _odds(pz, cz, 4)

    pe, ce = collections.Counter(), collections.Counter()
    for t in prompts:
        pe.update(set(re.findall(r"[a-z]{2,}", t.lower())))
    plain = plain_english()
    for t in plain + [t for t in chat if len(re.findall(r"[A-Za-z]{2,}", t)) >= 8]:
        ce.update(set(re.findall(r"[a-z]{2,}", t.lower())))
    ce.update({w: len(plain) // 60 for w in TALK})
    en = _odds(pe, ce, 3)

    return {"tags": learn_tags(prompts, chat),
            "zh_w": {g: zh(g) for g in sorted(set(pz) | set(cz)) if pz[g] + cz[g] >= 2}, "zh_unknown": zh("〇〇"),
            "en_w": {w: en(w) for w in sorted(set(pe) | set(ce)) if pe[w] + ce[w] >= 3},
            "built_from": {"prompts": len(prompts), "chat": len(chat)}}


def main():
    if len(sys.argv) > 1:
        source = sys.argv[1]
    else:
        source = DEFAULT_INDEX_DB if os.path.isfile(DEFAULT_INDEX_DB) else DEFAULT_CACHE
    dbp = sys.argv[2] if len(sys.argv) > 2 else DEFAULT_DB
    out = sys.argv[3] if len(sys.argv) > 3 else os.path.join(HERE, "lexicon.json")
    prompts, chat = load_prompts(source, dbp), load_chat(dbp)
    if len(prompts) < 1000 or len(chat) < 1000:       # 数据没读到就别把好的词表盖掉
        sys.exit(f"数据太少（提示词 {len(prompts)} 条、聊天 {len(chat)} 条），词表没有改动")
    lex = build(prompts, chat)
    tmp = out + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(lex, f, ensure_ascii=False, separators=(",", ":"))
    os.replace(tmp, out)
    print(f"已生成 {out}：标签 {len(lex['tags'])} 个，中文双字 {len(lex['zh_w'])} 个，英文词 {len(lex['en_w'])} 个"
          f"（来自 {len(prompts)} 条真实提示词、{len(chat)} 条聊天）")


if __name__ == "__main__":
    main()
