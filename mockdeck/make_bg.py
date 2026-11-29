"""Sunset gradient backgrounds for the PPT+ mock deck (matches the PPT+ logo palette)."""
from PIL import Image, ImageDraw, ImageFilter

W, H = 1920, 1080
STOPS = [(0.0, (0xFF, 0x8A, 0x1F)), (0.45, (0xF2, 0x30, 0x6F)), (1.0, (0x5B, 0x35, 0xF0))]


def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))


def sunset(darken):
    small = Image.new("RGB", (192, 108))
    px = small.load()
    for y in range(108):
        for x in range(192):
            t = (x / 191 * 0.65 + y / 107 * 0.35)
            for i in range(len(STOPS) - 1):
                t0, c0 = STOPS[i]
                t1, c1 = STOPS[i + 1]
                if t0 <= t <= t1:
                    c = lerp(c0, c1, (t - t0) / (t1 - t0))
                    break
            px[x, y] = lerp(c, (11, 10, 18), darken)
    return small.resize((W, H), Image.BICUBIC)


def glow(img, cx, cy, r, color, alpha):
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(layer).ellipse([cx - r, cy - r, cx + r, cy + r], fill=color + (alpha,))
    layer = layer.filter(ImageFilter.GaussianBlur(r * 0.45))
    return Image.alpha_composite(img.convert("RGBA"), layer)


# Title / closing: vivid sunset, lightly darkened
title = sunset(0.35)
title = glow(title, int(W * 0.78), int(H * 0.25), 420, (255, 214, 10), 70)
title.convert("RGB").save("bg_title.png")

# Content: deep night with a faint sunset glow in one corner
content = sunset(0.88)
content = glow(content, int(W * 0.95), int(H * 0.05), 520, (242, 48, 111), 55)
content = glow(content, int(W * 0.05), int(H * 1.0), 480, (91, 53, 240), 45)
content.convert("RGB").save("bg_content.png")

# Section divider: mid-dark sunset
section = sunset(0.6)
section.convert("RGB").save("bg_section.png")
print("ok")
