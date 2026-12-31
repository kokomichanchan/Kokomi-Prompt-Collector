"""data 目录结构集中定义与旧版目录自动迁移。

让普通人打开 data 文件夹就能一眼看清每块放着什么：
- 生成图/          （手动生成/、自动生成/）
- 群友原图/        （从 QQ 群配上的原图）
- 混淆还原图/      （小番茄混淆图自动还原后的清晰图）
- 数据库备份/      （合并群名、升级迁移前的自动备份）
- 运行日志/        （运行日志.txt、错误输出.txt）
- 内部缓存/        （缩略图、AI 临时工作区、去参数临时文件、端口与额度缓存）
- prompts.db / 设置.json
"""
import os
import shutil
import sys


def is_frozen():
    """是否处于 PyInstaller 打包后的独立 .exe 运行态。"""
    return bool(getattr(sys, "frozen", False))


def app_root():
    """程序根目录（存放 data/、version.txt；独立 .exe 时为 exe 所在目录，源码运行时为项目根目录）。"""
    if is_frozen():
        return os.path.dirname(os.path.abspath(sys.executable))
    return os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def res_dir():
    """内置资源目录（存放 web/、icon.ico、lexicon.json；独立 .exe 时在 _internal/）。"""
    if is_frozen():
        return getattr(sys, "_MEIPASS", os.path.dirname(os.path.abspath(sys.executable)))
    return os.path.dirname(os.path.abspath(__file__))

PREVIEWS_DIR = "生成图"
IMAGES_DIR = "群友原图"
RESTORED_DIR = "混淆还原图"
BACKUPS_DIR = "数据库备份"
LOGS_DIR = "运行日志"
CACHE_DIR = "内部缓存"

THUMBS_SUB = "缩略图"
COPY_TMP_SUB = "去参数临时"
AI_SANDBOX_SUB = "ai_sandbox"
PORT_FILE = ".port"
QUOTA_FILE = "quota.json"
HIDEWIN_FILE = "藏起来的窗口.json"
LOG_FILE = "运行日志.txt"
ERR_LOG_FILE = "错误输出.txt"


def previews_dir(data_dir):
    return os.path.join(data_dir, PREVIEWS_DIR)


def images_dir(data_dir):
    return os.path.join(data_dir, IMAGES_DIR)


def restored_dir(data_dir):
    return os.path.join(data_dir, RESTORED_DIR)


def backups_dir(data_dir):
    return os.path.join(data_dir, BACKUPS_DIR)


def logs_dir(data_dir):
    return os.path.join(data_dir, LOGS_DIR)


def cache_dir(data_dir):
    return os.path.join(data_dir, CACHE_DIR)


def thumbs_dir(data_dir):
    return os.path.join(data_dir, CACHE_DIR, THUMBS_SUB)


def copy_tmp_dir(data_dir):
    return os.path.join(data_dir, CACHE_DIR, COPY_TMP_SUB)


def ai_sandbox_dir(data_dir, name=""):
    base = os.path.join(data_dir, CACHE_DIR, AI_SANDBOX_SUB)
    return os.path.join(base, name) if name else base


def port_file(data_dir):
    return os.path.join(data_dir, CACHE_DIR, PORT_FILE)


def quota_file(data_dir):
    return os.path.join(data_dir, CACHE_DIR, QUOTA_FILE)


def hidewin_file(data_dir):
    return os.path.join(data_dir, CACHE_DIR, HIDEWIN_FILE)


def log_file(data_dir):
    return os.path.join(data_dir, LOGS_DIR, LOG_FILE)


def error_log_file(data_dir):
    return os.path.join(data_dir, LOGS_DIR, ERR_LOG_FILE)


def _move_dir_merge(src, dst):
    """同盘优先直接重命名（秒完成不拷贝）；目标已存在则逐项合并过去。"""
    if not os.path.isdir(src):
        return False
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    if not os.path.exists(dst):
        try:
            os.replace(src, dst)
            return True
        except OSError:
            pass
    os.makedirs(dst, exist_ok=True)
    moved = False
    for entry in os.listdir(src):
        sp = os.path.join(src, entry)
        dp = os.path.join(dst, entry)
        if os.path.isdir(sp):
            if _move_dir_merge(sp, dp):
                moved = True
        else:
            if not os.path.exists(dp):
                try:
                    os.replace(sp, dp)
                    moved = True
                except OSError:
                    try:
                        shutil.move(sp, dp)
                        moved = True
                    except OSError:
                        pass
            else:
                try:
                    os.remove(sp)
                except OSError:
                    pass
    try:
        os.rmdir(src)
    except OSError:
        pass
    return moved


def _move_file_safe(src, dst):
    if not os.path.isfile(src):
        return False
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    if os.path.exists(dst):
        # 旧文件还在但目标已有：如果是日志或旧端口这类运行文件，保留新位置，清理旧空文件或跳过
        try:
            if os.path.getsize(src) == 0:
                os.remove(src)
        except OSError:
            pass
        return False
    try:
        os.replace(src, dst)
        return True
    except OSError:
        try:
            shutil.move(src, dst)
            return True
        except OSError:
            return False


def migrate_data_layout(data_dir):
    """把旧版 data/ 下的英文与零散内部目录/文件无损整理到清晰的中文化目录结构。幂等、不覆盖已有新数据。"""
    if not data_dir or not os.path.isdir(data_dir):
        return []
    moved = []
    dir_map = (
        ("previews", previews_dir(data_dir)),
        ("images", images_dir(data_dir)),
        ("restored", restored_dir(data_dir)),
        ("备份", backups_dir(data_dir)),
        ("thumbs", thumbs_dir(data_dir)),
        ("copy_tmp", copy_tmp_dir(data_dir)),
        ("ai_sandbox", ai_sandbox_dir(data_dir)),
    )
    for old_name, new_path in dir_map:
        old_path = os.path.join(data_dir, old_name)
        if os.path.isdir(old_path) and _move_dir_merge(old_path, new_path):
            moved.append(old_name)
    file_map = (
        ("quota.json", quota_file(data_dir)),
        (".port", port_file(data_dir)),
        ("藏起来的窗口.json", hidewin_file(data_dir)),
        ("运行日志.txt", log_file(data_dir)),
        ("运行日志.txt.1", log_file(data_dir) + ".1"),
        ("运行日志.txt.2", log_file(data_dir) + ".2"),
        ("错误输出.txt", error_log_file(data_dir)),
    )
    for old_name, new_path in file_map:
        old_path = os.path.join(data_dir, old_name)
        if os.path.isfile(old_path) and _move_file_safe(old_path, new_path):
            moved.append(old_name)
    os.makedirs(logs_dir(data_dir), exist_ok=True)
    os.makedirs(cache_dir(data_dir), exist_ok=True)
    return moved
