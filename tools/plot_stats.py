"""把 logcat 里的 EarSync stats 行画成图（只用 Pillow，不依赖 matplotlib）。

用法:
    python plot_stats.py <logcat.txt> <out.png>
"""
import re
import sys

from PIL import Image, ImageDraw, ImageFont

LINE = re.compile(
    r"(?:\d\d-\d\d\s+)?(\d\d:\d\d:\d\d\.\d+).*stats fps=(\d+) buf=(\d+) "
    r"depth=(\d+) under=(\d+) lost=(\d+) written=(\d+) blocked=(\d+) pend=(-?\d+)"
)

W, H = 1400, 1000
LEFT, RIGHT = 90, 40
TOP, BOTTOM = 90, 50
PANEL_GAP = 46
FONT = "C:/Windows/Fonts/msyh.ttc"


def font(size):
    try:
        return ImageFont.truetype(FONT, size)
    except OSError:
        return ImageFont.load_default()


def read_text(path):
    raw = open(path, "rb").read()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return raw.decode("utf-16", errors="ignore")
    if raw[:3] == b"\xef\xbb\xbf":
        return raw[3:].decode("utf-8", errors="ignore")
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        return raw.decode("gbk", errors="ignore")


def parse(path):
    rows = []
    for line in read_text(path).splitlines():
            m = LINE.search(line)
            if m:
                rows.append([m.group(1)] + [int(m.group(i)) for i in range(2, 10)])
    return rows


def series(rows, idx):
    return [r[idx] for r in rows]


def draw_panel(d, title, ys, x0, y0, w, h, color, ylabel, fixed_max=None, extra=None):
    d.text((x0, y0 - 26), title, font=font(20), fill=(30, 30, 30))
    n = len(ys)
    ymax = fixed_max if fixed_max else max(1, max(ys))
    ymin = min(0, min(ys))
    if ymax == ymin:
        ymax = ymin + 1

    # 网格 + y 轴刻度
    for k in range(5):
        val = ymin + (ymax - ymin) * k / 4
        py = y0 + h - (val - ymin) / (ymax - ymin) * h
        d.line([(x0, py), (x0 + w, py)], fill=(228, 228, 228))
        d.text((x0 - 12 - d.textlength(f"{val:.0f}", font=font(15)), py - 9),
               f"{val:.0f}", font=font(15), fill=(90, 90, 90))
    d.text((x0 - 70, y0 - 26), ylabel, font=font(16), fill=(90, 90, 90))

    # 折线
    if n > 1:
        pts = []
        for i, v in enumerate(ys):
            px = x0 + w * i / (n - 1)
            py = y0 + h - (v - ymin) / (ymax - ymin) * h
            pts.append((px, py))
        d.line(pts, fill=color, width=2)
    if extra:
        extra(d, x0, y0, w, h, n, ymin, ymax)


def main():
    src, out = sys.argv[1], sys.argv[2]
    rows = parse(src)
    if not rows:
        print("没有解析到 stats 行")
        return 1

    fps, buf, depth = series(rows, 1), series(rows, 2), series(rows, 3)
    under, lost = series(rows, 4), series(rows, 5)
    blocked, pend = series(rows, 7), series(rows, 8)
    under_rate = [under[0]] + [under[i] - under[i - 1] for i in range(1, len(under))]

    img = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(img)
    d.text((LEFT, 26),
           f"EarSync M1 接收端  {len(rows)}s   fps 均值 {sum(fps)/len(fps):.1f}   "
           f"欠载 {under[-1]}   丢 {lost[-1]}   阻塞峰值 {max(blocked)}ms",
           font=font(22), fill=(20, 20, 20))

    pw = W - LEFT - RIGHT
    ph = (H - TOP - BOTTOM - 3 * PANEL_GAP) // 4
    panels = [
        ("抖动缓冲（帧）", buf, (31, 119, 180), "帧", None, depth),
        ("AudioTrack 写入阻塞（ms/秒）", blocked, (44, 160, 44), "ms", 1100, None),
        ("欠载次数/秒", under_rate, (214, 39, 40), "次", max(3, max(under_rate)), None),
        ("AudioTrack 中待播帧数", pend, (148, 103, 189), "帧", max(4, max(pend)), None),
    ]

    y = TOP
    for title, ys, color, unit, fixed, extra_series in panels:
        extra = None
        if extra_series:
            def extra(dd, x0, y0, w, h, n, ymin, ymax, es=extra_series):
                pts = [(x0 + w * i / (n - 1), y0 + h - (v - ymin) / (ymax - ymin) * h)
                       for i, v in enumerate(es)]
                dd.line(pts, fill=(255, 127, 14), width=2)
                dd.text((x0 + w - 230, y0 + 6), "橙色虚线=自适应目标深度",
                        font=font(15), fill=(200, 110, 0))
        draw_panel(d, title, ys, LEFT, y, pw, ph, color, unit, fixed, extra)
        y += ph + PANEL_GAP

    # x 轴
    d.text((LEFT, H - BOTTOM + 8), "秒", font=font(16), fill=(90, 90, 90))
    for k in range(0, len(rows), max(1, len(rows) // 10)):
        px = LEFT + pw * k / max(1, len(rows) - 1)
        d.text((px - 10, H - BOTTOM + 8), str(k), font=font(14), fill=(120, 120, 120))

    img.save(out)
    print(f"wrote {out}")


if __name__ == "__main__":
    sys.exit(main())
