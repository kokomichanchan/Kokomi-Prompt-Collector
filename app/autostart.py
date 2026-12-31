"""开机自动启动（默认关）：写入当前用户的 Windows 启动项（HKCU\\...\\Run）。

登录 Windows 后通过 pythonw.exe 在托盘里静默启动（带 --no-browser --autostart），不弹黑框、不自动打开网页。
托盘右键菜单和网页「设置 → 数据」共用同一份注册表状态。
"""
import logging
import os
import shlex
import sys

log = logging.getLogger("autostart")

RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
VALUE_NAME = "扣扣米提示词收集器"
APP_DIR = os.path.dirname(os.path.abspath(__file__))
MAIN_PY = os.path.join(APP_DIR, "main.py")


def _pythonw():
    pyw = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
    return pyw if os.path.exists(pyw) else sys.executable


def command(main_py=MAIN_PY):
    if getattr(sys, "frozen", False):
        return f'"{os.path.abspath(sys.executable)}" --no-browser --autostart'
    return f'"{_pythonw()}" "{os.path.abspath(main_py)}" --no-browser --autostart'


def _read_raw():
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY, 0, winreg.KEY_READ) as k:
            val, _ = winreg.QueryValueEx(k, VALUE_NAME)
            return str(val).strip() if val else ""
    except OSError:
        return ""


def _parse_paths(cmd):
    if not cmd:
        return "", ""
    try:
        parts = shlex.split(cmd, posix=False)
    except ValueError:
        parts = cmd.split()
    clean = [p.strip('"') for p in parts]
    exe = clean[0] if clean else ""
    script = next((p for p in clean[1:] if p.lower().endswith(".py")), "")
    return exe, script


def is_enabled():
    raw = _read_raw()
    if not raw:
        return False
    exe, script = _parse_paths(raw)
    if not exe or not os.path.isfile(exe):
        return False
    return not script or os.path.isfile(script)


def set_enabled(on, main_py=MAIN_PY):
    try:
        import winreg
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, RUN_KEY) as k:
            if on:
                winreg.SetValueEx(k, VALUE_NAME, 0, winreg.REG_SZ, command(main_py))
            else:
                try:
                    winreg.DeleteValue(k, VALUE_NAME)
                except FileNotFoundError:
                    pass
        log.info("开机自动启动：%s", "已打开" if on else "已关闭")
        return True, ""
    except Exception as e:
        log.warning("设置开机自动启动失败：%s", e)
        return False, f"设置开机启动失败：{e}"


def fix_path(main_py=MAIN_PY):
    """启动项指向同一个程序目录但命令不完整或 Python 路径变了，自动修正；指向别处的不动。"""
    raw = _read_raw()
    if not raw:
        return
    exe, script = _parse_paths(raw)
    if getattr(sys, "frozen", False):
        cur_exe = os.path.abspath(sys.executable)
        if not exe or os.path.normcase(os.path.dirname(os.path.abspath(exe))) != os.path.normcase(os.path.dirname(cur_exe)):
            return
        want = command()
        if raw != want:
            set_enabled(True)
        return
    if not script:
        return
    cur = os.path.abspath(main_py)
    if os.path.normcase(os.path.dirname(os.path.abspath(script))) != os.path.normcase(os.path.dirname(cur)):
        return
    want = command(cur)
    if raw != want:
        set_enabled(True, cur)
