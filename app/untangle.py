"""自动解混淆：把用「小番茄图片混淆」打乱的图还原回来。照着 扣扣米原图检索器 的 TomatoScramble / TomatoLibrary 改写。

小番茄沿一条铺满整张图的 Gilbert 曲线给像素排队，每个像素往后挪 总数 × 0.618 位。没有密码、尺寸不变，也不留记号：
    混淆：out[curve[(k + off) % N]] = in[curve[k]]      还原：反过来
所以只能试着还原一次，看图是不是明显变顺滑了。普通图片不管往哪个方向变都会更粗糙；打乱过的图往对的方向会更顺滑。
被 QQ 缩小过的那份还原不了（相邻的像素已经混在一起），要用尺寸没变的那份。原图从不改动。
"""
import io
import logging
import os
import struct

log = logging.getLogger("untangle")

VERSION = 1                      # 判断办法改了就加 1：存着的图会重新检查一遍
MAX_PIXELS = 4096 * 4096
MIN_PIXELS = 200_000             # 约 450×450：自动检查时，表情包、小截图不用看
MIN_BYTES = 30 * 1024


def version():
    """没装 numpy 时是 0：以后装上了，存着的图会重新检查。"""
    try:
        import numpy  # noqa: F401
        return VERSION
    except ImportError:
        return 0


def _curve(w, h):
    """按曲线顺序列出每个像素的位置（x + y × 宽）。和 gilbert2d 一样，相同形状的小块只算一次。"""
    import numpy as np
    memo = {}
    sign = lambda v: (v > 0) - (v < 0)
    at = lambda x, y: x + y * w

    def walk(ax, ay, bx, by):
        key = ax, ay, bx, by
        if key in memo:
            return memo[key]
        pw, ph = abs(ax + ay), abs(bx + by)
        dax, day, dbx, dby = sign(ax), sign(ay), sign(bx), sign(by)
        if ph == 1:
            r = np.arange(pw, dtype=np.int32) * at(dax, day)
        elif pw == 1:
            r = np.arange(ph, dtype=np.int32) * at(dbx, dby)
        else:
            ax2, ay2, bx2, by2 = ax >> 1, ay >> 1, bx >> 1, by >> 1
            if 2 * pw > 3 * ph:
                if abs(ax2 + ay2) % 2 and pw > 2:
                    ax2, ay2 = ax2 + dax, ay2 + day
                r = np.concatenate([walk(ax2, ay2, bx, by), walk(ax - ax2, ay - ay2, bx, by) + at(ax2, ay2)])
            else:
                if abs(bx2 + by2) % 2 and ph > 2:
                    bx2, by2 = bx2 + dbx, by2 + dby
                r = np.concatenate([walk(bx2, by2, ax2, ay2), walk(ax, ay, bx - bx2, by - by2) + at(bx2, by2),
                                    walk(-bx2, -by2, ax2 - ax, ay2 - ay) + at(ax - dax + bx2 - dbx, ay - day + by2 - dby)])
        memo[key] = r
        return r

    return walk(w, 0, 0, h) if w >= h else walk(0, h, w, 0)


def _permute(px, curve, decode):
    """px：每行一个像素。"""
    import numpy as np
    off = int(len(curve) * (5 ** 0.5 - 1) / 2 + 0.5)
    out = np.empty_like(px)
    out[curve] = np.roll(px[curve], -off if decode else off, axis=0)
    return out


def _rough(px, w, h):
    """相邻像素（右、下）平均差多少：越乱越大。大图隔几个取样。"""
    import numpy as np
    step = max(1, int((w * h / 1e6) ** 0.5))
    im = px.reshape(h, w, -1).astype(np.int16)
    a = im[:h - 1:step, :w - 1:step]
    return float((np.abs(a - im[:h - 1:step, 1:w:step]).sum() + np.abs(a - im[1:h:step, :w - 1:step]).sum()) / (2 * a.shape[0] * a.shape[1]))


def is_animated(im):
    """根据文件内容识别多帧图，兼容 QQ 改过后缀的 GIF、WebP 和 APNG。"""
    return getattr(im, "is_animated", False) or getattr(im, "n_frames", 1) > 1


def _load(content):
    """→ (Pillow 模式, 宽, 高, 像素)；不能还原的图（动图、太大太小）返回 None。"""
    import numpy as np
    from PIL import Image
    with Image.open(io.BytesIO(content)) as im:
        if is_animated(im) or min(im.size) < 16 or im.width * im.height > MAX_PIXELS:
            return None
        if im.mode not in ("RGB", "RGBA"):
            im = im.convert("RGBA" if im.mode in ("LA", "PA") or "transparency" in im.info else "RGB")
        return im.mode, im.width, im.height, np.asarray(im).reshape(im.width * im.height, -1)


def restore(content, *, strict=False):
    """图片内容 → 还原后的 PNG；不是打乱过的图返回 None。像素原样搬回去，藏在像素里的 NovelAI 元数据也会跟着回来。"""
    try:
        got = _load(content)
        if not got:
            if strict:
                raise ValueError("图片尺寸或帧数不支持解混淆检查")
            return None
        mode, w, h, px = got
        r0 = _rough(px, w, h)
        if r0 < 1.5:                       # 几乎是纯色
            return None
        curve = _curve(w, h)
        dec, enc = _permute(px, curve, True), _permute(px, curve, False)
        r1, r2 = _rough(dec, w, h), _rough(enc, w, h)
        if r1 < r0 * 0.85 and r1 < r2 * 0.85:
            out = dec
        elif r2 < r0 * 0.85 and r2 < r1 * 0.85:   # 有的工具方向相反
            out = enc
        else:
            return None
        from PIL import Image
        b = io.BytesIO()
        Image.frombytes(mode, (w, h), out.tobytes()).save(b, "PNG", compress_level=3)
        return _copy_text(content, b.getvalue())
    except ImportError:
        if strict:
            raise
        log.warning("没有装 numpy 或 Pillow，不能解混淆（重新双击「启动.bat」会自动装）")
    except Exception as e:                 # 图坏了、格式不认识：当作不是
        if strict:
            raise
        log.info("解混淆检查跳过一张图：%s", e)
    return None


def _copy_text(src, png):
    """有的混淆工具会留着原图的文字块（ComfyUI 工作流之类）：搬到还原后的 PNG 里。"""
    if src[:8] != png[:8]:
        return png
    text, p = b"", 8
    while p + 12 <= len(src):
        n, t = struct.unpack(">I4s", src[p:p + 8])
        if t == b"IEND" or p + 12 + n > len(src):
            break
        if t in (b"tEXt", b"zTXt", b"iTXt"):
            text += src[p:p + 12 + n]
        p += 12 + n
    return png[:33] + text + png[33:]       # 33 = 文件头 + IHDR


def candidates(paths, *, for_vision=False):
    """QQ 会存几种尺寸。从大到小依次读取，各尺寸只试一次。"""
    from PIL import Image
    found = []
    for p in dict.fromkeys(paths):
        try:
            size = os.path.getsize(p)
            with Image.open(p) as im:
                # AI 核对前连小图也检查，在原始尺寸上还原，缩小后再还原已经来不及。
                if is_animated(im):
                    if for_vision:
                        raise ValueError("动图不参与核对")
                    continue
                if for_vision or (size >= MIN_BYTES and im.width * im.height >= MIN_PIXELS):
                    found.append((im.width * im.height, size, im.size, p))
        except FileNotFoundError:
            continue
        except Exception:
            if for_vision:
                raise
            continue
    tried = set()
    for _, _, dims, p in sorted(found, reverse=True):
        if dims in tried:                   # 一样大的另一份：结果也一样
            continue
        tried.add(dims)
        with open(p, "rb") as f:
            content = f.read()
        yield content


def restore_best(paths):
    """后台扫描，找到能还原的版本就返回 PNG。"""
    for content in candidates(paths):
        out = restore(content)
        if out:
            return out
    return None
