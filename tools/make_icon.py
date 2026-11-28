# HddLib のアイコン（緑系統）
# 必要なもの: Python 3 と Pillow (pip install pillow)
# AstroPhotoChecker / hdmi_capture_cs のアイコン（角丸の背景・光る線で描いたモニター・後ろにずらした枠）と
# 同じ構図で、色を緑系にし、画面の中に円柱状の HDD（ディスクを積み重ねたシリンダー）を置く。
# 1024px (= 256 x 4) で一から描いて縮小する。
import os, sys
from PIL import Image, ImageDraw, ImageFilter

S = 4
N = 256 * S


def sc(v):
    return int(round(v * S))


def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(len(a)))


# ---- 色（緑系統）----
BG_TOP = (16, 44, 34)       # 背景（上）
BG_BOT = (7, 20, 15)        # 背景（下）
SCREEN = (16, 40, 31)       # 画面の中
LINE = (64, 232, 150)       # モニターの線（ミントグリーン）
LINE_GLOW = (50, 220, 130)
ECHO = (52, 190, 120)       # 後ろの枠
CYL_TOP = (150, 250, 195)   # 円柱の上面
CYL_SIDE_L = (40, 150, 95)  # 円柱の側面（左・暗）
CYL_SIDE_R = (95, 215, 150) # 円柱の側面（右・明）
CYL_LINE = (200, 255, 225)  # 円柱の輪郭・ディスクの境目
LED = (190, 255, 120)


def rounded_mask(size, box, r):
    m = Image.new('L', size, 0)
    ImageDraw.Draw(m).rounded_rectangle(box, r, fill=255)
    return m


def cylinder(cx, top, bottom, rx, ry, disks=3):
    """円柱（ディスクを積んだ HDD）を描いたレイヤーを返す。座標は 256 基準。"""
    lay = Image.new('RGBA', (N, N), (0, 0, 0, 0))

    # 側面: 横方向のグラデーション（左が暗く右が明るい）
    side = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    sd = ImageDraw.Draw(side)
    x0, x1 = sc(cx - rx), sc(cx + rx)
    for x in range(x0, x1 + 1):
        t = (x - x0) / max(1, x1 - x0)
        t = min(1.0, max(0.0, 0.25 + 0.9 * (t - 0.15)))
        sd.line([(x, sc(top)), (x, sc(bottom))], fill=lerp(CYL_SIDE_L, CYL_SIDE_R, t) + (255,))
    # 側面の形: 上の楕円の中心〜下の楕円まで
    mask = Image.new('L', (N, N), 0)
    md = ImageDraw.Draw(mask)
    md.rectangle((sc(cx - rx), sc(top), sc(cx + rx), sc(bottom)), fill=255)
    md.ellipse((sc(cx - rx), sc(bottom - ry), sc(cx + rx), sc(bottom + ry)), fill=255)
    side.putalpha(mask)
    # 下の楕円部分も同じグラデーションで塗る
    full = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    fd = ImageDraw.Draw(full)
    for x in range(x0, x1 + 1):
        t = (x - x0) / max(1, x1 - x0)
        t = min(1.0, max(0.0, 0.25 + 0.9 * (t - 0.15)))
        fd.line([(x, sc(top)), (x, sc(bottom + ry))], fill=lerp(CYL_SIDE_L, CYL_SIDE_R, t) + (255,))
    full.putalpha(mask)
    lay.alpha_composite(full)

    d = ImageDraw.Draw(lay)
    w = sc(2.2)
    # ディスクの境目（下半分の弧）
    step = (bottom - top) / disks
    for i in range(1, disks):
        y = top + step * i
        d.arc((sc(cx - rx), sc(y - ry), sc(cx + rx), sc(y + ry)), 0, 180, fill=CYL_LINE + (200,), width=w)
        # 各段の LED
        d.ellipse((sc(cx + rx * 0.55 - 2.6), sc(y + ry * 0.55 - step * 0.45 - 2.6),
                   sc(cx + rx * 0.55 + 2.6), sc(y + ry * 0.55 - step * 0.45 + 2.6)), fill=LED + (255,))
    d.ellipse((sc(cx + rx * 0.55 - 2.6), sc(bottom + ry * 0.55 - step * 0.45 - 2.6),
               sc(cx + rx * 0.55 + 2.6), sc(bottom + ry * 0.55 - step * 0.45 + 2.6)), fill=LED + (255,))

    # 輪郭（左右の縦線と底の弧）
    d.line([(sc(cx - rx), sc(top)), (sc(cx - rx), sc(bottom))], fill=CYL_LINE + (255,), width=w)
    d.line([(sc(cx + rx), sc(top)), (sc(cx + rx), sc(bottom))], fill=CYL_LINE + (255,), width=w)
    d.arc((sc(cx - rx), sc(bottom - ry), sc(cx + rx), sc(bottom + ry)), 0, 180, fill=CYL_LINE + (255,), width=w)

    # 上面（楕円）
    d.ellipse((sc(cx - rx), sc(top - ry), sc(cx + rx), sc(top + ry)), fill=CYL_TOP + (255,), outline=CYL_LINE + (255,), width=w)
    # 上面のプラッタ中心（スピンドル）と反射
    d.ellipse((sc(cx - rx * 0.18), sc(top - ry * 0.18), sc(cx + rx * 0.18), sc(top + ry * 0.18)), fill=CYL_SIDE_L + (255,))
    d.arc((sc(cx - rx * 0.62), sc(top - ry * 0.62), sc(cx + rx * 0.62), sc(top + ry * 0.62)), 200, 320, fill=(255, 255, 255, 170), width=sc(1.6))
    return lay


def make():
    img = Image.new('RGBA', (N, N), (0, 0, 0, 0))

    # 背景（角丸・上から下へ暗くなる）
    grad = Image.new('RGBA', (N, N))
    gd = ImageDraw.Draw(grad)
    for y in range(N):
        gd.line([(0, y), (N, y)], fill=lerp(BG_TOP, BG_BOT, y / N) + (255,))
    img.paste(grad, (0, 0), rounded_mask((N, N), (0, 0, N - 1, N - 1), sc(54)))

    # モニター（AstroPhotoChecker と同じ位置・大きさ）
    mx0, my0, mx1, my1 = 12, 40, 190, 164
    r = 14

    # 後ろにずらした枠（奥ほど薄く）
    layer = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    ld = ImageDraw.Draw(layer)
    for k, a in ((3, 60), (2, 100), (1, 150)):
        dx, dy = 13 * k, 12 * k
        ld.rounded_rectangle((sc(mx0 + dx), sc(my0 + dy), sc(mx1 + dx), sc(my1 + dy)), sc(r), outline=ECHO + (a,), width=sc(3))
    img.alpha_composite(layer)

    # 画面
    scr = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    ImageDraw.Draw(scr).rounded_rectangle((sc(mx0), sc(my0), sc(mx1), sc(my1)), sc(r), fill=SCREEN + (255,))
    img.alpha_composite(scr)

    # 画面の枠の光
    glow_src = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    ImageDraw.Draw(glow_src).rounded_rectangle((sc(mx0), sc(my0), sc(mx1), sc(my1)), sc(r), outline=LINE_GLOW + (255,), width=sc(6))
    img.alpha_composite(glow_src.filter(ImageFilter.GaussianBlur(sc(5))))

    # 円柱状の HDD（画面の中央）
    cyl = cylinder(cx=101, top=72, bottom=134, rx=42, ry=13, disks=3)
    img.alpha_composite(cyl.filter(ImageFilter.GaussianBlur(sc(4))))   # ほんのり光らせる
    img.alpha_composite(cyl)

    # モニターの線とスタンド
    ol = Image.new('RGBA', (N, N), (0, 0, 0, 0))
    od = ImageDraw.Draw(ol)
    od.rounded_rectangle((sc(mx0), sc(my0), sc(mx1), sc(my1)), sc(r), outline=LINE + (255,), width=sc(5))
    midx = (mx0 + mx1) / 2
    od.rectangle((sc(midx - 4), sc(my1 + 2), sc(midx + 4), sc(my1 + 18)), fill=LINE + (255,))
    od.rounded_rectangle((sc(midx - 26), sc(my1 + 16), sc(midx + 26), sc(my1 + 22)), sc(3), fill=LINE + (255,))
    img.alpha_composite(ol)

    return img.resize((256, 256), Image.LANCZOS)


if __name__ == '__main__':
    # 使い方: python tools/make_icon.py [--preview]
    #   HddLib.App/AppIcon.ico (16〜256 px) を作り直す。--preview で各サイズを並べた見本 (tools/icon_preview.png) も作る
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    icon = make()
    sizes = [16, 24, 32, 48, 64, 128, 256]
    app_dir = os.path.join(root, 'HddLib.App')
    os.makedirs(app_dir, exist_ok=True)
    ico = os.path.join(app_dir, 'AppIcon.ico')
    icon.save(ico, format='ICO', sizes=[(s, s) for s in sizes])
    print('saved', ico)
    if '--preview' in sys.argv:
        prev = [256, 64, 48, 32, 24, 16]
        W = sum(prev) + 20 * (len(prev) + 1)
        sheet = Image.new('RGBA', (W, 2 * (256 + 40)), (255, 255, 255, 255))
        ImageDraw.Draw(sheet).rectangle((0, 256 + 40, W, 2 * (256 + 40)), fill=(32, 32, 32, 255))
        x = 20
        for s in prev:
            im = icon.resize((s, s), Image.LANCZOS)
            for row in (0, 1):
                sheet.alpha_composite(im, (x, row * (256 + 40) + 20 + (256 - s) // 2))
            x += s + 20
        p = os.path.join(root, 'tools', 'icon_preview.png')
        sheet.save(p)
        print('saved', p)
