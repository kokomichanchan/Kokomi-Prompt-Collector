"""QQ 图片缓存：找到 QQ 存图的文件夹，盯住新收到的图，并把图片消息对应到缓存里的文件。

QQ（NTQQ）收到的图片存在「数据文件夹\\QQ号\\nt_qq\\nt_data\\Pic\\年-月\\Ori|Thumb」，
文件名就是图片的 MD5（缩略图是 <md5>_0.jpg / <md5>_720.jpg）。和 扣扣米原图检索器 一样用 MD5 当图片的编号，
以后两个项目合并时数据能直接对上。

找数据文件夹的顺序（思路照搬 扣扣米原图检索器 的 QqDetect）：
设置里手动填的（可以填几个）→ 正在运行的 QQ 打开着的文件（开着几个 QQ 就有几个）→ QQ 日志 → 文档\\Tencent Files → 旧版 QQ 的 UserDataInfo.ini → 各磁盘浅层搜索
"""
import bisect
import json
import logging
import os
import re
import struct
import subprocess
import sys
import threading
import time
import zlib

import psutil

log = logging.getLogger("qqcache")
MD5_RE = re.compile(r"^([0-9a-f]{32})", re.I)
TF_RE = re.compile(r"([A-Za-z]:(?:\\\\|\\|/)[^\"'\r\n<>|*?]*?Tencent Files)", re.I)
ACCOUNT_RE = re.compile(r"^[1-9]\d{4,11}$")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
PROBE_TIMEOUT = 6.0          # 独立子进程探测 QQ 打开文件的超时（秒）
ACCT_TTL_KNOWN = 600.0       # 已认出 QQ 号的进程：10 分钟才复查一次（防切号）
ACCT_TTL_UNKNOWN = 15.0      # 刚启动还没登录的 QQ：15 秒重试一次
ACCT_TTL_TIMEOUT = 60.0      # 探测超时后的冷却时间（秒）


# ---------------------------------------------------------------- 图片小工具
def image_size(path):
    """只读文件头拿宽高：PNG / JPEG / GIF / WEBP / BMP。"""
    try:
        with open(path, "rb") as f:
            head = f.read(32)
            if head[:8] == b"\x89PNG\r\n\x1a\n":
                return struct.unpack(">II", head[16:24])
            if head[:6] in (b"GIF87a", b"GIF89a"):
                return struct.unpack("<HH", head[6:10])
            if head[:4] == b"RIFF" and head[8:12] == b"WEBP":
                f.seek(12)
                chunk = f.read(4)
                f.seek(20)
                d = f.read(10)
                if chunk == b"VP8 ":
                    w, h = struct.unpack("<HH", d[6:10])
                    return w & 0x3FFF, h & 0x3FFF
                if chunk == b"VP8L":
                    v = int.from_bytes(d[1:5], "little")
                    return (v & 0x3FFF) + 1, ((v >> 14) & 0x3FFF) + 1
                if chunk == b"VP8X":
                    return int.from_bytes(d[4:7], "little") + 1, int.from_bytes(d[7:10], "little") + 1
            if head[:2] == b"BM":
                w, h = struct.unpack("<ii", head[18:26])
                return w, abs(h)
            if head[:2] == b"\xff\xd8":
                f.seek(2)
                while True:
                    b = f.read(1)
                    while b and b != b"\xff":
                        b = f.read(1)
                    while b == b"\xff":
                        b = f.read(1)
                    if not b:
                        return None
                    if b[0] in (0xC0, 0xC1, 0xC2, 0xC3, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCD, 0xCE, 0xCF):
                        f.read(3)
                        h, w = struct.unpack(">HH", f.read(4))
                        return w, h
                    ln = struct.unpack(">H", f.read(2))[0]
                    f.seek(ln - 2, 1)
    except Exception:
        return None
    return None


def png_text_prompt(path, limit=8_000_000):
    """读 PNG 里写着的生成参数（NovelAI 的 Comment / SD 的 parameters）。只用来核对图和提示词是不是一对。"""
    out = {}
    try:
        with open(path, "rb") as f:
            if f.read(8) != b"\x89PNG\r\n\x1a\n":
                return ""
            while True:
                h = f.read(8)
                if len(h) < 8:
                    break
                n, t = struct.unpack(">I4s", h)
                if t in (b"tEXt", b"zTXt", b"iTXt") and n < limit:
                    d = f.read(n)
                    f.read(4)
                    try:
                        k, rest = d.split(b"\0", 1)
                        if t == b"tEXt":
                            v = rest
                        elif t == b"zTXt":
                            v = zlib.decompress(rest[1:])
                        else:
                            comp = rest[0]
                            rest = rest[2:].split(b"\0", 2)[2]
                            v = zlib.decompress(rest) if comp else rest
                        out[k.decode("latin1")] = v.decode("utf-8", "replace")
                    except Exception:
                        pass
                elif t in (b"IDAT", b"IEND"):
                    break
                else:
                    f.seek(n + 4, 1)
    except Exception:
        return ""
    c = out.get("Comment")
    if c:
        try:
            j = json.loads(c)
            return (j.get("prompt") or "") + "\n" + (j.get("uc") or "")
        except Exception:
            return c
    return out.get("parameters") or out.get("Description") or out.get("prompt") or ""


def text_similarity(a, b):
    """两段提示词有多像（词的重合度，0~1）。"""
    ta = set(re.findall(r"[a-z0-9]{3,}|[\u4e00-\u9fff]{2}", (a or "").lower()))
    tb = set(re.findall(r"[a-z0-9]{3,}|[\u4e00-\u9fff]{2}", (b or "").lower()))
    if not ta or not tb:
        return 0.0
    return len(ta & tb) / min(len(ta), len(tb))


# ---------------------------------------------------------------- 找 QQ 数据文件夹
def _norm_root(p):
    p = (p or "").strip().strip('"').replace("/", "\\").rstrip("\\")
    i = p.lower().find("\\tencent files")
    if i >= 0:
        return p[: i + len("\\tencent files")]
    if os.path.isdir(os.path.join(p, "Tencent Files")):
        return os.path.join(p, "Tencent Files")
    return p


def _pic_dir(root, acct):
    return os.path.join(root, acct, "nt_qq", "nt_data", "Pic")


def _accounts(root):
    try:
        return [d for d in os.listdir(root) if ACCOUNT_RE.match(d) and os.path.isdir(_pic_dir(root, d))]
    except OSError:
        return []


def _uniq(dirs):
    return list({os.path.normcase(os.path.normpath(d)): os.path.normpath(d) for d in dirs}.values())


ACCT_RE = re.compile(r"^(.*?\\Tencent Files)\\([1-9]\d{4,11})\\nt_qq(\\nt_db\\)?", re.I)
_accts = {}       # QQ 主程序 pid → {"acct": QQ 号, "dirs": [图片文件夹], "ct": 进程启动时间, "at": 上次探测时间}
_accts_lock = threading.RLock()
_probe_lock = threading.Lock()
_looked_at = 0    # 上次看是什么时候


def qq_procs():
    """开着的 QQ 进程：{pid: (进程, 父进程 pid)}。
    不用 process_iter([...]) 的 p.info：进程对象是各线程共用的，两个线程同时查，一边会把另一边的 info 冲掉。"""
    out = {}
    for p in psutil.process_iter():
        try:
            if p.name().lower() == "qq.exe":
                out[p.pid] = (p, p.ppid())
        except psutil.Error:
            pass
    return out


def _extract_qq_files(paths):
    """从 QQ 主程序打开的文件路径列表里提取登录的 QQ 号和图片缓存文件夹。"""
    db, dirs = {}, []
    for path in paths:
        m = ACCT_RE.match(path or "")
        if not m:
            continue
        if m.group(3):            # 聊天数据库只有登录着的那个号会一直开着
            db[m.group(2)] = db.get(m.group(2), 0) + 1
        pic = _pic_dir(m.group(1), m.group(2))
        if os.path.isdir(pic):
            dirs.append(pic)
    top = sorted(db, key=db.get, reverse=True)
    sure = top and (len(top) == 1 or db[top[0]] > db[top[1]] * 2)      # 分不清就当不知道，不乱认
    return {"acct": top[0] if sure else "", "dirs": _uniq(dirs)}


def _look_qq(p):
    """仅在独立的短命子进程（--probe-qq）里调用，绝不在主进程内调用 open_files()。
    原因：Windows 版 psutil.Process.open_files() 全程持有 Python GIL，且遇到 QQ 阻塞管道时会
    TerminateThread 导致堆/线程状态损坏，进而在主进程里造成数百秒全局卡死和数 GB 内存泄漏。"""
    try:
        paths = [f.path for f in p.open_files()]
    except Exception:
        paths = []
    return _extract_qq_files(paths)


def _probe_python():
    exe = sys.executable
    if os.path.basename(exe).lower() == "pythonw.exe":
        cand = os.path.join(os.path.dirname(exe), "python.exe")
        if os.path.exists(cand):
            return cand
    return exe


def _probe_pids(pids, timeout=PROBE_TIMEOUT):
    """在独立短命子进程中探测多个 QQ 主进程的登录账号与图片目录：不占 GIL、退出即释放全部内存。"""
    if not pids:
        return {}
    if getattr(sys, "frozen", False):
        cmd = [sys.executable, "--probe-qq", *[str(int(x)) for x in pids]]
    else:
        cmd = [_probe_python(), "-B", os.path.abspath(__file__), "--probe-qq", *[str(int(x)) for x in pids]]
    try:
        r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                           timeout=timeout, stdin=subprocess.DEVNULL, creationflags=NO_WINDOW)
        if r.returncode != 0 or not (r.stdout or "").strip():
            return None
        raw = json.loads(r.stdout)
        if not isinstance(raw, dict):
            return None
        return {int(k): {"acct": str(v.get("acct") or ""), "dirs": list(v.get("dirs") or [])}
                for k, v in raw.items() if isinstance(v, dict)}
    except subprocess.TimeoutExpired:
        log.warning("探测 QQ 登录账号超时（已跳过，不影响收集）")
        return None
    except Exception as e:
        log.info("探测 QQ 登录账号失败：%s", e)
        return None


def look_accounts():
    """把开着的每个 QQ 主程序看一遍。已认出账号的进程 10 分钟复查一次，新进程立即探测；
    真正查打开文件时放到独立短命子进程里做，避免主进程卡死或内存泄漏。"""
    global _looked_at
    with _probe_lock:
        began = time.time()
        try:
            ps = qq_procs()
        except Exception:
            log.exception("查 QQ 进程时出错")
            return
        mains = {}
        for pid, (p, parent) in ps.items():
            if parent in ps:
                continue
            try:
                mains[pid] = p.create_time()
            except psutil.Error:
                continue
        with _accts_lock:
            prev = dict(_accts)
        need = []
        for pid, ct in mains.items():
            old = prev.get(pid)
            if not old or old.get("ct") != ct:
                need.append(pid)
            else:
                ttl = ACCT_TTL_KNOWN if old.get("acct") else ACCT_TTL_UNKNOWN
                if began - old.get("at", 0) >= ttl:
                    need.append(pid)
        probed = _probe_pids(need) if need else {}
        now = time.time()
        got = {}
        for pid, ct in mains.items():
            old = prev.get(pid) if (prev.get(pid) or {}).get("ct") == ct else None
            if pid in need:
                if probed is not None and pid in probed:
                    res = probed[pid]
                    got[pid] = {"acct": res["acct"], "dirs": res["dirs"], "ct": ct, "at": now}
                elif old:
                    # 本次探测超时/失败：保留上次认出的账号与目录，冷却一段后再复查
                    cool = now - (ACCT_TTL_KNOWN - ACCT_TTL_TIMEOUT if old.get("acct") else 0)
                    got[pid] = {**old, "at": cool}
                else:
                    got[pid] = {"acct": "", "dirs": [], "ct": ct, "at": now}
            elif old:
                got[pid] = old
        with _accts_lock:
            _accts.clear()
            _accts.update(got)
            _looked_at = began


def qq_account(pid, since=0):
    """这个 QQ 主程序登录的是哪个号；认不出来返回空。since：要这个时间以后看的结果，旧的就重新看。"""
    if not _looked_at or _looked_at < since:
        look_accounts()
    with _accts_lock:
        a = _accts.get(pid)
    return a["acct"] if a else ""


def seen_pic_dirs():
    """最近一次看到的图片文件夹（只查记着的，不重新看）。"""
    with _accts_lock:
        return _uniq([d for a in _accts.values() for d in a["dirs"]])


def running_pic_dirs():
    """现在开着的每个 QQ 登录的号的图片文件夹。"""
    look_accounts()
    return seen_pic_dirs()


def dir_acct(path):
    """图片文件夹是哪个 QQ 号的；路径里看不出来（自己挪过位置的）返回空。"""
    m = ACCT_RE.match(path)
    return m.group(2) if m else ""


def detect_pic_dirs(manual=""):
    """返回 ([Pic 文件夹, …], 说明)；找不到返回 ([], 原因)。"""
    if manual:
        out = []
        for m in re.split(r"[;；|\n]", manual):       # 可以填几个，用分号隔开
            m = m.strip().strip('"').rstrip("\\/")
            if not m:
                continue
            if os.path.basename(m).lower() == "pic" and os.path.isdir(m):
                out.append(m)
                continue
            root = _norm_root(m)
            accts = _accounts(root)
            if accts:
                out.append(_newest(root, accts))
        if out:
            return _uniq(out), "设置里填的"
    # ① 正在运行的 QQ
    run = running_pic_dirs()
    if run:
        return run, "从正在运行的 QQ 找到"
    roots = []
    appdata = os.environ.get("APPDATA", "")
    # ② QQ 日志
    for logdir in (os.path.join(appdata, "QQ", "log"), os.path.join(appdata, "Tencent", "QQ", "log")):
        try:
            logs = sorted((os.path.join(logdir, x) for x in os.listdir(logdir) if x.endswith(".log")),
                          key=os.path.getmtime, reverse=True)[:6]
        except OSError:
            continue
        for lp in logs:
            try:
                with open(lp, "rb") as fh:
                    txt = fh.read(4_000_000).decode("utf-8", "ignore")
                roots += [_norm_root(m.group(1)) for m in TF_RE.finditer(txt)]
            except OSError:
                pass
    # ③ 默认位置、④ 旧版设置
    roots.append(os.path.join(os.path.expanduser("~"), "Documents", "Tencent Files"))
    try:
        with open(os.path.join(appdata, "Tencent", "QQ", "UserDataInfo.ini"), encoding="gbk", errors="ignore") as fh:
            for line in fh:
                if line.lower().startswith("userdatasavepath="):
                    roots.append(_norm_root(line.split("=", 1)[1]))
    except OSError:
        pass
    for r in dict.fromkeys(roots):
        accts = _accounts(r)
        if accts:
            return [_newest(r, accts)], "从 QQ 的记录里找到"
    # ⑤ 各磁盘浅层搜索（最多 3 层、5 秒）
    deadline = time.time() + 5
    for part in psutil.disk_partitions(all=False):
        if "cdrom" in part.opts or not os.path.isdir(part.mountpoint):
            continue
        stack = [(part.mountpoint, 0)]
        while stack and time.time() < deadline:
            d, depth = stack.pop()
            try:
                for e in os.scandir(d):
                    if not e.is_dir(follow_symlinks=False):
                        continue
                    if e.name.lower() == "tencent files":
                        accts = _accounts(e.path)
                        if accts:
                            return [_newest(e.path, accts)], "在磁盘上找到"
                    elif depth < 2 and not e.name.startswith(("$", ".")) and e.name.lower() not in ("windows", "program files", "program files (x86)", "programdata"):
                        stack.append((e.path, depth + 1))
            except OSError:
                pass
    return [], "没找到 QQ 的图片缓存文件夹"


def _newest(root, accts):
    """多个 QQ 号时，取最近收过图的那个。"""
    def last(a):
        try:
            return max(os.path.getmtime(os.path.join(_pic_dir(root, a), m)) for m in os.listdir(_pic_dir(root, a)))
        except (OSError, ValueError):
            return 0
    return _pic_dir(root, max(accts, key=last))


# ---------------------------------------------------------------- 盯住缓存里的新图
class QQImageCache:
    KEEP = 24 * 3600   # 只记最近 24 小时的图，够匹配用了

    def __init__(self, settings):
        self.settings = settings
        self.pic_dirs = []   # 开着几个 QQ 就有几个
        self.lock = threading.RLock()
        self.files = {}      # md5 -> {"at": {QQ 号: 最早出现时间}, "ori": 路径, "thumbs": [路径]}
        self.timeline = []   # [(t, md5, QQ 号)] 按时间排好；几个号收到同一张图，各记一条
        self.known = set()   # 已经看过的文件（完整路径：不同 QQ 号的文件夹里可能有同名的）
        self.dims = {}       # md5 -> (w, h)
        self.status = {"pic_dir": "", "how": "", "files": 0, "last_scan": 0, "error": ""}
        self._detect_at, self._manual = 0, None

    def ensure_dir(self):
        manual = (self.settings.get("qq_pic_dir") or "").strip()
        fresh = not manual and set(seen_pic_dirs()) - set(self.pic_dirs)       # 采集那边刚认出一个新登录的号：不用等满一分钟
        if manual == self._manual and time.time() - self._detect_at < 60 and not fresh:      # 每分钟重新看一次：换了号、又开了一个 QQ 都能跟上
            return bool(self.pic_dirs)
        changed, self._manual, self._detect_at = manual != self._manual, manual, time.time()
        have = [d for d in self.pic_dirs if os.path.isdir(d)]
        if have and not changed and not manual:
            dirs, how = running_pic_dirs() or have, self.status["how"]         # QQ 关着、暂时看不出来：先照旧
            if dirs != have:
                how = "从正在运行的 QQ 找到"
        else:
            dirs, how = detect_pic_dirs(manual)
        if set(dirs) != set(self.pic_dirs):
            with self.lock:              # 已经认出来的图留着（24 小时后自己过期），换号前的提示词还能配上
                self.pic_dirs = dirs
            for d in dirs:
                log.info("QQ 图片缓存：%s（%s）", d, how)
        self.status.update(pic_dir="；".join(dirs), how=how, error="" if dirs else how)
        return bool(dirs)

    def scan(self):
        if not self.ensure_dir():
            return 0
        now = time.time()
        months = {time.strftime("%Y-%m", time.localtime(now)), time.strftime("%Y-%m", time.localtime(now - 86400))}
        added = 0
        new_items = []
        for root in list(self.pic_dirs):
            acct = dir_acct(root)
            for month, sub in [(m, x) for m in months for x in ("Ori", "Thumb")]:
                d = os.path.join(root, month, sub)
                try:
                    it = os.scandir(d)
                except OSError:
                    continue
                with it:
                    for e in it:
                        if e.path in self.known:
                            continue
                        self.known.add(e.path)
                        m = MD5_RE.match(e.name)
                        if not m:
                            continue
                        try:
                            t = e.stat().st_ctime
                        except OSError:
                            continue
                        if t < now - self.KEEP:
                            continue
                        new_items.append((m.group(1).lower(), t, sub, e.path, acct))
        with self.lock:
            for md5, t, sub, path, acct in new_items:
                f = self.files.get(md5)
                if not f:
                    f = self.files[md5] = {"at": {}, "ori": None, "thumbs": []}
                    added += 1
                old = f["at"].get(acct)
                if old is None or t < old:
                    if old is not None:
                        self.timeline.remove((old, md5, acct))
                    f["at"][acct] = t
                    bisect.insort(self.timeline, (t, md5, acct))
                if sub == "Ori":
                    f["ori"] = f["ori"] or path
                else:
                    f["thumbs"].append(path)
            # 太旧的不要了
            cut = bisect.bisect_left(self.timeline, (now - self.KEEP, ""))
            for _, md5, acct in self.timeline[:cut]:
                f = self.files.get(md5)
                if f:
                    f["at"].pop(acct, None)
                    if not f["at"]:            # 哪个号都不用再记了
                        self.files.pop(md5, None)
                        self.dims.pop(md5, None)
            self.timeline = self.timeline[cut:]
            self.status.update(files=len(self.files), last_scan=now)
        return added

    def candidates(self, t0, t1, acct=""):
        """这段时间收到的图。给了 QQ 号就只在那个号收到的图里找；文件夹看不出是哪个号的，也算上。"""
        with self.lock:
            lo = bisect.bisect_left(self.timeline, (t0, ""))
            hi = bisect.bisect_right(self.timeline, (t1, "~"))
            got = {}
            for t, md5, a in self.timeline[lo:hi]:
                if not acct or not a or a == acct:
                    got.setdefault(md5, t)         # 同一张只算一次，取最早的
            return [(t, md5) for md5, t in got.items()]

    def best_path(self, md5):
        f = self.files.get(md5)
        if not f:
            return None
        if f["ori"] and os.path.exists(f["ori"]):
            return f["ori"]
        thumbs = [p for p in f["thumbs"] if os.path.exists(p)]
        thumbs.sort(key=lambda p: ("_720" in p, os.path.getsize(p)), reverse=True)
        return thumbs[0] if thumbs else None

    def size_of(self, md5):
        if md5 in self.dims:
            return self.dims[md5]
        p = self.best_path(md5)
        s = image_size(p) if p else None
        if s and s[0] and s[1]:
            self.dims[md5] = s
        return s


def _probe_qq_cli(args):
    out = {}
    for a in args:
        try:
            pid = int(a)
            out[str(pid)] = _look_qq(psutil.Process(pid))
        except Exception:
            continue
    sys.stdout.write(json.dumps(out, ensure_ascii=False))
    sys.stdout.flush()


if __name__ == "__main__" and len(sys.argv) >= 3 and sys.argv[1] == "--probe-qq":
    _probe_qq_cli(sys.argv[2:])
