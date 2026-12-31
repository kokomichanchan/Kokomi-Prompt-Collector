"""双击「启动.bat」时运行：检查环境 -> 缺库就自动安装 -> 后台启动主程序 -> 打开网页。"""
import importlib
import json
import os
import subprocess
import sys
import time
import urllib.request
import webbrowser

APP_DIR = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(APP_DIR)
DATA_DIR = os.path.join(ROOT, "data")
NEEDED = {"uiautomation": "uiautomation", "comtypes": "comtypes", "psutil": "psutil", "PIL": "Pillow", "numpy": "numpy", "openpyxl": "openpyxl"}
MIRRORS = [None, "https://pypi.tuna.tsinghua.edu.cn/simple", "https://mirrors.aliyun.com/pypi/simple/"]


def say(msg=""):
    print(msg, flush=True)


def port():
    import paths
    for cand in (paths.port_file(DATA_DIR), os.path.join(DATA_DIR, ".port")):
        try:
            with open(cand, encoding="utf-8") as f:
                p = int(f.read().strip())
                if running(p):
                    return p
        except Exception:
            pass
    try:
        with open(os.path.join(DATA_DIR, "设置.json"), encoding="utf-8") as f:
            return int(json.load(f).get("port", 8765))
    except Exception:
        return 8765


def running(p):
    try:
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with opener.open(f"http://127.0.0.1:{p}/api/status", timeout=2) as r:
            return r.status == 200
    except Exception:
        return False


def ensure_deps():
    missing = []
    for mod, pkg in NEEDED.items():
        try:
            importlib.import_module(mod)
        except Exception:
            missing.append(pkg)
    if not missing:
        return True
    say(f"第一次运行，正在安装需要的组件：{', '.join(missing)} ……")
    for mirror in MIRRORS:
        cmd = [sys.executable, "-m", "pip", "install", "--disable-pip-version-check", *missing]
        if mirror:
            cmd += ["-i", mirror]
            say(f"换用国内镜像重试：{mirror}")
        if subprocess.call(cmd) == 0:
            say("组件安装完成。")
            return True
    say("组件安装失败，请检查网络后重新双击「启动.bat」。")
    return False


def main():
    say("=" * 46)
    say("  扣扣米提示词收集器  —  自动收集 QQ 群友分享的 AI 提示词")
    say("=" * 46)
    if sys.version_info < (3, 8):
        say("Python 版本太旧，请安装 Python 3.10 或更高版本。")
        return 1
    p = port()
    url = f"http://127.0.0.1:{p}/"
    if running(p):
        say("扣扣米提示词收集器已经在后台运行了，直接打开网页。")
        webbrowser.open(url)
        time.sleep(2)
        return 0
    if not ensure_deps():
        return 1

    import psutil
    if not any((x.info["name"] or "").lower() == "qq.exe" for x in psutil.process_iter(["name"])):
        say("提醒：现在没检测到 QQ。程序会先在后台等着，打开 QQ 后会自动开始收集。")

    import paths
    pyw = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
    exe = pyw if os.path.exists(pyw) else sys.executable
    flags = 0x00000008 | 0x00000200  # DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP
    os.makedirs(paths.logs_dir(DATA_DIR), exist_ok=True)
    subprocess.Popen([exe, os.path.join(APP_DIR, "main.py"), "--no-browser"], cwd=ROOT,
                     creationflags=flags, close_fds=True,
                     stdout=subprocess.DEVNULL, stderr=open(paths.error_log_file(DATA_DIR), "w", encoding="utf-8"))
    say("正在启动后台程序……")
    for _ in range(60):
        time.sleep(0.5)
        if running(p):
            break
    else:
        say("后台程序没能启动。请把 data\\运行日志 文件夹里的「运行日志.txt」和「错误输出.txt」发给帮你装的人看看。")
        return 1
    say("")
    say("启动成功！浏览器会打开扣扣米提示词收集器的页面：" + url)
    say("· 程序在后台运行，这个黑窗口会自动关闭，不影响收集。")
    say("· 想再看收集结果：再双击「启动.bat」，或在浏览器打开上面的地址。")
    say("· 想停止：双击「停止.bat」，或在页面「设置」里点退出。")
    webbrowser.open(url)
    time.sleep(6)
    return 0


if __name__ == "__main__":
    sys.exit(main())
