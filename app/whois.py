"""认出发提示词的人的 QQ 号。

QQ 的消息里只有群名片，没有号码，号码只写在资料卡上。所以：发过提示词、而且名字是第一次见到的人，
通过无障碍接口“按”一下他的头像，从弹出来的资料卡上读出号码，马上关掉（实测约半秒，2026-12-22）。
不动鼠标键盘，不抢焦点，也不算“有人在用电脑”，息屏守护不会被它弄醒。

规矩：
- 同一个群里的同一个名字，查到一次就记住，不再点；没读到的最多再试一次。
- 两次之间至少隔 30 秒。
- 黑屏遮罩开着、你正在 QQ 里操作、或者你自己开着资料卡时，都先不点。
- 只看资料卡，不碰上面的任何按钮。
在采集线程里、每轮读完消息以后叫一下（无障碍接口的对象不能跨线程用）。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import re
import time

import collector as C
from occlusion import fully_covered
from screenguard import idle_seconds

log = logging.getLogger("whois")
user32 = ctypes.WinDLL("user32")
user32.PostMessageW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.PostMessageW.restype = wt.BOOL

CARD = "资料卡"
WM_CLOSE = 0x0010
UIN_RE = re.compile(r"[1-9]\d{4,11}")
PRESS_WAIT = 5.0      # 等资料卡弹出来并加载出号码的最长时间（秒）
DELAY_CLEAN = 8.0     # 没等到或刚关完后，继续盯几秒以补关 QQ 延迟弹出的资料卡


def cards():
    """现在开着的资料卡小窗口。"""
    pids, out = C.qq_pids(), []

    def cb(hwnd, lp):
        if user32.IsWindowVisible(hwnd) and C.window_pid(hwnd) in pids:
            buf = ctypes.create_unicode_buffer(64)
            user32.GetWindowTextW(hwnd, buf, 64)
            if buf.value == CARD:
                user32.GetClassNameW(hwnd, buf, 64)
                if buf.value == "Chrome_WidgetWin_1":
                    out.append(int(hwnd))
        return True

    user32.EnumWindows(C.WNDENUMPROC(cb), 0)
    return out


def _close_one(hwnd, try_uia=False):
    user32.PostMessageW(wt.HWND(hwnd), WM_CLOSE, 0, 0)
    if try_uia:
        try:
            ctrl = C.auto.ControlFromHandle(hwnd)
            pat = ctrl.GetWindowPattern() if ctrl else None
            if pat:
                pat.Close(waitTime=0)
        except Exception:
            pass


def close_cards(keep=(), retries=6, wait=0.15):
    """关掉程序打开的资料卡，并反复确认真的消失了（刚弹出来的窗口第一发 WM_CLOSE 可能被忽略）。"""
    keep = set(keep)
    for attempt in range(max(1, retries)):
        left = [h for h in cards() if h not in keep]
        if not left:
            return True
        for h in left:
            _close_one(h, try_uia=attempt >= 2)
        time.sleep(wait)
    return not [h for h in cards() if h not in keep]


def using_qq():
    """你这几秒正在 QQ 里打字、点东西。"""
    return idle_seconds() < 5 and C.window_pid(user32.GetForegroundWindow()) in C.qq_pids()


def _find(ctrl, cls, depth=8):
    for c in C._children(ctrl):
        if cls in (c.ClassName or ""):
            return c
        got = _find(c, cls, depth - 1) if depth else None
        if got:
            return got
    return None


def read_card(hwnd):
    """资料卡上的 QQ 号；还没显示出来就返回空。"""
    texts = []

    def walk(ctrl, in_uid, depth):
        for c in C._children(ctrl):
            try:
                uid = in_uid or "header-uid" in (c.ClassName or "")
                if c.ControlTypeName == "TextControl":
                    texts.append(((c.Name or "").strip(), uid))
            except Exception:
                continue
            if depth:
                walk(c, uid, depth - 1)

    walk(C.auto.ControlFromHandle(hwnd), False, 24)
    for i, (t, uid) in enumerate(texts):
        if UIN_RE.fullmatch(t) and (uid or (i and texts[i - 1][0].rstrip(":：") in ("QQ", "QQ号"))):
            return t
    return ""


class Whois:
    GAP = 30          # 两次之间至少隔几秒

    def __init__(self, store, settings, guard):
        self.store, self.settings, self.guard = store, settings, guard
        self.next_at = 0
        self.looked = {}          # (群, 名字) → 找过的最新一条消息；没有新消息就不再去窗口里找
        self.last = ("", "")      # 上次认出的 (名字, 号码)
        self._clean_until = 0     # 延迟弹出兜底清理截止时间
        self._clean_keep = set()  # 点之前本来就开着的资料卡，绝不误关
        self._clean_target = None # (群, 名字) 若延迟弹出时还没读到号，顺手补读

    def _sweep_delayed(self, now):
        """兜底清理：有时点完头像后 QQ 卡了几秒才弹出资料卡，下一轮扫描把它顺手关掉。"""
        if not self._clean_until:
            return
        if now >= self._clean_until or using_qq():
            self._clean_until = 0
            self._clean_keep = set()
            self._clean_target = None
            return
        leaked = [h for h in cards() if h not in self._clean_keep]
        if not leaked:
            return
        got = ""
        if self._clean_target:
            got = next((u for u in (read_card(h) for h in leaked) if u), "")
            if got:
                chat, name = self._clean_target
                self.store.set_uin(chat, name, got)
                self.last = (name, got)
                self._clean_target = None
                log.info("延迟弹出的资料卡里补读到了「%s」%s的 QQ 号", chat, name)
        if close_cards(keep=self._clean_keep):
            log.info("已关闭延迟弹出的资料卡")
            self._clean_until = 0
            self._clean_keep = set()
            self._clean_target = None

    def step(self, windows):
        now = time.time()
        self._sweep_delayed(now)
        if not self.settings.get("find_uin", True) or now < self.next_at or self.guard.status.get("active") or self.guard.status.get("display_off"):
            return
        for (chat, name), (newest, ids) in self.store.uin_todo().items():
            if self.looked.get((chat, name)) == newest:
                continue
            wins = [w for w in windows if w.chat_name == chat and not w.iconic and not w.hidden and w.last_ok and now - w.last_ok < 30]
            if not wins:
                continue
            w = sorted(wins, key=lambda x: x.title == "QQ")[0]       # 有单独的窗口就不用主面板
            item = next((it for it in reversed(w.items()) if it.AutomationId in ids), None)
            span = _find(item, "avatar-span") if item else None
            if not span or (span.Name or "") != name:                # 已经不在窗口里了：等他下次说话
                self.looked[(chat, name)] = newest
                continue
            if using_qq() or cards():
                return
            self.next_at = now + self.GAP
            behind = bool(fully_covered([w.hwnd]))
            before = set(cards())
            t0 = time.time()
            uin, seen_new, closed = self.press(span, name, before=before)
            self.store.set_uin(chat, name, uin)
            if not seen_new or not closed:
                # 没等到弹窗或第一轮没关干净：接下来 8 秒继续盯着，弹出来就顺手补读并关掉
                self._clean_until = time.time() + DELAY_CLEAN
                self._clean_keep = before
                self._clean_target = None if uin else (chat, name)
            log.info("%s「%s」%s的 QQ 号，用时 %.1f 秒%s%s", "认出了" if uin else "没读到", chat, name, time.time() - t0,
                     "（窗口当时被完全挡住）" if behind else "",
                     "" if closed else "（资料卡暂未关掉，稍后自动补关）")
            return

    def press(self, span, name, before=None):
        """按一下头像，读资料卡上的号码，确认关掉。返回 (号码, 是否见过新卡片, 是否已关干净)。"""
        before = set(cards()) if before is None else set(before)
        seen_new, closed, result_uin = False, True, ""
        clicked = False
        try:
            pat = span.GetLegacyIAccessiblePattern()
            if not pat:
                return "", False, True
            pat.DoDefaultAction(waitTime=0)
            clicked = True
            end, uin = time.time() + PRESS_WAIT, ""
            while time.time() < end:
                time.sleep(0.05)
                cur = [h for h in cards() if h not in before]
                if cur:
                    seen_new = True
                got = next((u for u in (read_card(h) for h in cur) if u), "")
                if got and got == uin:          # 连着两次读到一样的才算数：资料卡可能先闪出上一个人的内容
                    if got == self.last[1] and name != self.last[0] and time.time() < end - 0.8:
                        self.last = ("", "")    # 和上一个人的号码一样：多等一下再看（同一个人改了名片，或者内容还没换过来）
                        time.sleep(0.8)
                        uin = ""
                        continue
                    self.last = (name, got)
                    result_uin = got
                    break
                uin = got
        except Exception:
            log.exception("看资料卡时出错")
        finally:
            if clicked:
                closed = close_cards(keep=before)
                # 若刚点完还没见到新卡片，短暂再看一眼防止恰好在退出瞬间弹出
                if not seen_new and closed:
                    time.sleep(0.2)
                    if [h for h in cards() if h not in before]:
                        seen_new = True
                        closed = close_cards(keep=before)
                if not closed:
                    log.warning("资料卡关闭重试后仍在，将由下一轮扫描继续补关")
        return result_uin, seen_new, closed
