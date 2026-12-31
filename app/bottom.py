"""让 QQ 聊天窗口一直停在最新消息。

QQ 的窗口有时会自己“定住”：群里有新消息也不往下走，也没有任何提示，要滚一下滚轮才出来。窗口一次只装得下二十来条，
定住久了中间的消息就漏了。这里用无障碍接口直接设滚动位置：不动鼠标、不按按钮、不抢前台窗口。

- 没有新消息时：无人操作电脑每 5 分钟推一次；你在操作电脑或上翻查看过历史记录时，每 10 分钟推一次。每次来了新消息都重新计时。
- 推的时候会先往上拉一些、再向下拉回 100% 并往下多滚几格（拉过头，让 QQ 真正收到越界滚动事件）。
- 你正在用的窗口、鼠标停在上面的窗口都不动。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import time

import comtypes.client
import uiautomation as auto
import uiautomation.uiautomation as _u

log = logging.getLogger("bottom")
user32 = ctypes.WinDLL("user32")
user32.GetForegroundWindow.restype = wt.HWND
user32.WindowFromPoint.argtypes, user32.WindowFromPoint.restype = [wt.POINT], wt.HWND
user32.GetAncestor.argtypes, user32.GetAncestor.restype = [wt.HWND, wt.UINT], wt.HWND
user32.FindWindowExW.argtypes = [wt.HWND, wt.HWND, wt.LPCWSTR, wt.LPCWSTR]
user32.FindWindowExW.restype = wt.HWND
user32.PostMessageW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.PostMessageW.restype = wt.BOOL
user32.GetAsyncKeyState.argtypes = [wt.INT]
user32.GetAsyncKeyState.restype = wt.SHORT

WM_MOUSEWHEEL = 0x020A
WHEEL_DELTA = 120
OVERSHOOT_NOTCHES = 3              # 到底后再往下多滚几格（拉过头）
_MODIFIER_VKS = (0x11, 0x12, 0x10) # Ctrl / Alt / Shift：按住修饰键时不发滚轮，防误触发缩放

QUIET = 300                        # 无人操作时：从最新消息起多久没新消息就推一次（5 分钟）
ACTIVE = 600                       # 你在操作电脑或上翻过窗口离开后：多久推一次（10 分钟）
STUCK, SCROLLED, QUIET_MAX = QUIET, ACTIVE, QUIET
PUSH_PX = 120                      # 假底部时往上推开的像素，确保离开 QQ 吸底阈值
MIN_PUSH_PCT = 0.05                # 虚拟列表很长时至少退这么大百分比，防取整归零
PUSH_WAIT = 0.08                   # 两次滚动之间停几帧，避免被 Chromium 合并成没动
MAX_PUSH_PER_SCAN = 2              # 每轮扫描最多推几个窗口，避免拖慢 10+ 窗口扫描


def no_steal(on=True):
    """无障碍接口默认“先把那个窗口切到前台再操作”，会打断用户打字。关掉它。关不掉返回 False（那就不推）。"""
    c = _u._AutomationClient.instance()
    try:
        if not hasattr(c.IUIAutomation, "AutoSetFocus"):
            c.IUIAutomation = comtypes.client.CreateObject("{e22ad333-b25f-460c-83d0-0581107395c9}", interface=c.UIAutomationCore.IUIAutomation2)
            c.ViewWalker = c.IUIAutomation.RawViewWalker
        c.IUIAutomation.AutoSetFocus = 0 if on else 1
        return not on or not c.IUIAutomation.AutoSetFocus
    except Exception as e:
        log.warning("关不掉“操作时切到前台”，就不帮 QQ 窗口往下滚了：%s", e)
        return False


class _Input(ctypes.Structure):
    _fields_ = [("size", wt.UINT), ("at", wt.DWORD)]


def user_active(idle_limit=60):
    """你最近是否在操作电脑（默认 1 分钟内动过鼠标或键盘）。"""
    i = _Input(ctypes.sizeof(_Input))
    if not user32.GetLastInputInfo(ctypes.byref(i)):
        return False
    return ((ctypes.windll.kernel32.GetTickCount() - i.at) & 0xFFFFFFFF) <= idle_limit * 1000


def in_use(hwnd):
    """你正在用这个窗口，或者鼠标停在它上面。一分钟没碰鼠标键盘就算人走开了。"""
    if not user_active():
        return False
    if user32.GetForegroundWindow() == hwnd:
        return True
    p = wt.POINT()
    user32.GetCursorPos(ctypes.byref(p))
    return user32.GetAncestor(user32.WindowFromPoint(p), 2) == hwnd


def _modifier_down():
    """用户当前是否按着 Ctrl / Alt / Shift（按着 Ctrl 时发滚轮会变成缩放，必须跳过）。"""
    return any(user32.GetAsyncKeyState(vk) & 0x8000 for vk in _MODIFIER_VKS)


def _root_at(x, y):
    hit = user32.WindowFromPoint(wt.POINT(x, y))
    return user32.GetAncestor(hit, 2) if hit else 0


def _safe_wheel_point(hwnd, rect, root_at=_root_at):
    """在聊天列表矩形内寻找一个真正裸露、未被任何窗口（如看图窗口）遮挡的屏幕坐标。
    Chromium 收到 WM_MOUSEWHEEL 时会按坐标调用 WindowFromPoint 并把滚轮转发给顶层遮挡窗口（ui::RerouteMouseWheel），
    若不校验坐标归属，就会把滚轮误发给盖在上面的图片查看器导致图片莫名缩放。"""
    if not hwnd or rect is None:
        return None
    w, h = int(rect.right - rect.left), int(rect.bottom - rect.top)
    if w <= 8 or h <= 8:
        return None
    pts = (
        (int(rect.left + w // 2), int(rect.top + h // 2)),
        (int(rect.left + w // 2), int(rect.top + h * 3 // 4)),
        (int(rect.left + w // 2), int(rect.top + h // 4)),
        (int(rect.left + w // 4), int(rect.top + h // 2)),
        (int(rect.left + w * 3 // 4), int(rect.top + h // 2)),
    )
    for px, py in pts:
        if -32768 <= px <= 32767 and -32768 <= py <= 32767 and root_at(px, py) == hwnd:
            return px, py
    return None


def _wheel_down(hwnd, rect, notches=OVERSHOOT_NOTCHES):
    """往 QQ 渲染子窗口后台投递向下滚轮消息（仅在未按修饰键且窗口有裸露点时发送，绝不转发到遮挡窗口）。"""
    if _modifier_down():
        return False
    pt = _safe_wheel_point(hwnd, rect)
    if not pt:
        return False
    cx, cy = pt
    target = user32.FindWindowExW(hwnd, 0, "Chrome_RenderWidgetHostHWND", None) or hwnd
    wparam = ((-WHEEL_DELTA * notches) & 0xFFFF) << 16
    lparam = ((cy & 0xFFFF) << 16) | (cx & 0xFFFF)
    return bool(user32.PostMessageW(target, WM_MOUSEWHEEL, wparam, lparam))


class Pane:
    """一个窗口的消息列表。"""

    def __init__(self, scroll, box, last, hwnd=None):
        self.pat, self.box, self.last, self.hwnd = scroll.GetPattern(auto.PatternId.ScrollPattern), box, last, hwnd

    def ok(self):
        return bool(self.pat and self.pat.VerticallyScrollable)

    def where(self):
        """(滚到百分之几, 最后一条消息的底边比窗口底边低多少像素)"""
        return self.pat.VerticalScrollPercent, self.last.BoundingRectangle.bottom - self.box.BoundingRectangle.bottom

    def _overshoot(self, sleep):
        """拉到 100% 后再向下拉过头：无障碍向下翻页 + 仅当窗口未被遮挡时补发后台滚轮。"""
        try:
            self.pat.Scroll(auto.ScrollAmount.NoAmount, auto.ScrollAmount.LargeIncrement, waitTime=0)
        except Exception:
            pass
        if not self.hwnd:
            return
        try:
            rect = self.box.BoundingRectangle
        except Exception:
            return
        if _wheel_down(self.hwnd, rect, OVERSHOOT_NOTCHES):
            sleep(PUSH_WAIT)
            _wheel_down(self.hwnd, rect, OVERSHOOT_NOTCHES)
        else:
            # 窗口被其他窗口（如看图软件）遮挡或藏在屏外：绝不发 WM_MOUSEWHEEL，改用纯无障碍接口补推一次
            sleep(PUSH_WAIT)
            try:
                self.pat.Scroll(auto.ScrollAmount.NoAmount, auto.ScrollAmount.LargeIncrement, waitTime=0)
            except Exception:
                pass

    def push(self, off, sleep=time.sleep):
        if not off:         # 已经在最底部：先往上拉一些，等几帧拉回 100%，再往下拉过头
            h = max(1, self.box.BoundingRectangle.height())
            step = max(MIN_PUSH_PCT, self.pat.VerticalViewSize * PUSH_PX / h)
            self.pat.SetScrollPercent(-1, max(0.0, 100.0 - step), waitTime=0)
            sleep(PUSH_WAIT)
            self.pat.SetScrollPercent(-1, 100.0, waitTime=0)
            sleep(PUSH_WAIT)
            self._overshoot(sleep)
            return
        # 离开最底部：拉到 100%（虚拟列表动态拉长则补拉），到底后再往下拉过头触发刷新
        self.pat.SetScrollPercent(-1, 100.0, waitTime=0)
        for _ in range(2):
            sleep(PUSH_WAIT)
            try:
                pct, gap = self.where()
            except Exception:
                break
            if pct >= 99.99 and gap <= 8:
                break
            self.pat.SetScrollPercent(-1, 100.0, waitTime=0)
        self._overshoot(sleep)


class Keeper:
    def __init__(self, settings, in_use=in_use, clock=time.time, user_active=user_active):
        self.settings, self.in_use, self.clock, self.user_active = settings, in_use, clock, user_active
        self.can = False           # no_steal 成功了才干活
        self.st = {}               # hwnd → 这个窗口的情况
        self.saved = 0             # 一共补出来几条
        self._scan_budget = None   # 每轮扫描剩余推送名额（None 表示不限）

    def begin_scan(self):
        self._scan_budget = MAX_PUSH_PER_SCAN

    def forget(self, alive):
        for h in [h for h in self.st if h not in alive]:
            del self.st[h]

    def look(self, hwnd, name, ids, sent, pane):
        """每轮读完一个窗口叫一下。ids：现在能看到的消息编号；sent(id)：什么时候发的；pane()：消息列表。"""
        now = self.clock()
        s = self.st.get(hwnd)
        if s is None or s["name"] != name:
            s = self.st[hwnd] = {"name": name, "last": ids[-1], "seen": set(ids), "new_at": now, "off": 0, "mine": False, "push_at": 0, "n": 0, "was": ""}
        if ids[-1] != s["last"]:
            # 推完马上出来一批早就发了的：说明刚才真的定住了
            late = [i for i in ids if i not in s["seen"] and 0 < (sent(i) or 0) < s["push_at"] - 5] if now - s["push_at"] < 10 else []
            if late:
                self.saved += len(late)
                log.info("「%s」定住了，推了一下补出 %d 条，最早的晚了 %d 秒（推之前：%s）", name, len(late), s["push_at"] - min(map(sent, late)), s["was"])
            s.update(last=ids[-1], new_at=now, n=0)
        s["seen"] = set(ids) | {i for i in s["seen"] if now - (sent(i) or 0) < 600}
        if not self.can or self.settings.get("keep_bottom") is False:
            return
        using = self.in_use(hwnd)
        p = pane()
        if not p or not p.ok():
            return
        pct, gap = p.where()
        off = pct < 99.99 or gap > 8
        if using:
            s["mine"], s["off"] = off, now if off else 0          # 你正在看或往上翻的窗口不动，离开后等满 10 分钟再拉回
            return
        if off:
            s["off"] = s["off"] or now
        else:
            s["off"], s["mine"] = 0, False
        interval = ACTIVE if (self.user_active() or s["mine"]) else QUIET
        base = max(s["new_at"], s["push_at"], s["off"] if s["mine"] else 0)
        if now - base >= interval:
            if self._scan_budget is not None:
                if self._scan_budget <= 0:
                    return
                self._scan_budget -= 1
            s.update(push_at=now, was=f"{pct:.3f}%，差 {gap} 像素")
            p.push(off)
