"""把 QQ 群窗口藏到屏幕外面，看不见但照常能读；需要时原样放回来。

最小化的窗口 QQ 会停止刷新，藏到屏幕外就不会（QQ 要用「挡住也刷新」的参数启动，2026-12-22 实测）。
怕窗口找不回来，所以：
- 藏之前先把每个窗口原来的位置写进 data/藏起来的窗口.json；
- 正常退出程序时自动全部放回来；
- 藏着的时候另有一个看门的小进程（python hidewin.py --guard）盯着收集器：收集器崩溃、被任务管理器结束，它就照着
  上面那个文件把窗口放回来；都放回来了它就自己退出。它也没了的话，下次打开收集器时放回来；
- 在任务栏、QQ 主面板里点开某个藏着的窗口时，它自己回到屏幕上；
- 原来的屏幕拔掉了，就放到主屏幕上。
"""
import ctypes
import hashlib
import json
import logging
import os
import subprocess
import sys
import threading
import time
from ctypes import wintypes as wt

log = logging.getLogger("hidewin")
_u = ctypes.WinDLL("user32", use_last_error=True)
_P = ctypes.c_void_p
_u.SetThreadDpiAwarenessContext.restype = _P
_u.SetThreadDpiAwarenessContext.argtypes = (_P,)
_u.MonitorFromWindow.restype = _P
_u.MonitorFromRect.restype = _P
_u.GetForegroundWindow.restype = _P
_u.GetShellWindow.restype = _P
_k = ctypes.WinDLL("kernel32", use_last_error=True)
for _f in ("OpenProcess", "CreateMutexW", "OpenMutexW"):
    getattr(_k, _f).restype = _P
_k.CreateMutexW.argtypes = (_P, wt.BOOL, wt.LPCWSTR)
_k.OpenMutexW.argtypes = (wt.DWORD, wt.BOOL, wt.LPCWSTR)
_k.WaitForSingleObject.argtypes = (_P, wt.DWORD)
_k.CloseHandle.argtypes = (_P,)
SYNCHRONIZE = 0x100000
SWP = 0x4 | 0x10          # 不改前后顺序、不抢焦点
FAR = 3000                # 离屏幕最右边多远


class _dpi:
    """几块屏幕缩放不一样时，坐标都按真实像素算。"""
    def __enter__(self):
        self.old = _u.SetThreadDpiAwarenessContext(_P(-4))

    def __exit__(self, *a):
        if self.old:
            _u.SetThreadDpiAwarenessContext(_P(self.old))


def _rect(h):
    r = wt.RECT()
    _u.GetWindowRect(wt.HWND(h), ctypes.byref(r))
    return [r.left, r.top, r.right - r.left, r.bottom - r.top]


def _move(h, r):
    _u.SetWindowPos(wt.HWND(h), None, *(int(x) for x in r), SWP)


def on_screen(h):
    """窗口有没有哪怕一点在某块屏幕上。"""
    with _dpi():
        return bool(_u.MonitorFromWindow(wt.HWND(h), 0))


def _place(h, r):
    """放到 r；那块屏幕已经不在了就放到主屏幕左上角附近。跨缩放不同的屏幕时第一次可能大小不准，再放一次。"""
    box = wt.RECT(int(r[0]), int(r[1]), int(r[0] + r[2]), int(r[1] + r[3]))
    if not _u.MonitorFromRect(ctypes.byref(box), 0):
        r = [80, 80, min(r[2], _u.GetSystemMetrics(0) - 160), min(r[3], _u.GetSystemMetrics(1) - 160)]
    for _ in range(3):
        _move(h, r)
        if _rect(h) == [int(x) for x in r]:
            break
        time.sleep(0.15)


def _retry(fn):
    """收集器和看门进程偶尔同时读写记录文件，会被系统挡一下：稍等再试。"""
    for i in range(15):
        try:
            return fn()
        except PermissionError:
            if i == 14:
                raise
            time.sleep(0.1)


class Hider:
    def __init__(self, data_dir):
        import paths
        self.data_dir = os.path.abspath(data_dir)
        self.path = paths.hidewin_file(self.data_dir)
        self.lock = threading.RLock()
        self.items = {}          # hwnd -> {rect, max, title}
        self.on_back = None      # 回调(hwnd)：用户点开了藏着的窗口，它回来了
        self._fg = None          # 刚藏起来那一刻的前台窗口：它不变就不算“用户点开了”
        try:
            def read():
                with open(self.path, encoding="utf-8") as f:
                    return json.load(f)
            self.items = {int(k): v for k, v in _retry(read).items()}
        except FileNotFoundError:
            pass
        except Exception:
            log.exception("读不了藏起来的窗口的记录")
        self.tidy()
        if self.items:           # 上次没来得及放回来（收集器和看门进程都意外没了）
            log.info("上次有 %d 个窗口还藏着，放回来", len(self.items))
            try:                 # 看门进程可能也正在放，放到同一个位置，不碍事
                self.show()
            except Exception:
                log.exception("放回上次藏着的窗口时出错")

    def _save(self):
        try:
            if self.items:
                os.makedirs(os.path.dirname(self.path), exist_ok=True)
                tmp = self.path + ".tmp"
                with open(tmp, "w", encoding="utf-8") as f:
                    json.dump(self.items, f, ensure_ascii=False)
                _retry(lambda: os.replace(tmp, self.path))
            else:
                try:
                    _retry(lambda: os.remove(self.path))
                except FileNotFoundError:      # 本来就没有，或者看门进程 / 收集器已经先清掉了
                    pass
        except OSError:
            log.exception("保存藏起来的窗口的位置失败")
            raise

    def tidy(self):
        """已经关掉的、已经自己回到屏幕上的（拖回来的、换了显示器被系统挪回来的），不再算藏着。"""
        with self.lock:
            gone = [h for h in self.items if not _u.IsWindow(wt.HWND(h)) or (not _u.IsIconic(wt.HWND(h)) and on_screen(h))]
            for h in gone:
                del self.items[h]
            if gone:
                self._save()

    def hide(self, wins):
        """wins: [(hwnd, 名字)]。返回藏了几个。先写好记录再动窗口。"""
        with self.lock, _dpi():
            todo = []
            for h, name in wins:
                H = wt.HWND(h)
                if h in self.items or not _u.IsWindow(H):
                    continue
                big = bool(_u.IsZoomed(H))
                if _u.IsIconic(H) or big:      # 最小化、最大化的先变回普通大小（不抢焦点）
                    _u.ShowWindow(H, 4)
                r = _rect(h)
                if on_screen(h):
                    todo.append(h)
                    self.items[h] = {"rect": r, "max": big, "title": name}
            if not todo:
                return 0
            self._save()
            self.guard()          # 先有人看着，再动窗口
            if _u.GetForegroundWindow() in todo:      # 要藏的正好是当前窗口：把焦点交给桌面，不然再点它任务栏图标会变成最小化
                _u.SetForegroundWindow(_P(_u.GetShellWindow()))
            self._fg = _u.GetForegroundWindow()
            off = _u.GetSystemMetrics(78) + FAR    # 所有屏幕加起来的宽度
            for h in todo:
                r = self.items[h]["rect"]
                _move(h, [r[0] + off, *r[1:]])
            log.info("把 %d 个 QQ 窗口藏到了屏幕外面", len(todo))
            return len(todo)

    def show(self, hwnds=None):
        """放回来。hwnds 不填 = 全部。返回放回来几个。"""
        n = 0
        with self.lock, _dpi():
            for h in [h for h in list(self.items) if hwnds is None or h in hwnds]:
                it = self.items[h]
                if _u.IsWindow(wt.HWND(h)):
                    _place(h, it["rect"])
                    if it.get("max"):
                        _u.ShowWindow(wt.HWND(h), 3)
                    n += 1
                del self.items[h]
            self._save()
        if n:
            log.info("放回来 %d 个 QQ 窗口", n)
        return n

    def rescue(self, h):
        """不是我们藏的、但整个在屏幕外的窗口（比如 QQ 记住了屏幕外的位置）：挪到主屏幕上。"""
        with _dpi():
            if not _u.IsIconic(wt.HWND(h)) and not on_screen(h):
                r = _rect(h)
                _place(h, [80, 80, r[2], r[3]])

    # ---- 看门的小进程
    def _mutex(self):
        return "KouKouMiHideGuard-" + hashlib.md5(self.data_dir.lower().encode("utf-8")).hexdigest()[:16]

    def guarded(self):
        h = _k.OpenMutexW(SYNCHRONIZE, False, self._mutex())
        if h:
            _k.CloseHandle(h)
        return bool(h)

    def guard(self):
        """确保看门进程开着。中间隔一个马上退出的进程去开它，这样在任务管理器里“结束进程树”也不会把它一起结束掉。"""
        if self.guarded():
            return
        try:
            if getattr(sys, "frozen", False):
                cmd = [sys.executable, "--hidewin-launch", str(os.getpid()), self.data_dir]
                cwd = os.path.dirname(os.path.abspath(sys.executable))
            else:
                exe = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
                cmd = [exe if os.path.exists(exe) else sys.executable, os.path.abspath(__file__), "--launch", str(os.getpid()), self.data_dir]
                cwd = os.path.dirname(os.path.abspath(__file__))
            subprocess.Popen(cmd, creationflags=0x08000000, close_fds=True, cwd=cwd,
                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError:
            log.exception("看门进程没能打开")

    def watch(self, stop):
        """用户在任务栏、Alt+Tab 或 QQ 主面板里点开了藏着的窗口：把它放回来。"""
        n = 0
        while not stop():
            time.sleep(0.3)
            if not self.items:
                continue
            try:
                fg = _u.GetForegroundWindow()
                if fg != self._fg:
                    self._fg = None
                    if fg in self.items:
                        self.show({fg})
                        if self.on_back:
                            self.on_back(fg)
                n += 1
                if n % 10 == 0:
                    self.tidy()
                    if self.items:
                        self.guard()      # 看门进程万一没了，再开一个
            except Exception:
                log.exception("检查藏起来的窗口时出错")
                time.sleep(5)


def _guard(pid, data_dir):
    """看门：收集器（pid）还在、而且还有窗口藏着，就一直等；收集器没了就把窗口放回来。"""
    import paths
    probe = Hider.__new__(Hider)
    probe.data_dir = os.path.abspath(data_dir)
    path = paths.hidewin_file(probe.data_dir)
    m = _k.CreateMutexW(None, False, probe._mutex())
    if not m or ctypes.get_last_error() == 183:       # 已经有一个在看着了
        return
    p = _k.OpenProcess(SYNCHRONIZE, False, pid)
    gone = 0
    while True:
        dead = not p or _k.WaitForSingleObject(p, 1500) != 0x102      # 0x102 = 还在运行
        gone = 0 if os.path.exists(path) else gone + 1
        if dead:
            break
        if gone >= 3:          # 都放回来了，不用看着了
            return
    if os.path.exists(path):
        os.makedirs(paths.logs_dir(probe.data_dir), exist_ok=True)
        logging.basicConfig(level=logging.INFO, format="%(asctime)s [%(name)s] %(levelname)s %(message)s",
                            handlers=[logging.FileHandler(paths.log_file(probe.data_dir), encoding="utf-8")])
        log.info("收集器没有正常退出，看门进程把藏着的 QQ 窗口放回来")
        Hider(data_dir)        # 打开时发现有藏着的就会放回来


def _cli(argv):
    if len(argv) == 3 and argv[0] in ("--launch", "--hidewin-launch"):
        cmd = ([sys.executable, "--hidewin-guard", *argv[1:]] if getattr(sys, "frozen", False)
               else [sys.executable, os.path.abspath(__file__), "--guard", *argv[1:]])
        subprocess.Popen(cmd, creationflags=0x08000000, close_fds=True,
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    elif len(argv) == 3 and argv[0] in ("--guard", "--hidewin-guard"):
        _guard(int(argv[1]), argv[2])


if __name__ == "__main__" and len(sys.argv) == 4:
    _cli(sys.argv[1:])
