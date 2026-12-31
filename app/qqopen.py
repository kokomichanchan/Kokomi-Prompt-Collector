"""用「挡住也刷新」的参数打开 QQ。

只是启动时多带浏览器内核自带的参数，不改 QQ 的文件。QQ 已经开着时参数不起作用，要先关掉再开；
关掉 QQ 只在用户点了两次确认以后才做。
"""
import ctypes
import logging
import os
import threading
import time
from ctypes import wintypes as wt

import psutil

log = logging.getLogger("qqopen")
FLAGS = "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion"


def running():
    """正在运行的 QQ 主程序在哪；没开返回 ''。开着但看不到路径时返回 '?'。"""
    found = ""
    for p in psutil.process_iter(["name"]):
        if (p.info["name"] or "").lower() != "qq.exe":
            continue
        try:
            found = p.exe() or found or "?"
        except psutil.Error:
            found = found or "?"
    return found


def installed():
    """没开 QQ、以前也没记过时，从系统的“已安装的应用”里找 QQ 装在哪。"""
    import winreg
    for hive, base in ((winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                       (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                       (winreg.HKEY_CURRENT_USER, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")):
        try:
            with winreg.OpenKey(hive, base + r"\QQ") as k:
                for name in ("InstallLocation", "UninstallString", "DisplayIcon"):
                    try:
                        v = str(winreg.QueryValueEx(k, name)[0]).strip('" ').split(",")[0]
                    except OSError:
                        continue
                    exe = os.path.join(v if os.path.isdir(v) else os.path.dirname(v), "QQ.exe")
                    if os.path.isfile(exe):
                        return exe
        except OSError:
            continue
    return ""


def _ask_close(pids):
    """请 QQ 自己退出：发“系统要求关闭程序”的消息（和 Windows 更新、关机时一样），不是点右上角的叉（那只会缩到托盘）。"""
    u = ctypes.WinDLL("user32")
    proto = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    wins = []

    def cb(h, _l):
        pid = wt.DWORD()
        u.GetWindowThreadProcessId(wt.HWND(h), ctypes.byref(pid))
        if pid.value in pids:
            wins.append(h)
        return True
    u.EnumWindows(proto(cb), 0)
    out = ctypes.c_size_t()
    for msg, wp in ((0x11, 0), (0x16, 1)):         # WM_QUERYENDSESSION、WM_ENDSESSION；0x1 = ENDSESSION_CLOSEAPP
        for h in wins:
            u.SendMessageTimeoutW(wt.HWND(h), msg, wt.WPARAM(wp), wt.LPARAM(1), 0x2, 300, ctypes.byref(out))


def close_qq(mains, gentle=6):
    """关掉 mains 这几个 QQ（主程序的 pid）和它们的子进程，别的 QQ 不动：先请它自己退出，gentle 秒还没退完就强制结束。
    返回是不是都关掉了。"""
    mine = []
    for pid in mains:
        try:
            p = psutil.Process(pid)
            if p.name().lower() == "qq.exe":
                mine += [p, *(c for c in p.children(recursive=True) if c.name().lower() == "qq.exe")]
        except psutil.Error:
            pass

    def alive():
        return [p for p in mine if p.is_running()]       # is_running 会核对启动时间，不怕编号被别的程序用了
    ps = alive()
    try:
        _ask_close({p.pid for p in ps})
    except Exception:
        log.exception("请 QQ 退出时出错")
    end = time.time() + gentle
    while time.time() < end and alive():
        time.sleep(0.3)
    left = alive()
    if left:
        log.info("QQ 没有自己退出，强制结束")
        left.sort(key=lambda p: p.pid not in mains)      # 先结束主程序，别让它又拉起别的
        for p in left:
            try:
                p.kill()
            except psutil.Error:
                pass
        psutil.wait_procs(left, timeout=8)
    return not alive()


class QQOpener:
    def __init__(self, settings, mains):
        self.settings, self.mains = settings, mains      # mains()：{开着的每个 QQ 的 pid: 是不是已经是「挡住也刷新」的}
        self.lock = threading.Lock()
        self.busy = False         # 正在关掉重开

    def remember(self, exe):
        """记住 QQ 装在哪，下次没开 QQ 时也能打开。"""
        if exe and exe != "?" and exe != self.settings.get("qq_exe"):
            self.settings["qq_exe"] = exe
            self.settings.save()

    def exe(self):
        e = self.settings.get("qq_exe") or ""
        return e if os.path.isfile(e) else installed()

    def open(self, replace=False):
        """没开：马上打开。开着标准 QQ：replace=True（用户点了两次确认）才关掉它再打开。已经是了：不用动。"""
        with self.lock:
            if self.busy:
                return {"ok": True, "state": "busy", "message": "正在重开 QQ，等一下"}
            now, mains = running(), self.mains()
            std = [pid for pid, keep in mains.items() if not keep]
            self.remember(now)
            if mains and not std:
                return {"ok": True, "state": "already", "message": "现在开着的就是「挡住也刷新」的 QQ"}
            exe = self.exe()
            if not exe:
                return {"ok": False, "message": "找不到 QQ 装在哪。先照平时的方式打开一次 QQ，我就记住了"}
            if not now:
                self._start(exe)
                return {"ok": True, "state": "opened", "message": "正在打开 QQ，登录以后把群窗口点开就行"}
            if not replace:
                return {"ok": False, "message": "QQ 正开着，要先关掉才能换"}
            self.busy = True
        threading.Thread(target=self._reopen, args=(std, exe), name="qqopen", daemon=True).start()
        return {"ok": True, "state": "busy", "message": f"正在关掉 {len(std)} 个 QQ 并重新打开" if len(std) > 1 else "正在关掉 QQ 并重新打开"}

    def _start(self, exe):
        os.startfile(exe, "open", FLAGS, os.path.dirname(exe))
        log.info("用「挡住也刷新」的方式打开了 QQ")

    def _reopen(self, std, exe):
        try:
            log.info("按你的要求关掉 %d 个标准 QQ，换成「挡住也刷新」的", len(std))
            exes = []
            for pid in std:        # 几个 QQ 可能装在不同的地方：各开各的
                try:
                    exes.append(psutil.Process(pid).exe() or exe)
                except psutil.Error:
                    exes.append(exe)
            if close_qq(std):
                for i, e in enumerate(exes):
                    time.sleep(1.5 if not i else 4)      # 开好几个时隔一会儿再开下一个
                    self._start(e)
            else:
                log.warning("关不掉 QQ，没有重开")
        except Exception:
            log.exception("重开 QQ 失败")
        finally:
            self.busy = False
