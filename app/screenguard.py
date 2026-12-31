"""息屏守护：让 QQ 在你离开电脑时也继续刷新消息。

为什么需要它：显示器自动关闭（或锁屏）后，QQNT（Chromium 内核）会把所有窗口当成“看不见”，
暂停渲染新消息，无障碍接口就读不到了。亮屏后每个窗口只会显示最近二三十条，中间的消息就漏了。

做法：开着这个功能时，程序阻止系统自动关显示器；你离开电脑一段时间后，在每块屏幕上盖一层
纯黑、可点穿的遮罩（看起来就是黑屏，OLED 上纯黑等于像素关闭，不会烧屏）。遮罩的不透明度是 254/255，
Chromium 不把这种半透明窗口算作“遮挡”，所以 QQ 会照常渲染新消息。一碰鼠标或键盘，遮罩立刻消失。

用「挡住也刷新」方式打开的 QQ 关屏也照常刷新（2026-12-22 实测真关 2 分钟，73 条一条没漏），不需要遮罩。
所以默认“自动判断”：开着的 QQ 都是这种，就让系统真的关屏，只拦住自动睡眠；有普通方式打开的，才盖遮罩。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import threading
import time

log = logging.getLogger("screenguard")

user32 = ctypes.windll.user32
kernel32 = ctypes.windll.kernel32
gdi32 = ctypes.windll.gdi32

ES_CONTINUOUS = 0x80000000
ES_SYSTEM_REQUIRED = 0x00000001
ES_DISPLAY_REQUIRED = 0x00000002

WS_POPUP = 0x80000000
WS_EX_TOPMOST = 0x00000008
WS_EX_TRANSPARENT = 0x00000020
WS_EX_TOOLWINDOW = 0x00000080
WS_EX_LAYERED = 0x00080000
WS_EX_NOACTIVATE = 0x08000000
LWA_ALPHA = 0x2
SW_HIDE = 0
SW_SHOWNOACTIVATE = 4
HWND_TOPMOST = -1
SWP_NOACTIVATE = 0x0010
SWP_SHOWWINDOW = 0x0040
WM_TIMER = 0x0113
WM_DESTROY = 0x0002
WM_CLOSE = 0x0010
WM_DISPLAYCHANGE = 0x007E
WM_POWERBROADCAST = 0x0218
PBT_POWERSETTINGCHANGE = 0x8013
BLACK_BRUSH = 4

LRESULT = ctypes.c_ssize_t
WNDPROC = ctypes.WINFUNCTYPE(LRESULT, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)
MONITORENUMPROC = ctypes.WINFUNCTYPE(wt.BOOL, wt.HMONITOR, wt.HDC, ctypes.POINTER(wt.RECT), wt.LPARAM)

user32.DefWindowProcW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.DefWindowProcW.restype = LRESULT
user32.CreateWindowExW.argtypes = [wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ctypes.c_int, ctypes.c_int,
                                   ctypes.c_int, ctypes.c_int, wt.HWND, wt.HMENU, wt.HINSTANCE, wt.LPVOID]
user32.CreateWindowExW.restype = wt.HWND
user32.SetWindowPos.argtypes = [wt.HWND, wt.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.UINT]
user32.SetLayeredWindowAttributes.argtypes = [wt.HWND, wt.COLORREF, wt.BYTE, wt.DWORD]
user32.ShowWindow.argtypes = [wt.HWND, ctypes.c_int]
user32.DestroyWindow.argtypes = [wt.HWND]
user32.PostMessageW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.SetTimer.argtypes = [wt.HWND, ctypes.c_size_t, wt.UINT, wt.LPVOID]
kernel32.SetThreadExecutionState.argtypes = [wt.DWORD]
kernel32.SetThreadExecutionState.restype = wt.DWORD
user32.RegisterPowerSettingNotification.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.DWORD]
user32.RegisterPowerSettingNotification.restype = wt.HANDLE


def mode_of(v):
    """设置里的息屏守护：auto 自动判断 / black 总是盖黑屏 / off 关闭。以前存的是开关：开着的变成自动判断。"""
    return v if v in ("auto", "black", "off") else "off" if v is False else "auto"


class WNDCLASSW(ctypes.Structure):
    _fields_ = [("style", wt.UINT), ("lpfnWndProc", WNDPROC), ("cbClsExtra", ctypes.c_int),
                ("cbWndExtra", ctypes.c_int), ("hInstance", wt.HINSTANCE), ("hIcon", wt.HICON),
                ("hCursor", wt.HANDLE), ("hbrBackground", wt.HBRUSH), ("lpszMenuName", wt.LPCWSTR),
                ("lpszClassName", wt.LPCWSTR)]


class LASTINPUTINFO(ctypes.Structure):
    _fields_ = [("cbSize", wt.UINT), ("dwTime", wt.DWORD)]


def idle_seconds():
    li = LASTINPUTINFO()
    li.cbSize = ctypes.sizeof(li)
    if not user32.GetLastInputInfo(ctypes.byref(li)):
        return 0.0
    return ((kernel32.GetTickCount() - li.dwTime) & 0xFFFFFFFF) / 1000.0


class _GUID(ctypes.Structure):
    _fields_ = [("b", ctypes.c_ubyte * 16)]


def _guid(text):
    import uuid
    g = _GUID()
    ctypes.memmove(g.b, uuid.UUID(text).bytes_le, 16)
    return g


_SUB_VIDEO = _guid("7516b95f-f776-4464-8c53-06167f40cc99")
_VIDEOIDLE = _guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e")
_DISPLAY_STATE = _guid("6fe69556-704a-47a0-8f24-c28d936fda47")


class _SYSTEM_POWER_STATUS(ctypes.Structure):
    _fields_ = [("ACLineStatus", ctypes.c_ubyte), ("BatteryFlag", ctypes.c_ubyte), ("BatteryLifePercent", ctypes.c_ubyte),
                ("SystemStatusFlag", ctypes.c_ubyte), ("BatteryLifeTime", wt.DWORD), ("BatteryFullLifeTime", wt.DWORD)]


def display_timeout():
    """系统“多久后关闭显示器”的设置（秒），0 表示从不关闭；读不到时返回 None。"""
    try:
        pp = ctypes.windll.powrprof
        scheme = ctypes.POINTER(_GUID)()
        if pp.PowerGetActiveScheme(None, ctypes.byref(scheme)) != 0:
            return None
        sps = _SYSTEM_POWER_STATUS()
        kernel32.GetSystemPowerStatus(ctypes.byref(sps))
        read = pp.PowerReadDCValueIndex if sps.ACLineStatus == 0 else pp.PowerReadACValueIndex
        v = wt.DWORD()
        rc = read(None, scheme, ctypes.byref(_SUB_VIDEO), ctypes.byref(_VIDEOIDLE), ctypes.byref(v))
        kernel32.LocalFree(scheme)
        return int(v.value) if rc == 0 else None
    except Exception:
        return None


def others_keep_display_on():
    """有别的程序（比如正在播放的视频）要求屏幕常亮时返回 True——这时系统本来也不会熄屏。"""
    try:
        st = wt.ULONG()
        if ctypes.windll.powrprof.CallNtPowerInformation(16, None, 0, ctypes.byref(st), ctypes.sizeof(st)) == 0:
            return bool(st.value & ES_DISPLAY_REQUIRED)
    except Exception:
        pass
    return False


def monitor_rects():
    rects = []

    def cb(hmon, hdc, prc, lp):
        r = prc.contents
        rects.append((r.left, r.top, r.right - r.left, r.bottom - r.top))
        return True

    user32.EnumDisplayMonitors(None, None, MONITORENUMPROC(cb), 0)
    return rects


class ScreenGuard:
    """在独立线程里运行（窗口必须由创建它的线程处理消息）。"""

    CLASS_NAME = "PromptCatcherScreenGuard"

    def __init__(self, settings, need_black=lambda: True):
        self.settings = settings
        self.need_black = need_black     # 自动判断时问一下：现在开着的 QQ 关屏会不会停
        self.hold = ""                   # 你离开以后在做什么：black 盖着黑屏 / real 让屏幕真的关 / 空 = 没接手
        self._off_at = 0
        self.thread = None
        self.thread_id = None
        self.hwnds = []          # 每块屏幕一个遮罩
        self.ctrl = None         # 隐藏的控制窗口：挂定时器、收显示器变化通知
        self.shown = False
        self.stop_flag = False
        self.status = {"enabled": False, "active": False, "since": 0, "error": "", "display_timeout": None, "display_off": False}
        self._timeout = None
        self._timeout_checked = 0
        self._wndproc = WNDPROC(self._proc)  # 保持引用，防止被回收

    # ---------------- 对外
    def start(self):
        if self.thread and self.thread.is_alive():
            return
        self.stop_flag = False
        self.thread = threading.Thread(target=self._run, name="screenguard", daemon=True)
        self.thread.start()

    def stop(self):
        self.stop_flag = True
        if self.ctrl:
            user32.PostMessageW(self.ctrl, WM_CLOSE, 0, 0)

    # ---------------- 内部
    def _proc(self, hwnd, msg, wparam, lparam):
        if msg == WM_TIMER:
            self._tick()
            return 0
        if msg == WM_DISPLAYCHANGE:
            if hwnd == self.ctrl:
                self._layout()
            return 0
        if msg == WM_POWERBROADCAST and wparam == PBT_POWERSETTINGCHANGE and hwnd == self.ctrl and lparam:
            self._display(ctypes.c_ubyte.from_address(lparam + 20).value)      # 0 关 / 1 开 / 2 变暗
            return 1
        if msg == WM_CLOSE:
            user32.DestroyWindow(hwnd)
            return 0
        if msg == WM_DESTROY:
            if hwnd in self.hwnds:
                self.hwnds.remove(hwnd)
            if hwnd == self.ctrl:
                self.ctrl = None
                user32.PostQuitMessage(0)
            return 0
        return user32.DefWindowProcW(hwnd, msg, wparam, lparam)

    def _make_windows(self):
        hinst = kernel32.GetModuleHandleW(None)
        wc = WNDCLASSW()
        wc.lpfnWndProc = self._wndproc
        wc.hInstance = hinst
        wc.hbrBackground = gdi32.GetStockObject(BLACK_BRUSH)
        wc.hCursor = user32.LoadCursorW(None, ctypes.c_void_p(32512))
        wc.lpszClassName = self.CLASS_NAME
        user32.RegisterClassW(ctypes.byref(wc))
        if not self.ctrl:
            self.ctrl = user32.CreateWindowExW(WS_EX_TOOLWINDOW, self.CLASS_NAME, "息屏守护控制", WS_POPUP,
                                               0, 0, 0, 0, None, None, hinst, None)
        ex = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        for (x, y, w, h) in monitor_rects():
            hwnd = user32.CreateWindowExW(ex, self.CLASS_NAME, "息屏守护", WS_POPUP, x, y, w, h, None, None, hinst, None)
            if hwnd:
                # 254 而不是 255：Chromium 不把不完全不透明的分层窗口当成遮挡，QQ 才会继续渲染
                user32.SetLayeredWindowAttributes(hwnd, 0, 254, LWA_ALPHA)
                self.hwnds.append(hwnd)

    def _layout(self):
        rects = monitor_rects()
        if len(rects) != len(self.hwnds):  # 显示器数量变了：重建
            was = self.shown
            self._hide()
            for h in list(self.hwnds):
                user32.DestroyWindow(h)
            self.hwnds = []
            self._make_windows()
            if was:
                self._show()
            return
        for h, (x, y, w, hh) in zip(self.hwnds, rects):
            user32.SetWindowPos(h, HWND_TOPMOST, x, y, w, hh, SWP_NOACTIVATE)

    def _show(self):
        self._layout_positions()
        for h in self.hwnds:
            user32.ShowWindow(h, SW_SHOWNOACTIVATE)
        self.shown = True
        self.status["active"] = True
        self.status["since"] = time.time()
        log.info("你离开了电脑，已开启黑屏遮罩，QQ 继续刷新")

    def _layout_positions(self):
        for h, (x, y, w, hh) in zip(self.hwnds, monitor_rects()):
            user32.SetWindowPos(h, HWND_TOPMOST, x, y, w, hh, SWP_NOACTIVATE | SWP_SHOWWINDOW)

    def _display(self, state):
        off = state == 0
        if off != self.status["display_off"]:
            self.status["display_off"] = off
            if off:
                self._off_at = time.time()
                log.info("显示器关了")
            else:
                log.info("显示器亮了，一共关了 %d 秒", time.time() - self._off_at)

    def _hide(self, why="检测到操作"):
        for h in self.hwnds:
            user32.ShowWindow(h, SW_HIDE)
        if self.shown:
            log.info("%s，已撤下黑屏遮罩", why)
        self.shown = False
        self.status["active"] = False

    def _release(self):
        self.hold = ""
        kernel32.SetThreadExecutionState(ES_CONTINUOUS)  # 交还给系统电源设置

    def _want(self):
        """该怎么做：black 盖黑屏 / real 让屏幕真的关 / off 不管"""
        mode = mode_of(self.settings.get("screen_guard")) if not self.stop_flag else "off"
        return mode if mode != "auto" else "black" if self.need_black() else "real"

    def _take(self, want):
        """接手。两种都不让电脑自动睡眠；盖黑屏的还要拦住系统关屏。"""
        kernel32.SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | (ES_DISPLAY_REQUIRED if want == "black" else 0))
        if want == self.hold:
            return
        self.hold = want
        if want == "black":
            self._show()
        else:
            if self.shown:
                self._hide("现在的 QQ 关屏也能收消息")
            log.info("你离开了电脑，让屏幕照常关，QQ 继续刷新")

    def _tick(self):
        want = self._want()
        self.status["enabled"] = want != "off"
        now = time.time()
        if now - self._timeout_checked > 60:
            self._timeout_checked = now
            self._timeout = display_timeout()
            self.status["display_timeout"] = self._timeout
        if want == "off":
            if self.hold:
                self._hide("息屏守护关掉了")
                self._release()
            return
        idle = idle_seconds()
        if self.hold:
            if idle < 1.0:  # 有人动了鼠标/键盘：撤掉遮罩，熄屏交还给系统
                self._hide()
                self._release()
            else:
                self._take(want)
                if self.shown and int(now) % 10 == 0:  # 偶尔有别的置顶窗口冒出来，重新压到最上层
                    for h in self.hwnds:
                        user32.SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, 0x0001 | 0x0002 | SWP_NOACTIVATE)
            return
        t = self._timeout if self._timeout is not None else 60
        if t == 0:
            return  # 系统设置为从不关屏：QQ 一直会刷新，不需要遮罩
        # 在系统即将关屏前几秒接手
        threshold = max(10.0, t - 5.0)
        if idle >= threshold and not others_keep_display_on():
            self._take(want)

    def _run(self):
        try:
            self.thread_id = kernel32.GetCurrentThreadId()
            self._make_windows()
            if not self.ctrl or not self.hwnds:
                self.status["error"] = "创建遮罩窗口失败"
                return
            user32.SetTimer(self.ctrl, 1, 150, None)  # 每 0.15 秒检查一次有没有操作
            user32.RegisterPowerSettingNotification(self.ctrl, ctypes.byref(_DISPLAY_STATE), 0)   # 屏幕关了、亮了告诉我
            msg = wt.MSG()
            while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
                user32.TranslateMessage(ctypes.byref(msg))
                user32.DispatchMessageW(ctypes.byref(msg))
        except Exception as e:
            log.exception("息屏守护出错")
            self.status["error"] = str(e)
        finally:
            for h in list(self.hwnds):
                user32.ShowWindow(h, SW_HIDE)
                user32.DestroyWindow(h)
            self._release()
            self.status["active"] = False
