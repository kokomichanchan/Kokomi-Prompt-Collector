"""哪些窗口被别的程序完全挡住了。

QQ 的界面是 Chromium 内核：窗口被完全挡住时它就停止刷新，新消息不放进窗口里，程序读不到；
只要露出一点（实测 4% 就行）就照常刷新。这里按 Chromium 自己判断“被挡住”的规则来算：
只看窗口的位置和前后顺序，不截图，也不看窗口内容。
"""
import ctypes
from ctypes import wintypes as wt

# 用自己的一份 dll 对象，声明参数类型时不影响别的模块
_u = ctypes.WinDLL("user32")
_g = ctypes.WinDLL("gdi32")
_d = ctypes.WinDLL("dwmapi")
_P = ctypes.c_void_p
_ENUMWIN = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
_ENUMMON = ctypes.WINFUNCTYPE(wt.BOOL, _P, _P, ctypes.POINTER(wt.RECT), wt.LPARAM)
_g.CreateRectRgn.restype = _P
_g.CreateRectRgn.argtypes = (ctypes.c_int,) * 4
_g.CombineRgn.argtypes = (_P, _P, _P, ctypes.c_int)
_g.DeleteObject.argtypes = (_P,)
_u.GetWindowRgn.argtypes = (wt.HWND, _P)
_u.SetThreadDpiAwarenessContext.restype = _P
_u.SetThreadDpiAwarenessContext.argtypes = (_P,)
_u.EnumDisplayMonitors.argtypes = (_P, _P, _ENUMMON, wt.LPARAM)
_u.EnumWindows.argtypes = (_ENUMWIN, wt.LPARAM)

RGN_AND, RGN_OR, RGN_DIFF = 1, 2, 4
NULLREGION, COMPLEXREGION = 1, 3
WS_EX_TRANSPARENT, WS_EX_TOOLWINDOW, WS_EX_LAYERED = 0x20, 0x80, 0x80000
DWMWA_EXTENDED_FRAME_BOUNDS, DWMWA_CLOAKED = 9, 14


def _rect(h):
    r = wt.RECT()
    if _d.DwmGetWindowAttribute(wt.HWND(h), DWMWA_EXTENDED_FRAME_BOUNDS, ctypes.byref(r), ctypes.sizeof(r)):
        _u.GetWindowRect(wt.HWND(h), ctypes.byref(r))
    return r.left, r.top, r.right, r.bottom


def _cloaked(h):
    """系统藏起来的窗口：在别的虚拟桌面上、或者后台应用的空壳。"""
    c = wt.DWORD()
    _d.DwmGetWindowAttribute(wt.HWND(h), DWMWA_CLOAKED, ctypes.byref(c), 4)
    return bool(c.value)


def _opaque(h):
    """这个窗口能不能挡住别的：点得穿的、半透明的、异形的、不在任务栏上的浮动小窗（任务栏本身除外）都不算。"""
    ex = _u.GetWindowLongW(wt.HWND(h), -20)
    if ex & WS_EX_TRANSPARENT:
        return False
    if ex & WS_EX_LAYERED:
        key, alpha, flags = wt.DWORD(), ctypes.c_ubyte(), wt.DWORD()
        if not _u.GetLayeredWindowAttributes(wt.HWND(h), ctypes.byref(key), ctypes.byref(alpha), ctypes.byref(flags)):
            return False
        if flags.value & 1 or (flags.value & 2 and alpha.value < 255):
            return False
    if ex & WS_EX_TOOLWINDOW:
        cls = ctypes.create_unicode_buffer(64)
        _u.GetClassNameW(wt.HWND(h), cls, 64)
        if cls.value not in ("Shell_TrayWnd", "Shell_SecondaryTrayWnd"):
            return False
    rgn = _g.CreateRectRgn(0, 0, 0, 0)
    kind = _u.GetWindowRgn(wt.HWND(h), rgn)
    _g.DeleteObject(rgn)
    return kind != COMPLEXREGION and not _cloaked(h)


def fully_covered(hwnds):
    """hwnds 里哪些窗口一点都没露出来（最小化的不算在内，另有判断）。返回 set。"""
    want = {int(h) for h in hwnds if not _u.IsIconic(wt.HWND(int(h)))}
    if not want:
        return set()
    old = _u.SetThreadDpiAwarenessContext(_P(-4))   # 几块屏幕缩放不一样时，坐标也要对得上
    left = _g.CreateRectRgn(0, 0, 0, 0)             # 还没被前面的窗口盖住的屏幕区域
    hidden = {h for h in want if _cloaked(h)}
    todo = want - hidden

    def add_monitor(_m, _dc, r, _l):
        q = _g.CreateRectRgn(r[0].left, r[0].top, r[0].right, r[0].bottom)
        _g.CombineRgn(left, left, q, RGN_OR)
        _g.DeleteObject(q)
        return True

    def each(h, _l):   # 从最前面的窗口往后一个个看
        if not _u.IsWindowVisible(wt.HWND(h)) or _u.IsIconic(wt.HWND(h)):
            return True
        x1, y1, x2, y2 = _rect(h)
        if x2 <= x1 or y2 <= y1:
            return True
        q = _g.CreateRectRgn(x1, y1, x2, y2)
        try:
            if h in todo:
                seen = _g.CreateRectRgn(0, 0, 0, 0)
                if _g.CombineRgn(seen, left, q, RGN_AND) == NULLREGION:
                    hidden.add(h)
                _g.DeleteObject(seen)
                todo.discard(h)
            if todo and _opaque(h):
                _g.CombineRgn(left, left, q, RGN_DIFF)
        finally:
            _g.DeleteObject(q)
        return bool(todo)      # 要看的都看完了就停

    try:
        _u.EnumDisplayMonitors(None, None, _ENUMMON(add_monitor), 0)
        _u.EnumWindows(_ENUMWIN(each), 0)
    finally:
        _g.DeleteObject(left)
        if old:
            _u.SetThreadDpiAwarenessContext(_P(old))
    return hidden
