"""通过 Windows UI Automation（无障碍接口）直接读取 QQNT 聊天窗口里的消息文字，不用 OCR、不截图。

QQNT 是 Chromium/Electron 做的，它的无障碍树里每条消息都是一个 class=ml-item 的节点，
AutomationId 就是 QQ 的消息 ID（高 32 位是发送时间戳），里面带发送者、内容、回复引用等。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import time

import psutil
import uiautomation as auto

from bottom import Keeper, Pane, no_steal
from occlusion import fully_covered
from qqcache import qq_account, qq_procs

log = logging.getLogger("collector")
user32 = ctypes.windll.user32
WNDENUMPROC = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)

auto.SetGlobalSearchTimeout(2)


# ---------------------------------------------------------------- 窗口枚举
def qq_pids():
    return set(qq_procs())


_draws = {}     # (pid, 启动时间) → 这个 QQ 是不是带着“挡住也刷新”的参数启动的
on_qq_exe = None     # 回调(路径)：看到 QQ 主程序时告诉主程序它在哪


def qq_mains():
    """开着的每个 QQ（可能同时开几个）：{主程序 pid: 是不是「挡住也刷新」的}。
    是的话窗口被完全挡住、藏到屏幕外也照常刷新，读得到（2026-12-22 实测）；最小化不行。"""
    ps, out = qq_procs(), {}
    for pid, (p, parent) in ps.items():
        if parent in ps:       # 界面、显卡之类的子进程
            continue
        try:
            k = (pid, p.create_time())
        except psutil.Error:
            continue
        if k not in _draws:
            try:
                a = " ".join(p.cmdline())
                _draws[k] = "--disable-backgrounding-occluded-windows" in a or "CalculateNativeWinOcclusion" in a
                if on_qq_exe:
                    on_qq_exe(p.exe())
            except psutil.Error:
                continue
        out[pid] = _draws[k]
    return out


def window_pid(hwnd):
    pid = wt.DWORD()
    user32.GetWindowThreadProcessId(wt.HWND(hwnd), ctypes.byref(pid))
    return pid.value


def list_qq_windows():
    """返回所有可见的 QQ 顶层窗口 [(hwnd, 标题, 是否最小化)]。"""
    pids = qq_pids()
    if not pids:
        return []
    res = []

    def cb(hwnd, lp):
        pid = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids and user32.IsWindowVisible(hwnd):
            cls = ctypes.create_unicode_buffer(256)
            user32.GetClassNameW(hwnd, cls, 256)
            if cls.value == "Chrome_WidgetWin_1":
                n = user32.GetWindowTextLengthW(hwnd)
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                if buf.value:
                    res.append((int(hwnd), buf.value, bool(user32.IsIconic(hwnd))))
        return True

    user32.EnumWindows(WNDENUMPROC(cb), 0)
    return res


# ---------------------------------------------------------------- 时间
def decode_ts(msg_id: str):
    """QQNT 消息 ID 的高 32 位是 unix 时间戳（别人发的消息可靠；自己发的不一定）。"""
    try:
        ts = int(msg_id) >> 32
    except ValueError:
        return None
    now = time.time()
    if now - 3 * 365 * 86400 < ts < now + 86400:
        return ts
    return None


# ---------------------------------------------------------------- 解析单条消息
SKIP_CLASSES = ("reaction-item", "more-reaction", "message-extra-top", "msg-extra-bottom", "md-tips")


def _children(ctrl):
    try:
        return ctrl.GetChildren()
    except Exception:
        return []


def parse_item(item):
    """把一个 ml-item 节点解析成 dict。"""
    msg = {
        "msg_id": item.AutomationId,
        "sender": "",
        "is_self": False,
        "ts_label": "",
        "parts": [],        # 正文片段
        "reply": [],        # 被引用的内容（第一段是被引用人的名字）
        "reply_sender": None,
        "reply_parts": [],
        "reply_imgs": [],   # 被引用的图在引用框里的缩略图宽高（QQ 按原图比例缩放）
        "mentions": [],     # 消息里 @ 到的群友昵称（不拼进正文，仅给判断和配图做线索）
        "flags": set(),     # image/file/forward/card/system/face/video
        "imgs": [],         # 每张图在窗口里的显示宽高 [w, h]（QQ 按原图比例显示）
        "names": [],        # user-name 区域的文字（兜底取发送者）
    }

    def walk(ctrl, zone):
        for ch in _children(ctrl):
            try:
                cls = ch.ClassName or ""
                ctype = ch.ControlTypeName
                name = ch.Name or ""
            except Exception:
                continue
            if any(s in cls for s in SKIP_CLASSES):
                continue
            z = zone
            if "message__timestamp" in cls:
                z = "time"
            elif "avatar-span" in cls:
                if name and not msg["sender"]:
                    msg["sender"] = name
                continue
            elif "user-name" in cls:
                z = "name"
            elif "group-member-label" in cls or "q-tag" in cls:
                z = "label"
            elif "reply-element" in cls:
                z = "reply"
            elif "gray-tip" in cls:
                msg["flags"].add("system")
            elif "forward-msg" in cls:
                msg["flags"].add("forward")
            elif "file-element" in cls or "file-message" in cls:
                msg["flags"].add("file")
            elif "ark-msg-content" in cls:
                msg["flags"].add("card")
            elif "video-element" in cls:
                msg["flags"].add("video")
                if zone == "content":
                    msg["parts"].append("[视频]")
            elif "text-element--at" in cls:
                z = "at"  # @某人：不算正文（复制提示词时不该带上）
            elif "lottie" in cls and zone == "content":
                msg["flags"].add("face")
                msg["parts"].append("[表情]")
                continue
            if "message-container--self" in cls:
                msg["is_self"] = True
            if "fwd-content" in cls or "fwd-title" in cls:
                z = "fwd" if z == "content" else z

            if ctype == "TextControl":
                if name:
                    if z == "time":
                        msg["ts_label"] = name
                    elif z == "name":
                        msg["names"].append(name)
                    elif z == "label":
                        pass
                    elif z == "at":
                        who = name.lstrip("@＠").strip()
                        if who and who not in msg["mentions"]:
                            msg["mentions"].append(who)
                    elif z == "reply":
                        if name != "false":
                            msg["reply"].append(name)
                            if msg["reply_sender"] is None:
                                msg["reply_sender"] = name
                            else:
                                msg["reply_parts"].append(name)
                    elif z == "fwd":
                        msg["parts"].append(name + "\n")
                    else:
                        msg["parts"].append(name)
                continue
            if ctype == "ImageControl" and z == "reply" and cls:
                # 引用里的图（箭头小图标没有 class，被引用的图有）
                msg["reply"].append("[图片]")
                msg["reply_parts"].append("[图片]")
                try:
                    r = ch.BoundingRectangle
                    w, h = r.right - r.left, r.bottom - r.top
                    msg["reply_imgs"].append([w, h] if w > 0 and h > 0 else None)
                except Exception:
                    msg["reply_imgs"].append(None)
                continue
            if ctype == "ImageControl" and z == "content":
                if "pic-element" in cls:
                    msg["flags"].add("image")
                    msg["parts"].append("[图片]")
                    try:
                        r = ch.BoundingRectangle
                        w, h = r.right - r.left, r.bottom - r.top
                        msg["imgs"].append([w, h] if w > 0 and h > 0 else None)
                    except Exception:
                        msg["imgs"].append(None)
                elif "market-face" in cls:
                    msg["flags"].add("face")
                    msg["parts"].append("[动画表情]")
            if "face-element" in cls and "market-face" not in cls and z == "content":
                msg["flags"].add("face")
                msg["parts"].append("[表情]")
                continue
            if "message-content__wrapper" in cls:
                z = "content"
            walk(ch, z)

    walk(item, "other")
    if not msg["sender"]:
        for n in msg["names"]:
            msg["sender"] = n.split("｜")[0]
            break
    text = "".join(msg["parts"]).strip()
    flags = msg["flags"]
    if "system" in flags:
        kind = "system"
    elif "forward" in flags:
        kind = "forward"
        text = "[合并转发]\n" + text
    elif "file" in flags:
        kind = "file"
        text = "[文件] " + text
    elif "card" in flags:
        kind = "card"
        text = "[卡片] " + text
    elif text and text.replace("[图片]", "").replace("[表情]", "").replace("[动画表情]", "").strip():
        kind = "text"
    elif "image" in flags:
        kind = "image"
    elif "video" in flags:
        kind = "video"
    else:
        kind = "other"
        text = text or "[其他类型消息]"
    return {
        "msg_id": msg["msg_id"],
        "sender": msg["sender"],
        "is_self": msg["is_self"],
        "ts_label": msg["ts_label"],
        "text": text,
        "reply": "".join(msg["reply"]).strip(),
        "reply_sender": (msg["reply_sender"] or "").strip() or None,
        "reply_text": "".join(msg["reply_parts"]).strip() or None,
        "reply_imgs": msg["reply_imgs"] or None,
        "mentions": msg["mentions"] or None,
        "kind": kind,
        "imgs": msg["imgs"] or None,
    }


def restore_windows(hwnds):
    """把最小化的窗口恢复成原来的大小和位置。只在你点了网页上的「全部点开」时才调用。"""
    n = 0
    for h in hwnds:
        try:
            if user32.IsIconic(h):
                user32.ShowWindow(h, 9)   # SW_RESTORE
                n += 1
        except Exception:
            pass
    return n


def front_window(hwnd):
    """把一个窗口切到最前面（最小化了就先恢复）。只在你点了网页上的「点开」「切到前台」时才调用。
    后台程序不能直接抢前台，所以先临时置顶再取消，窗口就到最上面了；本来就置顶的不动它。"""
    h = wt.HWND(hwnd)
    if not user32.IsWindow(h):
        return False
    if user32.IsIconic(h):
        user32.ShowWindow(h, 9)   # SW_RESTORE
    if not user32.GetWindowLongW(h, -20) & 0x8:   # GWL_EXSTYLE 里的 WS_EX_TOPMOST
        flags = 0x1 | 0x2 | 0x10 | 0x40           # 不改大小、不改位置、不抢焦点、显示出来
        user32.SetWindowPos(h, wt.HWND(-1), 0, 0, 0, 0, flags)
        user32.SetWindowPos(h, wt.HWND(-2), 0, 0, 0, 0, flags)
    if not user32.SetForegroundWindow(h):         # 系统不让抢焦点时，任务栏图标会一直闪：关掉
        user32.FlashWindow(h, False)
    return True


# ---------------------------------------------------------------- 单个窗口
class ChatWindow:
    def __init__(self, hwnd, title):
        self.hwnd = hwnd
        self.title = title
        self.chat_name = title
        self.list_ctrl = None
        self.last_ok = 0
        self.error = ""
        self.msg_count = 0
        self.retry = {}  # msg_id -> 尝试次数（内容还没渲染出来时重试）
        # 最小化：QQ 不再往最小化的窗口里放新消息（实测），读不到；点开后也只补出最近二十来条
        self.iconic = False
        self.min_since = 0      # 从什么时候开始最小化的
        self.min_warned = False # 这次最小化记过日志没有
        self.hid_since = 0      # 从什么时候开始被别的程序完全挡住的（0 = 没有）
        self.pid = 0            # 所属 QQ 主进程编号
        self.keeps = False      # 这个窗口所在的 QQ 是不是「挡住也刷新」的
        self.acct = ""          # 这个窗口是哪个 QQ 号的（认不出来就空着）
        # 图片查看器、群精华这类窗口没有消息列表，排除掉（见 judge）
        self.not_chat = False
        self.born, self.misses, self.next_try = time.time(), 0, 0
        self.name_waits = 0     # 窗口标题带省略号时，多等几轮读出完整群名再入库

    @property
    def hidden(self):
        """被完全挡住了：QQ 不刷新，读不到新消息。刚挡住几秒的不算，免得切换窗口时一直闪。"""
        return bool(self.hid_since and not self.iconic and time.time() - self.hid_since >= 6)

    def judge(self):
        """每看完一次叫一下：从来没出现过消息列表的窗口就不是聊天窗口，不再每轮去看，也不列出来。
        QQ 没有标明窗口类型，但聊天窗口一定有消息列表（没人说话的群也有）。
        给 15 秒以上慢慢加载；排除以后每 1 分钟复查一次，判错了会自动加回。
        读到过一次的永远不排除；QQ 主面板随时可能切到聊天，也不排除。"""
        if self.last_ok or self.title == "QQ":
            self.not_chat = False
            return
        self.misses += 1
        if self.misses >= 5 and time.time() - self.born >= 15:
            if not self.not_chat:
                log.info("不是聊天窗口，不监听：「%s」", self.title)
            self.not_chat, self.next_try = True, time.time() + 60

    def _find_list(self):
        root = auto.ControlFromHandle(self.hwnd)
        lst = root.PaneControl(Name="消息列表", searchDepth=22)
        if not lst.Exists(0, 0):   # 只找一遍，不干等：没有的话下一轮再看（以前等 1 秒，开几个图片查看器一轮就慢好几秒）
            return None, root
        return lst, root

    def _chat_name(self, root):
        try:
            btn = root.ButtonControl(searchDepth=22, Compare=lambda c, d: "chat-header__contact-name" in (c.ClassName or ""))
            if btn.Exists(0.5, 0.1):
                nm = btn.Name or ""
                if nm:
                    self.name_waits = 0
                    return nm
        except Exception:
            pass
        # QQ 独立窗口标题常被截断成「群名…」，之前已经读到过完整群名时不要退回截断标题
        if self.title != "QQ" and self.chat_name and self.chat_name != self.title:
            stem = self.title[:-3] if self.title.endswith("...") else self.title[:-1] if self.title.endswith("…") else ""
            if stem and self.chat_name.startswith(stem):
                return self.chat_name
        return self.title

    def items(self):
        """返回当前窗口里渲染出来的所有 ml-item 节点。"""
        for attempt in range(2):
            try:
                if self.list_ctrl is None:
                    lst, root = self._find_list()
                    if lst is None:
                        self.error = "主面板现在没打开聊天" if self.title == "QQ" else "暂时读不到" if self.last_ok else "正在确认是不是聊天窗口"
                        return []
                    self.list_ctrl = lst
                    self.chat_name = self._chat_name(root)
                sv = _children(self.list_ctrl)
                if not sv:
                    raise RuntimeError("empty")
                lst_node = _children(sv[0])
                if not lst_node:
                    raise RuntimeError("empty")
                its = [c for c in _children(lst_node[0]) if (c.ClassName or "").startswith("ml-item")]
                self.error = ""
                self.last_ok = time.time()
                return its
            except Exception as e:  # 元素失效：重新查找
                self.list_ctrl = None
                self.error = f"读取失败：{e}"
        return []

    def refresh_name(self):
        try:
            root = auto.ControlFromHandle(self.hwnd)
            self.chat_name = self._chat_name(root)
        except Exception:
            pass


# ---------------------------------------------------------------- 总采集器
class Collector:
    """反复扫描所有 QQ 窗口，把没见过的消息交给 on_message 回调。"""

    def __init__(self, store, on_message, settings):
        self.store = store
        self.on_message = on_message
        self.settings = settings
        self.windows = {}       # hwnd -> ChatWindow
        self.seen = {}          # chat_name -> set(msg_id)
        self.status = {"running": False, "last_scan": 0, "scan_ms": 0, "windows": [], "skipped": [], "keeps_drawing": False, "qq_count": 0, "std_qq": 0, "qqs": [], "qq_running": False, "error": ""}
        self.stop_flag = False
        self.after_scan = None  # 每轮读完以后在同一个线程里叫一下（认群友的 QQ 号）
        self.scan_no = 0
        self.keeper = Keeper(settings)      # 让聊天窗口一直停在最新消息

    def minimized(self):
        """现在最小化着的聊天窗口"""
        return [w for w in list(self.windows.values()) if w.iconic and w.last_ok]

    def open_windows(self, hwnd=None):
        """hwnd 不填：把最小化的聊天窗口全部点开；填了：只把这一个切到前台。返回弄好了几个。
        只认正在监听的 QQ 窗口，别的窗口编号不理。"""
        if hwnd is None:
            wins = self.minimized()
            n = restore_windows([w.hwnd for w in wins])
        else:
            w = self.windows.get(hwnd)
            wins = [w] if w and front_window(w.hwnd) else []
            n = len(wins)
        done = {w.hwnd for w in wins}
        for w in wins:                    # 马上更新状态，网页不用等下一轮扫描
            w.iconic, w.min_since, w.min_warned, w.hid_since = False, 0, False, 0
        self.status["windows"] = [{**x, "minimized": False, "min_since": 0, "hidden": False, "hid_since": 0, "covered": False} if x["hwnd"] in done else x
                                  for x in self.status["windows"]]
        return n

    @staticmethod
    def _acct(hwnd, since):
        try:
            return qq_account(window_pid(hwnd), since)
        except Exception:
            log.exception("认窗口是哪个 QQ 号时出错")
            return ""

    def _seen_for(self, chat):
        if chat not in self.seen:
            self.seen[chat] = self.store.known_ids(chat)
        return self.seen[chat]

    def scan_once(self):
        t0 = time.time()
        self.scan_no += 1
        self.keeper.begin_scan()
        wins = [x for x in list_qq_windows() if x[1] != "资料卡"]      # 点头像弹出来的小卡片，不是聊天
        self.status["qq_running"] = bool(qq_pids())
        alive = set()
        new_total = 0
        for hwnd, title, iconic in wins:
            alive.add(hwnd)
            w = self.windows.get(hwnd)
            if w is None:
                w = self.windows[hwnd] = ChatWindow(hwnd, title)
                w.acct = self._acct(hwnd, t0)       # 刚开的窗口：现在就看一眼，换了号也不会认成旧的
            elif w.title != title:
                # 主窗口切换了会话，标题会变
                w.title = title
                w.list_ctrl = None
                w.name_waits = 0
                w.not_chat, w.born, w.misses = False, time.time(), 0   # 换了内容，重新认一遍
            elif w.list_ctrl is not None and title != "QQ" and (
                self.scan_no % 20 == 0 or (w.chat_name == w.title and w.title.endswith(("…", "...")))
            ):
                w.refresh_name()
            if iconic and not w.iconic:
                w.min_since, w.min_warned = time.time(), False
            w.iconic = iconic
            w.acct = self._acct(hwnd, t0 - (90 if w.acct else 10))     # 平时用记着的，配图那边每分钟会更新；刚登录还认不出来的，10 秒看一次
            if w.not_chat and time.time() < w.next_try:
                continue
            its = w.items()
            w.judge()
            if not its:
                continue
            if title == "QQ":   # 主面板里切换会话时窗口标题不变，每轮读完消息再看一眼群名：
                before = w.chat_name
                w.refresh_name()   # 和上一轮不一样（刚切过来）、或者群名还没显示出来，这一轮先不记，免得记到别的群名下
                if w.chat_name != before or w.chat_name == "QQ":
                    continue
            elif w.chat_name == title and title.endswith(("…", "...")):
                # 独立窗口刚打开时顶部完整群名可能还没渲染出来，先别拿截断的窗口标题入库，免得误报「改名了」
                w.refresh_name()
                if w.chat_name == title and w.name_waits < 5:
                    w.name_waits += 1
                    continue
            chat = w.chat_name
            seen = self._seen_for(chat)
            last_label, ids = "", []
            for it in its:
                try:
                    mid = it.AutomationId
                except Exception:
                    continue
                if not mid:
                    continue
                ids.append(mid)
                if mid in seen:
                    continue
                try:
                    m = parse_item(it)
                except Exception as e:
                    log.debug("parse fail %s", e)
                    continue
                if m["ts_label"]:
                    last_label = m["ts_label"]
                if m["kind"] == "other" and not m["text"]:
                    # 可能还没渲染完，重试几次
                    n = w.retry.get(mid, 0) + 1
                    w.retry[mid] = n
                    if n < 4:
                        continue
                seen.add(mid)
                m["chat"], m["acct"] = chat, w.acct
                m["ts"] = decode_ts(mid) if not m["is_self"] else None
                m["ts_label"] = m["ts_label"] or last_label
                if not m["ts"]:
                    m["ts"] = int(time.time())
                try:
                    self.on_message(m)
                    new_total += 1
                    w.msg_count += 1
                except Exception:
                    log.exception("on_message 失败")
            if ids and not iconic:
                try:
                    self.keeper.look(hwnd, chat, ids, decode_ts, lambda: Pane(_children(w.list_ctrl)[0], w.list_ctrl, its[-1], hwnd=hwnd))
                except Exception as e:      # 正好在重画、列表换了：下一轮再看
                    log.debug("看滚动位置时出错：%s", e)
        self.keeper.forget(alive)
        for h in list(self.windows):
            if h not in alive:
                del self.windows[h]
        # 正在读着的群。同一个群可能开了两个窗口（单独的窗口 + 主面板正好停在这个群）：有一个在读就不算漏
        try:
            mains = qq_mains()
            for w in self.windows.values():
                w.pid = window_pid(w.hwnd)
                w.keeps = mains.get(w.pid, False)
            covered = fully_covered([w.hwnd for w in self.windows.values() if w.last_ok and not w.keeps])
            self.status["qq_count"], self.status["std_qq"] = len(mains), sum(not v for v in mains.values())
            self.status["keeps_drawing"] = bool(mains) and all(mains.values())
            self.status["qqs"] = [{"pid": pid, "acct": qq_account(pid, t0 - 90), "keeps": bool(keeps)}
                                  for pid, keeps in sorted(mains.items())]
        except Exception:
            log.exception("检查窗口有没有被挡住时出错")
            covered = set()
        for w in self.windows.values():
            w.hid_since = (w.hid_since or time.time()) if w.hwnd in covered else 0
        reading = {w.chat_name for w in self.windows.values()
                   if not w.iconic and not w.hidden and w.last_ok and time.time() - w.last_ok < 30}
        # 聊天窗口最小化了 6 秒以上（不是一下子点开又点回来）：记一笔日志，网页上会显示。认不出消息列表的窗口（图片查看器之类）不算
        fresh = [w for w in self.windows.values()
                 if w.iconic and not w.min_warned and w.last_ok and time.time() - w.min_since >= 6 and w.chat_name not in reading]
        if fresh:
            for w in fresh:
                w.min_warned = True
            log.info("QQ 窗口被最小化了：%s", "、".join(f"「{w.chat_name}」" for w in fresh))
        self.status["last_scan"] = time.time()
        self.status["scan_ms"] = int((time.time() - t0) * 1000)
        self.status["windows"] = [
            {
                "hwnd": w.hwnd,
                "pid": w.pid,
                "title": w.title,
                "chat": w.chat_name,
                "acct": w.acct,
                "ok": bool(w.last_ok and time.time() - w.last_ok < 30),
                "error": w.error,
                "count": w.msg_count,
                "minimized": bool(w.iconic and w.last_ok),   # 是聊天窗口、而且最小化了
                "keeps": w.keeps,                            # 所在的 QQ 是「挡住也刷新」的，可以藏起来
                "hidden": w.hidden,                          # 被别的程序完全挡住了
                "hid_since": w.hid_since if w.hidden else 0,
                "covered": bool((w.iconic or w.hidden) and w.chat_name in reading),   # 这个窗口读不到，但另一个窗口正在读同一个群
                # 原来能读到、现在读不到了。一直读不到的多半不是聊天窗口（图片查看器、群精华），主面板切到别的页也正常，都不算
                "lost": bool(w.last_ok and not w.iconic and time.time() - w.last_ok >= 30 and w.title != "QQ" and w.chat_name not in reading),
                "min_since": w.min_since if w.iconic else 0,
            }
            for w in self.windows.values() if not w.not_chat
        ]
        self.status["skipped"] = [w.title for w in self.windows.values() if w.not_chat]   # 不是聊天的，只在弹层最下面提一句
        return new_total

    def run(self):
        self.status["running"] = True
        with auto.UIAutomationInitializerInThread(debug=False):
            self.keeper.can = no_steal()
            while not self.stop_flag:
                try:
                    if not self.settings.get("paused"):
                        self.scan_once()
                        self.status["error"] = ""
                        if self.after_scan:
                            self.after_scan(list(self.windows.values()))
                except Exception as e:
                    log.exception("扫描出错")
                    self.status["error"] = str(e)
                interval = max(1.0, float(self.settings.get("scan_interval", 3)))
                end = time.time() + interval
                while time.time() < end and not self.stop_flag:
                    time.sleep(0.2)
        self.status["running"] = False
