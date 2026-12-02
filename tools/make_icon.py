"""LyricIsland app icon.

Design: the island pill. On its left a round album cover, on its right two
lyric lines (current + next). Low-contrast palette: a dusty rose cover, a soft
white line and a muted grey line -- no saturated brand red.

Rendered at 1024 px with 4x supersampling; exported to src/LyricIsland/Assets
(app.ico 16-256 + PNG set). Sizes <= 24 use a simplified master.

    python tools/make_icon.py
"""
import os
import sys

from PIL import Image, ImageDraw, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
ASSETS = os.path.join(ROOT, "src", "LyricIsland", "Assets")
OUT = os.path.join(ROOT, "out", "icon")

S = 1024
SS = 4

TILE_TOP = (250, 250, 252)
TILE_BOT = (227, 227, 234)
PILL_TOP = (26, 27, 33)
PILL_BOT = (9, 10, 14)

COVER_A = (226, 176, 184)   # dusty rose, top-left
COVER_B = (176, 128, 140)   # dusty rose, bottom-right
LINE_LIT = (250, 250, 252)
LINE_DIM = (255, 255, 255)


def sc(v):
    return int(round(v * SS))


def vgrad(size, top, bottom):
    w, h = size
    col = Image.new("RGB", (1, h))
    px = col.load()
    for y in range(h):
        t = y / max(1, h - 1)
        px[0, y] = tuple(round(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
    return col.resize((w, h), Image.BILINEAR)


def dgrad(size, a, b):
    """Diagonal gradient, a at top-left, b at bottom-right."""
    w, h = size
    small = Image.new("RGB", (64, 64))
    px = small.load()
    for y in range(64):
        for x in range(64):
            t = (x / 63.0 * 0.55) + (y / 63.0 * 0.45)
            px[x, y] = tuple(round(a[i] + (b[i] - a[i]) * t) for i in range(3))
    return small.resize((w, h), Image.BICUBIC)


def rmask(size, box, r):
    m = Image.new("L", size, 0)
    ImageDraw.Draw(m).rounded_rectangle([int(v) for v in box], radius=int(r), fill=255)
    return m


def soft_shadow(size, mask, blur, dy, alpha):
    sh = Image.new("L", size, 0)
    sh.paste(mask, (0, int(dy)))
    return sh.filter(ImageFilter.GaussianBlur(blur)).point(lambda v: int(v * alpha / 255))


def fill(im, mask, rgb, a=255):
    m = mask if a >= 255 else mask.point(lambda v: v * a // 255)
    im.paste(Image.new("RGBA", im.size, (rgb[0], rgb[1], rgb[2], 255)), (0, 0), m)


def render(compact=False):
    n = S * SS
    im = Image.new("RGBA", (n, n), (0, 0, 0, 0))

    # screen
    tile = (sc(58), sc(58), sc(S - 58), sc(S - 58))
    tr = sc(210)
    tm = rmask((n, n), tile, tr)
    im.paste(vgrad((n, n), TILE_TOP, TILE_BOT), (0, 0), tm)
    edge = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    ImageDraw.Draw(edge).rounded_rectangle(tile, radius=tr, outline=(255, 255, 255, 48), width=sc(2))
    im = Image.alpha_composite(im, edge)

    # island pill
    if compact:
        pw, ph = 760, 330
        cover_d, cover_x, gap = 150, 52, 40
        line_h, line_gap = 50, 26
        w1, w2 = 360, 280
    else:
        pw, ph = 700, 290
        cover_d, cover_x, gap = 130, 54, 44
        line_h, line_gap = 38, 26
        w1, w2 = 400, 300

    px0, py0 = (n - sc(pw)) // 2, sc(512) - sc(ph) // 2
    pbox = (px0, py0, px0 + sc(pw), py0 + sc(ph))
    pm = rmask((n, n), pbox, sc(ph) / 2)
    fill(im, soft_shadow((n, n), pm, sc(20), sc(15), 70), (0, 0, 0))
    im.paste(vgrad((n, n), PILL_TOP, PILL_BOT), (0, 0), pm)
    rim = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    ImageDraw.Draw(rim).rounded_rectangle(pbox, radius=sc(ph) / 2, outline=(255, 255, 255, 40), width=sc(3))
    im = Image.alpha_composite(im, rim)

    # round album cover
    cx = px0 + sc(cover_x)
    cy = py0 + (sc(ph) - sc(cover_d)) // 2
    cbox = (cx, cy, cx + sc(cover_d), cy + sc(cover_d))
    cm = rmask((n, n), cbox, sc(cover_d) / 2)
    im.paste(dgrad((n, n), COVER_A, COVER_B), (0, 0), cm)
    # soft inner sheen so the disc does not read as a flat dot
    sheen = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    gd = ImageDraw.Draw(sheen)
    gd.ellipse((cx + sc(18), cy + sc(12), cx + sc(cover_d) - sc(30), cy + sc(cover_d) - sc(46)),
               fill=(255, 255, 255, 26))
    sheen = sheen.filter(ImageFilter.GaussianBlur(sc(18)))
    sheen.putalpha(Image.composite(sheen.split()[3], Image.new("L", (n, n), 0), cm))
    im = Image.alpha_composite(im, sheen)

    # two lyric lines
    tx = cx + sc(cover_d) + sc(gap)
    block = sc(line_h * 2 + line_gap)
    ty = py0 + (sc(ph) - block) // 2
    fill(im, rmask((n, n), (tx, ty, tx + sc(w1), ty + sc(line_h)), sc(line_h) / 2), LINE_LIT, 242)
    y2 = ty + sc(line_h + line_gap)
    fill(im, rmask((n, n), (tx, y2, tx + sc(w2), y2 + sc(line_h)), sc(line_h) / 2), LINE_DIM,
         96 if not compact else 118)
    return im.resize((S, S), Image.LANCZOS)


def sheet(master, small):
    from PIL import ImageFont

    def font(size):
        try:
            return ImageFont.load_default(size)
        except TypeError:
            return ImageFont.load_default()

    W, H = 1120, 960
    out = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(out)

    for i, (bg, fg) in enumerate([((247, 247, 249), (80, 80, 86)), ((23, 23, 27), (150, 150, 158))]):
        x = 40 + i * 540
        d.rounded_rectangle((x, 40, x + 500, 470), radius=20, fill=bg)
        icon = master.resize((330, 330), Image.LANCZOS)
        out.paste(icon, (x + 85, 70), icon)
        d.text((x + 480, 446), "1024", font=font(14), fill=fg, anchor="rs")

    x, base = 40, 750
    for s in (256, 128, 64, 48, 32, 24, 16):
        icon = (small if s <= 24 else master).resize((s, s), Image.LANCZOS)
        out.paste(icon, (x, base - s), icon)
        d.text((x, base + 8), str(s), font=font(13), fill=(140, 140, 146))
        x += s + 24

    for i, bg in enumerate([(243, 243, 246), (32, 32, 36)]):
        y = 800 + i * 62
        d.rounded_rectangle((40, y, 1080, y + 54), radius=8, fill=bg)
        x = 70
        for s in (24, 24, 32, 32):
            icon = (small if s <= 24 else master).resize((s, s), Image.LANCZOS)
            out.paste(icon, (x, y + (54 - s) // 2), icon)
            x += 60
        d.text((1040, y + 27), "taskbar", font=font(12),
               fill=(120, 120, 126) if i == 0 else (150, 150, 158), anchor="rm")
    return out


def export():
    master = render(compact=False)
    small = render(compact=True)
    os.makedirs(ASSETS, exist_ok=True)
    master.save(os.path.join(ASSETS, "icon.png"))
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    frames = [(small if s <= 24 else master).resize((s, s), Image.LANCZOS) for s in sizes]
    frames[-1].save(os.path.join(ASSETS, "app.ico"), format="ICO",
                    sizes=[(s, s) for s in sizes], append_images=frames[:-1])
    for s in (16, 24, 32, 48, 64, 128, 256):
        (small if s <= 24 else master).resize((s, s), Image.LANCZOS).save(
            os.path.join(ASSETS, f"icon-{s}.png"))
    return master, small


def main():
    os.makedirs(OUT, exist_ok=True)
    master, small = export()
    master.save(os.path.join(OUT, "final-1024.png"))
    sheet(master, small).save(os.path.join(OUT, "preview.png"))
    pad, scale = 10, 8
    sizes = (16, 20, 24, 32, 48)
    w = sum(s * scale + pad for s in sizes) + pad
    h = max(sizes) * scale + 2 * pad
    strip = Image.new("RGB", (w, h * 2), (245, 245, 247))
    for row, bg in enumerate([(243, 243, 246), (30, 30, 34)]):
        strip.paste(bg, (0, row * h, w, (row + 1) * h))
        x = pad
        for s in sizes:
            src = small if s <= 24 else master
            up = src.resize((s, s), Image.LANCZOS).resize((s * scale, s * scale), Image.NEAREST)
            strip.paste(up, (x, row * h + pad), up)
            x += s * scale + pad
    strip.save(os.path.join(OUT, "strip.png"))
    print("ok ->", ASSETS)


if __name__ == "__main__":
    main()
