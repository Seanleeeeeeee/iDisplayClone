#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
iDisplayClone 应用图标生成器
投屏悬浮窗风格：深色圆角底 + 科技蓝紫渐变 + 显示器 + 无线投屏波纹 + 悬浮小窗。
以 4x 超采样绘制主图，再高质量降采样导出全平台尺寸。
仅依赖 Pillow。
"""
import os
import json
from PIL import Image, ImageDraw, ImageFilter

BASE = os.path.dirname(os.path.abspath(__file__))
SS = 4                      # 超采样倍数
MASTER = 1024 * SS          # 主图内部绘制分辨率
OUT_MASTER = 1024           # 输出主图边长


def lerp(a, b, t):
    return a + (b - a) * t


def hex2rgb(h):
    h = h.lstrip('#')
    return tuple(int(h[i:i + 2], 16) for i in (0, 2, 4))


def diagonal_gradient(size, stops):
    """生成对角渐变图。stops: [(位置0-1, (r,g,b)), ...]"""
    img = Image.new('RGB', (size, size))
    px = img.load()
    for y in range(size):
        for x in range(size):
            t = (x + y) / (2 * size)
            t = max(0.0, min(1.0, t))
            for i in range(len(stops) - 1):
                p0, c0 = stops[i]
                p1, c1 = stops[i + 1]
                if p0 <= t <= p1:
                    local = (t - p0) / (p1 - p0) if p1 > p0 else 0
                    c = tuple(int(lerp(c0[k], c1[k], local)) for k in range(3))
                    break
            else:
                c = stops[-1][1]
            px[x, y] = c
    return img


def rounded_mask(size, radius, scale=1):
    mask = Image.new('L', (size, size), 0)
    d = ImageDraw.Draw(mask)
    d.rounded_rectangle([0, 0, size - 1, size - 1], radius=radius, fill=255)
    return mask


def draw_arc(draw, box, start, end, fill, width):
    draw.arc(box, start=start, end=end, fill=fill, width=width)


def build_master():
    S = MASTER
    # 背景渐变（深蓝紫科技风）
    stops = [
        (0.00, hex2rgb('#12103A')),
        (0.35, hex2rgb('#2B246E')),
        (0.65, hex2rgb('#4B37B8')),
        (1.00, hex2rgb('#7B5CFF')),
    ]
    grad = diagonal_gradient(S, stops)

    # 圆角方形背景（iOS 图标外形）
    radius = int(S * 0.235)
    mask = rounded_mask(S, radius, SS)
    base = Image.new('RGBA', (S, S), (0, 0, 0, 0))
    base.paste(grad, (0, 0), mask)

    # 顶部柔光高光
    glow = Image.new('RGBA', (S, S), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([-int(S*0.15), -int(S*0.55), int(S*1.15), int(S*0.35)],
               fill=(150, 190, 255, 46))
    glow = glow.filter(ImageFilter.GaussianBlur(int(S * 0.06)))
    base = Image.alpha_composite(base, glow)

    d = ImageDraw.Draw(base, 'RGBA')

    # ---- 主显示器屏幕 ----
    sw, sh = int(S * 0.50), int(S * 0.375)
    sx, sy = int(S * 0.155), int(S * 0.245)
    sr = int(S * 0.045)
    # 屏幕外发光
    d.rounded_rectangle([sx - 8, sy - 8, sx + sw + 8, sy + sh + 8],
                        radius=sr + 8, fill=(120, 200, 255, 40))
    # 屏幕白色面板
    d.rounded_rectangle([sx, sy, sx + sw, sy + sh], radius=sr,
                        fill=(244, 248, 255, 255))
    # 屏幕内浅蓝渐变玻璃
    inner = [sx + int(S*0.022), sy + int(S*0.022),
             sx + sw - int(S*0.022), sy + sh - int(S*0.022)]
    d.rounded_rectangle(inner, radius=int(S*0.03),
                        fill=(214, 228, 255, 255))
    # 屏幕里一条"内容"色带
    d.rounded_rectangle(
        [inner[0] + int(S*0.03), inner[1] + int(S*0.045),
         inner[2] - int(S*0.03), inner[1] + int(S*0.12)],
        radius=int(S*0.015), fill=(123, 92, 255, 210))
    d.rounded_rectangle(
        [inner[0] + int(S*0.03), inner[3] - int(S*0.115),
         inner[2] - int(S*0.10), inner[3] - int(S*0.045)],
        radius=int(S*0.015), fill=(90, 150, 245, 190))
    # 显示器支架
    cx = sx + sw // 2
    d.rounded_rectangle([cx - int(S*0.028), sy + sh,
                         cx + int(S*0.028), sy + sh + int(S*0.055)],
                        radius=int(S*0.012), fill=(226, 234, 250, 255))
    d.rounded_rectangle([cx - int(S*0.09), sy + sh + int(S*0.05),
                         cx + int(S*0.09), sy + sh + int(S*0.072)],
                        radius=int(S*0.011), fill=(226, 234, 250, 255))

    # ---- 无线投屏波纹（屏幕右上角向外扩散）----
    ox, oy = int(S * 0.70), int(S * 0.30)
    for i, r in enumerate([int(S*0.075), int(S*0.125), int(S*0.175)]):
        a = 235 - i * 55
        w = max(3, int(S * (0.018 - i * 0.002)))
        draw_arc(d, [ox - r, oy - r, ox + r, oy + r],
                 200, 340, (120, 230, 255, a), w)
    # 信号中心点
    d.ellipse([ox - int(S*0.022), oy - int(S*0.022),
               ox + int(S*0.022), oy + int(S*0.022)],
              fill=(180, 245, 255, 255))

    # ---- 悬浮小窗（右下角，体现"投屏悬浮窗"）----
    fw, fh = int(S * 0.255), int(S * 0.19)
    fx, fy = int(S * 0.575), int(S * 0.575)
    fr = int(S * 0.035)
    # 投影
    d.rounded_rectangle([fx + 10, fy + 14, fx + fw + 10, fy + fh + 14],
                        radius=fr, fill=(8, 6, 30, 90))
    # 悬浮窗面板
    d.rounded_rectangle([fx, fy, fx + fw, fy + fh], radius=fr,
                        fill=(250, 252, 255, 255),
                        outline=(150, 175, 255, 255), width=max(2, int(S*0.006)))
    # 悬浮窗标题栏
    d.rounded_rectangle([fx, fy, fx + fw, fy + int(S*0.045)], radius=fr,
                        fill=(123, 92, 255, 255))
    d.ellipse([fx + int(S*0.018), fy + int(S*0.014),
               fx + int(S*0.034), fy + int(S*0.030)], fill=(255, 220, 120, 255))
    # 悬浮窗内镜像箭头符号
    arrow_cx = fx + fw // 2
    arrow_cy = fy + fh // 2 + int(S*0.01)
    d.rounded_rectangle(
        [arrow_cx - int(S*0.055), arrow_cy - int(S*0.033),
         arrow_cx + int(S*0.055), arrow_cy + int(S*0.033)],
        radius=int(S*0.012), fill=(70, 110, 220, 255))
    # 箭头
    d.polygon(
        [(arrow_cx - int(S*0.022), arrow_cy - int(S*0.014)),
         (arrow_cx - int(S*0.002), arrow_cy),
         (arrow_cx - int(S*0.022), arrow_cy + int(S*0.014))],
        fill=(255, 255, 255, 255))
    d.polygon(
        [(arrow_cx + int(S*0.002), arrow_cy - int(S*0.014)),
         (arrow_cx + int(S*0.022), arrow_cy),
         (arrow_cx + int(S*0.002), arrow_cy + int(S*0.014))],
        fill=(255, 255, 255, 255))

    # 降采样到目标尺寸
    master = base.resize((OUT_MASTER, OUT_MASTER), Image.LANCZOS)
    return master


def export_sizes(master):
    out = os.path.join(BASE, 'out')
    os.makedirs(out, exist_ok=True)

    # iOS / App Store 全套尺寸
    ios = {
        'icon-1024.png': 1024,
        'icon-180.png': 180,   # iPhone @3x
        'icon-167.png': 167,   # iPad Pro @2x
        'icon-152.png': 152,   # iPad @2x
        'icon-120.png': 120,   # iPhone @2x
        'icon-87.png': 87,
        'icon-80.png': 80,
        'icon-76.png': 76,
        'icon-114.png': 114,  # iPhone 57@2x
        'icon-60.png': 60,
        'icon-57.png': 57,    # iPhone 老尺寸

        'icon-58.png': 58,
        'icon-40.png': 40,
        'icon-29.png': 29,
        'icon-20.png': 20,
    }
    for name, sz in ios.items():
        master.resize((sz, sz), Image.LANCZOS).save(os.path.join(out, name))

    # iOS AppIcon.appiconset/Contents.json：文件名中的数字即像素边长，
    # 必须与 size * scale 严格一致，且必须包含 ios-marketing 1024x1024。
    entries = [
        ('iphone', '20x20', '1x', 'icon-20.png'),
        ('iphone', '20x20', '2x', 'icon-40.png'),
        ('iphone', '20x20', '3x', 'icon-60.png'),
        ('iphone', '29x29', '1x', 'icon-29.png'),
        ('iphone', '29x29', '2x', 'icon-58.png'),
        ('iphone', '29x29', '3x', 'icon-87.png'),
        ('iphone', '40x40', '1x', 'icon-40.png'),
        ('iphone', '40x40', '2x', 'icon-80.png'),
        ('iphone', '40x40', '3x', 'icon-120.png'),
        ('iphone', '57x57', '1x', 'icon-57.png'),
        ('iphone', '57x57', '2x', 'icon-114.png'),
        ('iphone', '60x60', '2x', 'icon-120.png'),
        ('iphone', '60x60', '3x', 'icon-180.png'),
        ('ipad', '20x20', '1x', 'icon-20.png'),
        ('ipad', '20x20', '2x', 'icon-40.png'),
        ('ipad', '29x29', '1x', 'icon-29.png'),
        ('ipad', '29x29', '2x', 'icon-58.png'),
        ('ipad', '40x40', '1x', 'icon-40.png'),
        ('ipad', '40x40', '2x', 'icon-80.png'),
        ('ipad', '76x76', '1x', 'icon-76.png'),
        ('ipad', '76x76', '2x', 'icon-152.png'),
        ('ipad', '83.5x83.5', '2x', 'icon-167.png'),
        ('ios-marketing', '1024x1024', '1x', 'icon-1024.png'),
    ]
    images = []
    for idiom, size, scale, filename in entries:
        pt_w, pt_h = [float(v) for v in size.split('x')]
        factor = int(scale[0])
        expected = int(round(pt_w * factor))
        assert ios[filename] == expected, (filename, size, scale, ios[filename], expected)
        images.append({'filename': filename, 'idiom': idiom, 'size': size, 'scale': scale})
    contents = {'images': images, 'info': {'author': 'xcode', 'version': 1}}
    with open(os.path.join(out, 'AppIcon.contents.json'), 'w', encoding='utf-8') as f:
        json.dump(contents, f, indent=2, ensure_ascii=False)
        f.write('\n')

    # Windows .ico（多尺寸）
    ico_sizes = [16, 24, 32, 48, 64, 128, 256]
    master.save(os.path.join(out, 'app.ico'),
                format='ICO', sizes=[(s, s) for s in ico_sizes])

    # Flutter Android 密度
    android = {
        'mipmap-mdpi': 48, 'mipmap-hdpi': 72, 'mipmap-xhdpi': 96,
        'mipmap-xxhdpi': 144, 'mipmap-xxxhdpi': 192,
    }
    for folder, sz in android.items():
        fd = os.path.join(out, 'android', folder)
        os.makedirs(fd, exist_ok=True)
        master.resize((sz, sz), Image.LANCZOS).save(os.path.join(fd, 'ic_launcher.png'))

    print('图标已导出到:', out)
    for name in sorted(os.listdir(out)):
        p = os.path.join(out, name)
        if os.path.isfile(p):
            print('  ', name, os.path.getsize(p), 'bytes')


if __name__ == '__main__':
    m = build_master()
    m.save(os.path.join(BASE, 'master-1024.png'))
    export_sizes(m)
    print('主图:', os.path.join(BASE, 'master-1024.png'))
