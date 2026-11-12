"""取一张图里的「主色」(出现最多的颜色)。

为什么不用单点取色:截图区域里混着文字、卡片、按钮、选中态,
随手点一个像素经常点在卡片上,取到的是卡片色而不是窗口底色。
主色最稳 —— 底色面积最大。
"""
from collections import Counter
from PIL import Image


def dominant(path, box=None):
    im = Image.open(path).convert("RGB")
    if box:
        im = im.crop(box)
    counts = Counter(im.getdata())
    # 忽略接近纯黑/纯白的极少量像素(抗锯齿边缘)
    (r, g, b), n = counts.most_common(1)[0]
    return (r, g, b), n, len(im.getdata())


def close(a, b, tol=8):
    return all(abs(x - y) <= tol for x, y in zip(a, b))


if __name__ == "__main__":
    import sys
    print(dominant(sys.argv[1]))
