"""去参数复制图片（对齐扣扣米原图检索器 CopyStrip.cs）：

清掉 PNG 文字块、EXIF/XMP 以及 NovelAI 隐写最低位（RGB 最低位清零、Alpha>=254 归 255、其余 Alpha 最低位清零），
并用 imgmeta.read_meta 复核确认完全读不出参数后，再把干净副本放入 Windows 剪贴板（CF_HDROP），原图不动。
"""
import ctypes
import io
import os
import struct
import time

import numpy as np
from PIL import Image, ImageOps

import imgmeta

MAX_PIXELS = 80_000_000
STRIP_PREFIX = "无参数_"


def strip_bytes(raw: bytes) -> bytes:
    """返回彻底去掉生成参数与隐写位的 PNG 字节；若复核仍能读出参数则抛 ValueError。"""
    with Image.open(io.BytesIO(raw)) as im:
        im = ImageOps.exif_transpose(im)
        w, h = im.size
        if w * h > MAX_PIXELS:
            raise ValueError(f"图片太大（{w}×{h}），暂不去参数")
        rgba = im.convert("RGBA")
        arr = np.array(rgba, dtype=np.uint8, copy=True)
    # 清除 NAI RGB / Alpha 隐写最低位
    arr[:, :, :3] &= 0xFE
    alpha = arr[:, :, 3]
    alpha[alpha >= 254] = 255
    has_alpha = bool(np.any(alpha < 255))
    if has_alpha:
        alpha[alpha < 255] &= 0xFE
        out_im = Image.fromarray(arr, mode="RGBA")
    else:
        out_im = Image.fromarray(arr[:, :, :3], mode="RGB")
    buf = io.BytesIO()
    out_im.save(buf, format="PNG")
    cleaned = buf.getvalue()
    check = imgmeta.read_meta(cleaned)
    if check is None or check.get("source") not in (None, "", "none"):
        raise ValueError("去掉参数后仍检测到元数据，为安全起见未复制")
    return cleaned


def _copy_file_to_clipboard(path: str):
    """用 CF_HDROP 把文件路径放进 Windows 剪贴板，可直接 Ctrl+V 发到 QQ / 微信 / 文件夹。"""
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GlobalAlloc.argtypes = [ctypes.c_uint, ctypes.c_size_t]
    kernel32.GlobalAlloc.restype = ctypes.c_void_p
    kernel32.GlobalLock.argtypes = [ctypes.c_void_p]
    kernel32.GlobalLock.restype = ctypes.c_void_p
    kernel32.GlobalUnlock.argtypes = [ctypes.c_void_p]
    kernel32.GlobalFree.argtypes = [ctypes.c_void_p]
    user32.OpenClipboard.argtypes = [ctypes.c_void_p]
    user32.SetClipboardData.argtypes = [ctypes.c_uint, ctypes.c_void_p]
    user32.SetClipboardData.restype = ctypes.c_void_p

    # DROPFILES 结构（20 字节）：pFiles=20, pt=(0,0), fNC=0, fWide=1 + UTF-16LE 双空结尾路径
    header = struct.pack("<IiiII", 20, 0, 0, 0, 1)
    payload = header + (os.path.abspath(path) + "\0\0").encode("utf-16le")
    hmem = kernel32.GlobalAlloc(0x0042, len(payload))   # GHND = GMEM_MOVEABLE | GMEM_ZEROINIT
    if not hmem:
        raise OSError("分配剪贴板内存失败")
    ptr = kernel32.GlobalLock(hmem)
    if not ptr:
        kernel32.GlobalFree(hmem)
        raise OSError("锁定剪贴板内存失败")
    try:
        ctypes.memmove(ptr, payload, len(payload))
    finally:
        kernel32.GlobalUnlock(hmem)

    opened = False
    for _ in range(8):
        if user32.OpenClipboard(None):
            opened = True
            break
        time.sleep(0.05)
    if not opened:
        kernel32.GlobalFree(hmem)
        raise OSError("剪贴板正被其他程序占用，请稍后再试")
    try:
        user32.EmptyClipboard()
        if not user32.SetClipboardData(15, hmem):   # CF_HDROP = 15
            kernel32.GlobalFree(hmem)
            raise OSError("写入剪贴板失败")
    finally:
        user32.CloseClipboard()


def copy_stripped_to_clipboard(src_path: str, data_dir: str) -> dict:
    if not src_path or not os.path.isfile(src_path):
        return {"ok": False, "message": "找不到这张图片文件"}
    try:
        with open(src_path, "rb") as f:
            raw = f.read()
        cleaned = strip_bytes(raw)
        import paths
        tmp_dir = paths.copy_tmp_dir(data_dir)
        os.makedirs(tmp_dir, exist_ok=True)
        now = time.time()
        for fn in os.listdir(tmp_dir):
            if fn.startswith(STRIP_PREFIX):
                fp = os.path.join(tmp_dir, fn)
                try:
                    if now - os.path.getmtime(fp) > 3600:
                        os.remove(fp)
                except OSError:
                    pass
        out = os.path.join(tmp_dir, f"{STRIP_PREFIX}{int(now * 1000)}.png")
        with open(out, "wb") as f:
            f.write(cleaned)
        _copy_file_to_clipboard(out)
        return {"ok": True, "path": out}
    except Exception as e:
        return {"ok": False, "message": str(e)}
