"""把一张透明底的图做成程序图标。想换图标时运行：

    python app\\make_icon.py 图片路径            （默认做成圆形，圆外面透明，像 QQ 头像）
    python app\\make_icon.py 图片路径 --square   （保持原来的方形）

会生成：
- app\\icon.ico      托盘图标（16~256 多种尺寸）
- app\\web\\icon.png  网页标签图标、桌面通知图标（256×256）
- app\\icon_source.png  原图的备份

按文件内容识别格式，不看扩展名（QQ 存的图常常扩展名是 .jpg、里面其实是 PNG）。
"""
import os
import sys

from PIL import Image, ImageDraw

APP_DIR = os.path.dirname(os.path.abspath(__file__))
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


def round_mask(side):
    """圆形蒙版：先在 4 倍大小上画，再缩小，边缘才平滑。"""
    big = Image.new("L", (side * 4, side * 4), 0)
    ImageDraw.Draw(big).ellipse((2, 2, side * 4 - 3, side * 4 - 3), fill=255)
    return big.resize((side, side), Image.LANCZOS)


def shrink(im, s):
    """按“预乘透明度”缩小：透明像素的颜色（常常是黑色）不会渗进边缘变成黑边。"""
    return im.convert("RGBa").resize((s, s), Image.LANCZOS).convert("RGBA")


def main(src, square=False):
    im = Image.open(src)
    im.load()
    im = im.convert("RGBA")
    alpha = im.getchannel("A")
    if alpha.getextrema()[0] == 255:
        print("提醒：这张图没有透明的地方，做出来的图标是方的、不透明的。")
    # 裁掉四周全透明的边，再补成正方形（不拉伸）
    box = alpha.point(lambda v: 255 if v > 8 else 0).getbbox()
    if box:
        im = im.crop(box)
    side = max(im.size)
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    canvas.paste(im, ((side - im.width) // 2, (side - im.height) // 2))
    canvas.save(os.path.join(APP_DIR, "icon_source.png"))
    if not square:   # 圆外面全透明：图片四角的深色内容（耳朵描边、衣服）不会在小图标上变成黑角
        from PIL import ImageChops
        canvas.putalpha(ImageChops.multiply(canvas.getchannel("A"), round_mask(side)))
    shrink(canvas, 256).save(os.path.join(APP_DIR, "web", "icon.png"), optimize=True)
    # 每个尺寸单独从大图缩，小尺寸才清楚
    frames = [shrink(canvas, s) for s in ICO_SIZES]
    frames[-1].save(os.path.join(APP_DIR, "icon.ico"), format="ICO", sizes=[(s, s) for s in ICO_SIZES],
                    append_images=frames[:-1])
    print("图标已生成：app\\icon.ico、app\\web\\icon.png。重启扣扣米提示词收集器、刷新网页后生效。")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(1)
    main(sys.argv[1], square="--square" in sys.argv[2:])
