"""系统托盘图标（任务栏右下角）。

- 左键单击 / 双击：打开扣扣米提示词收集器的网页
- 右键：菜单（打开页面 / 暂停或继续采集 / 退出）。退出放在子菜单里，要再点一次「确认退出」，免得点错
- 资源管理器重启后（任务栏重建）自动把图标加回去

只用 Windows 自带的接口（ctypes），不需要额外安装东西。图标文件是 app\\icon.ico，用 make_icon.py 生成。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import os
import tempfile
import threading

try:
    from PIL import Image, ImageDraw
except Exception:
    Image = ImageDraw = None

log = logging.getLogger("tray")

user32 = ctypes.WinDLL("user32", use_last_error=True)
shell32 = ctypes.WinDLL("shell32", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

LRESULT = ctypes.c_ssize_t
WNDPROC = ctypes.WINFUNCTYPE(LRESULT, wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM)

WM_DESTROY, WM_CLOSE, WM_NULL, WM_TIMER = 0x0002, 0x0010, 0x0000, 0x0113
WM_LBUTTONUP, WM_LBUTTONDBLCLK, WM_RBUTTONUP, WM_CONTEXTMENU = 0x0202, 0x0203, 0x0205, 0x007B
WM_TRAY = 0x8000 + 77          # 托盘图标发回来的消息
TIMER_STATUS = 1
NIM_ADD, NIM_MODIFY, NIM_DELETE = 0, 1, 2
NIF_MESSAGE, NIF_ICON, NIF_TIP = 1, 2, 4
SM_CXICON, SM_CYICON = 11, 12
IMAGE_ICON, LR_LOADFROMFILE = 1, 0x0010
SM_CXSMICON, SM_CYSMICON = 49, 50
MF_STRING, MF_POPUP, MF_SEPARATOR, MF_CHECKED = 0x0000, 0x0010, 0x0800, 0x0008
TPM_RIGHTBUTTON, TPM_RETURNCMD, TPM_NONOTIFY = 0x0002, 0x0100, 0x0080
CMD_OPEN, CMD_PAUSE, CMD_QUIT, CMD_HIDE, CMD_QQ, CMD_AUTOSTART = 1, 2, 3, 4, 5, 6


class WNDCLASSW(ctypes.Structure):
    _fields_ = [("style", wt.UINT), ("lpfnWndProc", WNDPROC), ("cbClsExtra", ctypes.c_int), ("cbWndExtra", ctypes.c_int),
                ("hInstance", wt.HINSTANCE), ("hIcon", wt.HICON), ("hCursor", wt.HANDLE), ("hbrBackground", wt.HBRUSH),
                ("lpszMenuName", wt.LPCWSTR), ("lpszClassName", wt.LPCWSTR)]


class NOTIFYICONDATAW(ctypes.Structure):
    _fields_ = [("cbSize", wt.DWORD), ("hWnd", wt.HWND), ("uID", wt.UINT), ("uFlags", wt.UINT),
                ("uCallbackMessage", wt.UINT), ("hIcon", wt.HICON), ("szTip", wt.WCHAR * 128),
                ("dwState", wt.DWORD), ("dwStateMask", wt.DWORD), ("szInfo", wt.WCHAR * 256), ("uVersion", wt.UINT),
                ("szInfoTitle", wt.WCHAR * 64), ("dwInfoFlags", wt.DWORD), ("guidItem", ctypes.c_byte * 16),
                ("hBalloonIcon", wt.HICON)]


user32.DefWindowProcW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.DefWindowProcW.restype = LRESULT
user32.CreateWindowExW.argtypes = [wt.DWORD, wt.LPCWSTR, wt.LPCWSTR, wt.DWORD, ctypes.c_int, ctypes.c_int, ctypes.c_int,
                                   ctypes.c_int, wt.HWND, wt.HMENU, wt.HINSTANCE, wt.LPVOID]
user32.CreateWindowExW.restype = wt.HWND
user32.RegisterClassW.argtypes = [ctypes.POINTER(WNDCLASSW)]
user32.PostMessageW.argtypes = [wt.HWND, wt.UINT, wt.WPARAM, wt.LPARAM]
user32.DestroyWindow.argtypes = [wt.HWND]
user32.LoadImageW.argtypes = [wt.HINSTANCE, wt.LPCWSTR, wt.UINT, ctypes.c_int, ctypes.c_int, wt.UINT]
user32.LoadImageW.restype = wt.HANDLE
user32.DestroyIcon.argtypes = [wt.HICON]
user32.CreatePopupMenu.restype = wt.HMENU
user32.AppendMenuW.argtypes = [wt.HMENU, wt.UINT, ctypes.c_size_t, wt.LPCWSTR]
user32.SetMenuDefaultItem.argtypes = [wt.HMENU, wt.UINT, wt.UINT]
user32.TrackPopupMenu.argtypes = [wt.HMENU, wt.UINT, ctypes.c_int, ctypes.c_int, ctypes.c_int, wt.HWND, wt.LPVOID]
user32.TrackPopupMenu.restype = ctypes.c_int
user32.DestroyMenu.argtypes = [wt.HMENU]
user32.SetForegroundWindow.argtypes = [wt.HWND]
user32.GetCursorPos.argtypes = [ctypes.POINTER(wt.POINT)]
user32.RegisterWindowMessageW.argtypes = [wt.LPCWSTR]
user32.RegisterWindowMessageW.restype = wt.UINT
user32.SetTimer.argtypes = [wt.HWND, ctypes.c_size_t, wt.UINT, ctypes.c_void_p]
user32.SetTimer.restype = ctypes.c_size_t
user32.KillTimer.argtypes = [wt.HWND, ctypes.c_size_t]
user32.KillTimer.restype = wt.BOOL
shell32.Shell_NotifyIconW.argtypes = [wt.DWORD, ctypes.POINTER(NOTIFYICONDATAW)]
shell32.Shell_NotifyIconW.restype = wt.BOOL
kernel32.GetModuleHandleW.argtypes = [wt.LPCWSTR]
kernel32.GetModuleHandleW.restype = wt.HMODULE


class Tray:
    CLASS_NAME = "PromptCatcherTray"

    def __init__(self, icon_path, tip, on_open, on_quit, is_paused=None, on_toggle_pause=None,
                 hidden_count=None, on_toggle_hide=None, qq_state=None, on_open_qq=None,
                 is_autostart=None, on_toggle_autostart=None, tray_warn=None):
        self.icon_path, self.tip = icon_path, tip
        self.on_open, self.on_quit = on_open, on_quit
        self.is_paused, self.on_toggle_pause = is_paused, on_toggle_pause
        self.hidden_count, self.on_toggle_hide = hidden_count, on_toggle_hide
        self.qq_state, self.on_open_qq = qq_state, on_open_qq
        self.is_autostart, self.on_toggle_autostart = is_autostart, on_toggle_autostart
        self.tray_warn = tray_warn
        self.hwnd = None
        self.hicon = None
        self.hicon_warn = None
        self._warn = False
        self.added = False
        self._proc = WNDPROC(self._wndproc)      # 留一个引用，不然回调会被回收
        self._taskbar_created = 0
        self._thread = None

    # ---- 对外
    def start(self):
        if not os.path.exists(self.icon_path):
            log.warning("没有托盘图标文件 %s，不显示托盘图标", self.icon_path)
            return
        self._thread = threading.Thread(target=self._run, name="tray", daemon=True)
        self._thread.start()

    def stop(self):
        """退出前调用：马上把图标拿掉（不然会留一个鼠标移上去才消失的残影）。"""
        self._remove()
        if self.hwnd:
            user32.PostMessageW(self.hwnd, WM_CLOSE, 0, 0)

    # ---- 图标
    def _nid(self, flags=0):
        nid = NOTIFYICONDATAW()
        nid.cbSize = ctypes.sizeof(NOTIFYICONDATAW)
        nid.hWnd, nid.uID, nid.uFlags = self.hwnd, 1, flags
        return nid

    def _cur_icon(self):
        return self.hicon_warn if (self._warn and self.hicon_warn) else self.hicon

    def _cur_tip(self):
        return ("扣扣米提示词收集器（当前有标准 QQ，被挡住会停止刷新）" if self._warn else self.tip)[:127]

    def _make_warn_icon(self, cx, cy):
        """在原托盘图标右下角叠一个黄色状态点（用于标准 QQ 提醒）。"""
        if Image is None or ImageDraw is None:
            return None
        tmp = None
        try:
            with Image.open(self.icon_path) as im:
                base = im.convert("RGBA").resize((cx, cy), Image.LANCZOS)
            draw = ImageDraw.Draw(base)
            d = max(7, round(min(cx, cy) * 0.44))
            pad = max(1, round(min(cx, cy) * 0.06))
            x1, y1 = cx - 1, cy - 1
            x0, y0 = max(0, x1 - d), max(0, y1 - d)
            draw.ellipse((max(0, x0 - pad), max(0, y0 - pad), x1, y1), fill=(14, 15, 33, 255))
            draw.ellipse((x0, y0, max(x0, x1 - pad), max(y0, y1 - pad)), fill=(241, 196, 15, 255))
            fd, tmp = tempfile.mkstemp(prefix="tray_warn_", suffix=".ico")
            os.close(fd)
            base.save(tmp, format="ICO", sizes=[(cx, cy)])
            return user32.LoadImageW(None, tmp, IMAGE_ICON, cx, cy, LR_LOADFROMFILE)
        except Exception as e:
            log.info("生成托盘黄灯图标失败：%s", e)
            return None
        finally:
            if tmp:
                try:
                    os.remove(tmp)
                except OSError:
                    pass

    def _want_warn(self):
        if self.tray_warn is not None:
            return bool(self.tray_warn())
        return bool(self.qq_state and self.qq_state() == "std")

    def _add(self):
        self._warn = self._want_warn()
        nid = self._nid(NIF_MESSAGE | NIF_ICON | NIF_TIP)
        nid.uCallbackMessage, nid.hIcon, nid.szTip = WM_TRAY, self._cur_icon(), self._cur_tip()
        self.added = bool(shell32.Shell_NotifyIconW(NIM_ADD, ctypes.byref(nid)))
        if self.added:
            log.info("托盘图标已显示")
        else:      # 任务栏还没准备好（刚开机）：等它发 TaskbarCreated 再加
            log.info("托盘图标暂时加不上，等任务栏准备好")

    def _sync_icon(self):
        if not self.added or not self.hwnd or (self.tray_warn is None and not self.qq_state):
            return
        want = self._want_warn()
        if want == self._warn:
            return
        self._warn = want
        nid = self._nid(NIF_ICON | NIF_TIP)
        nid.hIcon, nid.szTip = self._cur_icon(), self._cur_tip()
        shell32.Shell_NotifyIconW(NIM_MODIFY, ctypes.byref(nid))

    def _remove(self):
        if self.added and self.hwnd:
            shell32.Shell_NotifyIconW(NIM_DELETE, ctypes.byref(self._nid()))
            self.added = False

    # ---- 菜单
    def _menu(self):
        menu, sub = user32.CreatePopupMenu(), user32.CreatePopupMenu()
        user32.AppendMenuW(menu, MF_STRING, CMD_OPEN, "打开扣扣米提示词收集器")
        user32.SetMenuDefaultItem(menu, CMD_OPEN, 0)
        if self.on_toggle_pause:
            paused = bool(self.is_paused and self.is_paused())
            user32.AppendMenuW(menu, MF_STRING | (MF_CHECKED if paused else 0), CMD_PAUSE, "暂停采集")
        st = self.qq_state() if self.qq_state else "ok"
        if self.on_open_qq and st != "ok":
            if st == "off":
                user32.AppendMenuW(menu, MF_STRING, CMD_QQ, "打开 QQ（挡住也刷新）")
            else:                              # 会关掉现在的 QQ：放在子菜单里，要再点一次
                sub2 = user32.CreatePopupMenu()
                user32.AppendMenuW(sub2, MF_STRING, CMD_QQ, "确认：关掉 QQ 并重新打开")
                user32.AppendMenuW(menu, MF_POPUP, sub2, "换成「挡住也刷新」的 QQ")
        if self.on_toggle_hide and st == "ok":
            n = self.hidden_count() if self.hidden_count else 0
            user32.AppendMenuW(menu, MF_STRING, CMD_HIDE, f"把藏着的 {n} 个 QQ 窗口放回来" if n else "把 QQ 窗口藏起来")
        if self.on_toggle_autostart:
            auto_on = bool(self.is_autostart and self.is_autostart())
            user32.AppendMenuW(menu, MF_STRING | (MF_CHECKED if auto_on else 0), CMD_AUTOSTART, "开机自动启动")
        user32.AppendMenuW(menu, MF_SEPARATOR, 0, None)
        user32.AppendMenuW(sub, MF_STRING, CMD_QUIT, "确认退出")
        user32.AppendMenuW(menu, MF_POPUP, sub, "退出")
        pt = wt.POINT()
        user32.GetCursorPos(ctypes.byref(pt))
        user32.SetForegroundWindow(self.hwnd)      # 不这样做，点菜单外面菜单不会消失
        cmd = user32.TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.x, pt.y, 0, self.hwnd, None)
        user32.PostMessageW(self.hwnd, WM_NULL, 0, 0)
        user32.DestroyMenu(menu)
        return cmd

    def _do(self, fn):
        threading.Thread(target=self._safe, args=(fn,), daemon=True).start()   # 不占着消息循环

    @staticmethod
    def _safe(fn):
        try:
            fn()
        except Exception:
            log.exception("托盘操作出错")

    # ---- 窗口过程
    def _wndproc(self, hwnd, msg, wparam, lparam):
        if msg == WM_TRAY:
            ev = lparam & 0xFFFF
            if ev in (WM_LBUTTONUP, WM_LBUTTONDBLCLK):
                self._do(self.on_open)
            elif ev in (WM_RBUTTONUP, WM_CONTEXTMENU):
                cmd = self._menu()
                if cmd == CMD_OPEN:
                    self._do(self.on_open)
                elif cmd == CMD_PAUSE and self.on_toggle_pause:
                    self._do(self.on_toggle_pause)
                elif cmd == CMD_QQ and self.on_open_qq:
                    self._do(self.on_open_qq)
                elif cmd == CMD_HIDE and self.on_toggle_hide:
                    self._do(self.on_toggle_hide)
                elif cmd == CMD_AUTOSTART and self.on_toggle_autostart:
                    self._do(self.on_toggle_autostart)
                elif cmd == CMD_QUIT:
                    self._remove()
                    self._do(self.on_quit)
            return 0
        if msg == WM_TIMER and wparam == TIMER_STATUS:
            self._sync_icon()
            return 0
        if msg == self._taskbar_created and msg:
            self.added = False
            self._add()
            return 0
        if msg == WM_CLOSE:
            user32.KillTimer(hwnd, TIMER_STATUS)
            user32.DestroyWindow(hwnd)
            return 0
        if msg == WM_DESTROY:
            self._remove()
            user32.PostQuitMessage(0)
            return 0
        return user32.DefWindowProcW(hwnd, msg, wparam, lparam)

    def _run(self):
        try:
            try:      # Windows 10 1607 以上才有
                user32.SetThreadDpiAwarenessContext.argtypes = [ctypes.c_void_p]
                user32.SetThreadDpiAwarenessContext.restype = ctypes.c_void_p
                user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))   # 每个显示器各自的缩放
            except Exception:
                pass
            cx, cy = user32.GetSystemMetrics(SM_CXSMICON) or 16, user32.GetSystemMetrics(SM_CYSMICON) or 16
            self.hicon = user32.LoadImageW(None, self.icon_path, IMAGE_ICON, cx, cy, LR_LOADFROMFILE)
            if not self.hicon:
                log.warning("托盘图标读取失败：%s", self.icon_path)
                return
            self.hicon_warn = self._make_warn_icon(cx, cy)   # 在 CreateWindowExW 之前准备图标，避免与 COM/Win32 并发导入死锁
            hinst = kernel32.GetModuleHandleW(None)
            wc = WNDCLASSW()
            wc.lpfnWndProc, wc.hInstance, wc.lpszClassName = self._proc, hinst, self.CLASS_NAME
            user32.RegisterClassW(ctypes.byref(wc))
            self.hwnd = user32.CreateWindowExW(0, self.CLASS_NAME, "扣扣米提示词收集器托盘", 0, 0, 0, 0, 0, None, None, hinst, None)
            if not self.hwnd:
                log.warning("托盘窗口创建失败：%s", ctypes.get_last_error())
                return
            self._taskbar_created = user32.RegisterWindowMessageW("TaskbarCreated")
            self._add()
            user32.SetTimer(self.hwnd, TIMER_STATUS, 2000, None)
            msg = wt.MSG()
            while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
                user32.TranslateMessage(ctypes.byref(msg))
                user32.DispatchMessageW(ctypes.byref(msg))
        except Exception:
            log.exception("托盘线程出错")
        finally:
            if self.hicon:
                user32.DestroyIcon(self.hicon)
            if self.hicon_warn:
                user32.DestroyIcon(self.hicon_warn)
