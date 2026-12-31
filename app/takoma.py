"""左上角的 Takoma 按钮：浏览器里已经开着 Takoma 生图页就切过去、把窗口提到前台；没开就新开一个。

做法和扣扣米原图检索器的 TakomaImport.cs（/api/takoma_focus）一样，只切换、不粘贴：
用 Windows 界面自动化在 Chrome / Edge 等 Chromium 内核浏览器的标签栏里找标题以「Image Generation - Takoma」开头的标签；
Firefox 读不到标签栏，只看窗口标题（= 当前显示的标签）。没登录时 Takoma 会跳到首页（标题不同），那种情况按没开处理。
"""
import ctypes
import ctypes.wintypes as wt
import logging
import subprocess
import threading
import time
import webbrowser

import psutil
import uiautomation as auto
import uiautomation.uiautomation as _u

from bottom import no_steal

log = logging.getLogger("takoma")

URL = "https://staging.takoma.app/image/"
TITLE_PREFIX = "image generation - takoma"
# 只在这些浏览器的窗口里找标签（Chrome_WidgetWin_1 也是 QQ / VS Code 等 Electron 程序的窗口类名，不能全找）
CHROMIUM = {"chrome", "msedge", "brave", "vivaldi", "opera", "chromium", "thorium", "centbrowser", "yandex",
            "360se", "360chrome", "360chromex", "qqbrowser", "sogouexplorer", "2345explorer", "liebao", "doubao", "quark"}
FIREFOX = {"firefox", "waterfox", "librewolf", "floorp"}
LABEL = {"chrome": "Chrome", "msedge": "Edge", "firefox": "Firefox"}

user32 = ctypes.WinDLL("user32", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
WNDENUMPROC = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
user32.GetWindowThreadProcessId.argtypes = [wt.HWND, ctypes.POINTER(wt.DWORD)]
user32.GetWindowThreadProcessId.restype = wt.DWORD
user32.AttachThreadInput.argtypes = [wt.DWORD, wt.DWORD, wt.BOOL]
user32.GetForegroundWindow.restype = wt.HWND
for _f in ("IsIconic", "IsWindowVisible", "BringWindowToTop", "SetForegroundWindow"):
    getattr(user32, _f).argtypes = [wt.HWND]
user32.ShowWindow.argtypes = [wt.HWND, ctypes.c_int]

_lock = threading.Lock()
_busy = False


def _is_takoma(title):
    return bool(title) and title.strip().lower().startswith(TITLE_PREFIX)


def _text(hwnd, fn):
    buf = ctypes.create_unicode_buffer(512)
    fn(hwnd, buf, 512)
    return buf.value


def _browser_windows():
    """[(hwnd, pid, 进程名不带 .exe, 是不是 Firefox)]"""
    res = []

    def cb(hwnd, lp):
        if not user32.IsWindowVisible(hwnd):
            return True
        cls = _text(hwnd, user32.GetClassNameW)
        if cls not in ("Chrome_WidgetWin_1", "MozillaWindowClass"):
            return True
        pid = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        try:
            name = psutil.Process(pid.value).name().lower().rsplit(".exe", 1)[0]
        except Exception:
            return True
        if cls == "MozillaWindowClass" and name in FIREFOX:
            res.append((int(hwnd), pid.value, name, True))
        elif cls == "Chrome_WidgetWin_1" and name in CHROMIUM:
            res.append((int(hwnd), pid.value, name, False))
        return True

    user32.EnumWindows(WNDENUMPROC(cb), 0)
    return res


def find_tabs():
    """所有浏览器窗口里的 Takoma 生图页标签（Firefox 只能看当前标签）。"""
    tabs = []
    uia = _u._AutomationClient.instance().IUIAutomation
    cond = uia.CreatePropertyCondition(auto.PropertyId.ControlTypeProperty, auto.ControlType.TabItemControl)
    for hwnd, pid, name, firefox in _browser_windows():
        try:
            if firefox:
                if _is_takoma(_text(hwnd, user32.GetWindowTextW)):
                    tabs.append({"hwnd": hwnd, "pid": pid, "proc": name, "selected": True, "firefox": True, "tab": None})
                continue
            found = uia.ElementFromHandle(hwnd).FindAll(4, cond)      # 4 = 所有后代
            for i in range(found.Length):
                el = found.GetElement(i)
                if not _is_takoma(el.CurrentName):
                    continue
                ctrl = auto.Control.CreateControlFromElement(el)
                sel = False
                try:
                    sel = bool(ctrl.GetSelectionItemPattern().IsSelected)
                except Exception:
                    pass
                tabs.append({"hwnd": hwnd, "pid": pid, "proc": name, "selected": sel, "firefox": False, "tab": ctrl})
        except Exception as e:      # 窗口刚好关了之类
            log.info("读取浏览器标签出错：%s", e)
    return tabs


def pick(tabs):
    """好几个 Takoma 标签时：前台窗口里的优先，其次是各窗口当前显示的那个，最后按找到的顺序。"""
    if not tabs:
        return None
    fg = user32.GetForegroundWindow() or 0
    return max(tabs, key=lambda t: (4 if t["hwnd"] == fg else 0) + (2 if t["selected"] else 0) + (0 if t["firefox"] else 1))


def bring_to_front(hwnd):
    if user32.IsIconic(hwnd):
        user32.ShowWindow(hwnd, 9)      # SW_RESTORE
    fg = user32.GetForegroundWindow()
    if fg == hwnd:
        return
    # 后台程序不能随便抢前台：临时把输入状态挂到当前前台窗口的线程上再切（用户刚在浏览器里点了按钮，前台就是浏览器）
    me = kernel32.GetCurrentThreadId()
    fg_thread = user32.GetWindowThreadProcessId(fg, None) if fg else 0
    attached = bool(fg_thread and fg_thread != me and user32.AttachThreadInput(me, fg_thread, True))
    try:
        user32.BringWindowToTop(hwnd)
        user32.SetForegroundWindow(hwnd)
    finally:
        if attached:
            user32.AttachThreadInput(me, fg_thread, False)


def open_new(settings):
    """用上次找到 Takoma 的那个浏览器新开；没记录就用默认浏览器。"""
    exe = (settings.get("takoma_browser") or "").strip() if settings is not None else ""
    if exe:
        try:
            subprocess.Popen([exe, URL], close_fds=True)
            return "上次用的浏览器"
        except Exception as e:
            log.info("用 %s 打开失败，改用默认浏览器：%s", exe, e)
    webbrowser.open(URL)
    return "默认浏览器"


def focus(settings=None):
    """已开着就切过去，没开再新开。返回 {ok, focused / opened, browser} 或 {error}。"""
    global _busy
    with _lock:
        if _busy:
            return {"error": "正在切换到 Takoma，请稍等"}
        _busy = True
    try:
        with auto.UIAutomationInitializerInThread(debug=False):
            no_steal(False)         # 这里就是要切到前台
            tab = pick(find_tabs())
            if not tab:
                how = open_new(settings)
                log.info("打开 Takoma：没找到已经开着的生图页，用%s新开", how)
                return {"ok": True, "opened": True}
            if tab["tab"] is not None:
                try:
                    tab["tab"].GetSelectionItemPattern().Select()
                except Exception:
                    try:
                        tab["tab"].GetInvokePattern().Invoke()
                    except Exception:
                        pass
            bring_to_front(tab["hwnd"])
            time.sleep(0.25)
            if user32.GetForegroundWindow() != tab["hwnd"]:
                time.sleep(0.3)
                bring_to_front(tab["hwnd"])
            if settings is not None:      # 记住这个浏览器，下次没开着时用它新开
                try:
                    exe = psutil.Process(tab["pid"]).exe()
                    if exe and settings.get("takoma_browser") != exe:
                        settings["takoma_browser"] = exe
                        settings.save()
                except Exception:
                    pass
            name = LABEL.get(tab["proc"], tab["proc"])
            log.info("打开 Takoma：切到 %s 里已经开着的生图页", name)
            return {"ok": True, "focused": True, "browser": name}
    except Exception as e:
        log.exception("切换到 Takoma 失败")
        return {"error": f"切换到 Takoma 时出错：{e}"}
    finally:
        no_steal()
        with _lock:
            _busy = False
