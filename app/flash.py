"""在某个窗口四周闪一圈亮边框，让人一眼看到是哪个，一两秒后自动消失。

边框是盖在外面的一个空心小窗：点得穿、不抢焦点、不在任务栏上，不改 QQ 自己的窗口，也不会让 QQ 以为被挡住。
"""
import ctypes
import logging
import threading
import time
from ctypes import wintypes as wt

log = logging.getLogger("flash")
_u = ctypes.WinDLL("user32", use_last_error=True)
_g = ctypes.WinDLL("gdi32")
_k = ctypes.WinDLL("kernel32")
_P = ctypes.c_void_p
_WNDPROC = ctypes.WINFUNCTYPE(ctypes.c_ssize_t, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)
_u.DefWindowProcW.restype = ctypes.c_ssize_t
_u.DefWindowProcW.argtypes = (wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)
_u.CreateWindowExW.restype = wt.HWND
_u.CreateWindowExW.argtypes = (wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.HWND, _P, _P, _P)
_u.SetWindowRgn.argtypes = (wt.HWND, _P, wt.BOOL)
_u.SetThreadDpiAwarenessContext.restype = _P
_u.SetThreadDpiAwarenessContext.argtypes = (_P,)
_g.CreateRectRgn.restype = _P
_g.CreateSolidBrush.restype = _P
_g.CombineRgn.argtypes = (_P, _P, _P, ctypes.c_int)
_g.DeleteObject.argtypes = (_P,)
_k.GetModuleHandleW.restype = _P
COLOR = 0x1F8AFF            # 0xBBGGRR：亮橙色，白底黑底上都看得清
EX = 0x80000 | 0x20 | 0x8 | 0x80 | 0x08000000     # 半透明层、点得穿、置顶、不在任务栏、不抢焦点
CLASS = "KouKouMiFlash"


class _WNDCLASS(ctypes.Structure):
    _fields_ = [("style", wt.UINT), ("lpfnWndProc", _WNDPROC), ("cbClsExtra", ctypes.c_int), ("cbWndExtra", ctypes.c_int),
                ("hInstance", _P), ("hIcon", _P), ("hCursor", _P), ("hbrBackground", _P), ("lpszMenuName", wt.LPCWSTR), ("lpszClassName", wt.LPCWSTR)]


_proc = _WNDPROC(lambda h, m, w, l: _u.DefWindowProcW(h, m, w, l))
_lock = threading.Lock()
_ready = False


def _register():
    global _ready
    with _lock:
        if not _ready:
            wc = _WNDCLASS(lpfnWndProc=_proc, hInstance=_k.GetModuleHandleW(None), hbrBackground=_g.CreateSolidBrush(COLOR), lpszClassName=CLASS)
            _u.RegisterClassW(ctypes.byref(wc))
            _ready = True


def _bounds(h):
    r = wt.RECT()
    if ctypes.windll.dwmapi.DwmGetWindowAttribute(wt.HWND(h), 9, ctypes.byref(r), ctypes.sizeof(r)):
        _u.GetWindowRect(wt.HWND(h), ctypes.byref(r))
    return r.left, r.top, r.right - r.left, r.bottom - r.top


def _run(hwnd, times, on, off):
    _u.SetThreadDpiAwarenessContext(_P(-4))
    _register()
    f = _u.CreateWindowExW(EX, CLASS, "", 0x80000000, 0, 0, 10, 10, None, None, _k.GetModuleHandleW(None), None)
    if not f:
        return
    try:
        _u.SetLayeredWindowAttributes(wt.HWND(f), 0, 240, 2)
        t = max(5, round(6 * (_u.GetDpiForWindow(wt.HWND(hwnd)) or 96) / 96))
        for _ in range(times):
            if not _u.IsWindow(wt.HWND(hwnd)) or _u.IsIconic(wt.HWND(hwnd)):
                break
            x, y, w, h = _bounds(hwnd)          # 每闪一次重新对一下位置，拖动了也跟得上
            rgn, hole = _g.CreateRectRgn(0, 0, w + 2 * t, h + 2 * t), _g.CreateRectRgn(t, t, w + t, h + t)
            _g.CombineRgn(rgn, rgn, hole, 4)
            _g.DeleteObject(hole)
            _u.SetWindowRgn(wt.HWND(f), rgn, True)           # 交给系统以后不用自己删
            _u.SetWindowPos(wt.HWND(f), wt.HWND(-1), x - t, y - t, w + 2 * t, h + 2 * t, 0x10 | 0x40)
            _pump(on)
            _u.ShowWindow(wt.HWND(f), 0)
            _pump(off)
    finally:
        _u.DestroyWindow(wt.HWND(f))


def _pump(secs):
    end, m = time.time() + secs, wt.MSG()
    while time.time() < end:
        while _u.PeekMessageW(ctypes.byref(m), None, 0, 0, 1):
            _u.DispatchMessageW(ctypes.byref(m))
        time.sleep(0.02)


def flash(hwnd, times=3, on=0.35, off=0.18, wait=False):
    """wait=True：闪完才返回（藏窗口之前用）。"""
    def go():
        try:
            _run(int(hwnd), times, on, off)
        except Exception:
            log.exception("闪边框时出错")
    t = threading.Thread(target=go, name="flash", daemon=True)
    t.start()
    if wait:
        t.join(3)
