"""高级搜索词解析与匹配（对齐扣扣米原图检索器 SearchTerms.cs）。

规则：
- 逗号（中英文、顿号、换行）隔开多个词，都要满足（AND）
- 单个空格与下划线互通：silver hair = silver_hair
- 前面加减号表示排除：1girl, -nsfw 或 1girl -nsfw
- 双引号（中英文）表示完整标签边界："girl" 不会匹配 1girl
"""
import re
from dataclasses import dataclass

_SEPS = frozenset(",，、\r\n")
_QUOTES = frozenset('"“”')
_DELIMS = frozenset(",，、\r\n()（）[]{}:：|<>\u0001")


@dataclass(frozen=True)
class SearchTerm:
    text: str       # 小写、空白归并
    negated: bool = False
    exact: bool = False


def _clean(raw: str) -> str:
    return re.sub(r"\s+", " ", (raw or "").strip()).lower()


def parse_terms(q: str):
    terms = []
    s = (q or "").lower()
    n, i = len(s), 0
    while i < n:
        if s[i].isspace() or s[i] in _SEPS:
            i += 1
            continue
        neg = s[i] == "-"
        if neg:
            i += 1
            while i < n and s[i].isspace():
                i += 1
            if i >= n or s[i] in _SEPS:
                continue
        if s[i] in _QUOTES:
            j = i + 1
            while j < n and s[j] not in _QUOTES:
                j += 1
            if j < n:
                t = _clean(s[i + 1:j])
                if t:
                    terms.append(SearchTerm(t, neg, True))
                i = j + 1
                continue
            i += 1   # 只打了一半的引号：先当普通字
        k = i
        while k < n and s[k] not in _SEPS and s[k] not in _QUOTES:
            if s[k].isspace():
                m = k + 1
                while m < n and s[m].isspace():
                    m += 1
                if m < n and s[m] == "-":
                    break   # 「silver hair -nsfw」：减号前不写逗号也能拆
            k += 1
        t = _clean(s[i:k])
        if t:
            terms.append(SearchTerm(t, neg, False))
        i = k
    return terms


def _norm_loose(s: str) -> str:
    return (s or "").lower().replace("_", " ").replace("，", ",")


def _is_boundary(text: str, idx: int, step: int) -> bool:
    n = len(text)
    while 0 <= idx < n and text[idx].isspace():
        idx += step
    if idx < 0 or idx >= n:
        return True
    return text[idx] in _DELIMS


def term_in_text(text: str, pattern: str, exact: bool = False) -> bool:
    if not text or not pattern:
        return False
    hay = _norm_loose(text)
    ndl = _norm_loose(pattern)
    if not ndl:
        return False
    pos = 0
    while True:
        idx = hay.find(ndl, pos)
        if idx < 0:
            return False
        if not exact:
            return True
        if _is_boundary(hay, idx - 1, -1) and _is_boundary(hay, idx + len(ndl), 1):
            return True
        pos = idx + 1


def match_row(text, title, summary, tags, sender, note, pattern, exact) -> int:
    """SQLite 自定义函数 TERM_MATCH：跨正文、标题、概括、关键词、发送者和备注匹配。"""
    ex = bool(exact)
    for field in (text, title, summary, tags, sender, note):
        if field and term_in_text(str(field), pattern, ex):
            return 1
    return 0
