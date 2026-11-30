"""Draws the Captions+ app logo (same family as the other suite logos) into CaptionsPlus/Assets."""
import os
from PIL import Image, ImageDraw, ImageFilter

S = 1024
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.join(here, "..", "CaptionsPlus", "Assets")


def gradient(w, h, a, b):
    g = Image.new("RGBA", (w, h))
    px = g.load()
    for y in range(h):
        for x in range(w):
            t = (x + y) / (w + h - 2)
            px[x, y] = tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3)) + (255,)
    return g


def logo():
    base = gradient(S, S, (34, 211, 238), (37, 99, 235))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((40, 40, S - 40, S - 40), radius=220, fill=255)
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    img.paste(base, (0, 0), mask)
    d = ImageDraw.Draw(img)
    # speech bubble with caption lines
    d.rounded_rectangle((190, 260, 834, 700), radius=90, fill=(255, 255, 255, 255))
    d.polygon([(300, 690), (300, 840), (450, 690)], fill=(255, 255, 255, 255))
    blue = (37, 99, 235, 255)
    d.rounded_rectangle((280, 380, 744, 430), radius=25, fill=blue)
    d.rounded_rectangle((280, 500, 640, 550), radius=25, fill=(14, 165, 233, 255))
    # plus badge, top right
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).ellipse((690, 90, 930, 330), fill=(0, 0, 0, 90))
    img = Image.alpha_composite(img, shadow.filter(ImageFilter.GaussianBlur(12)))
    d = ImageDraw.Draw(img)
    d.ellipse((680, 80, 920, 320), fill=(255, 255, 255, 255))
    d.rounded_rectangle((782, 120, 818, 280), radius=14, fill=blue)
    d.rounded_rectangle((720, 182, 880, 218), radius=14, fill=blue)
    return img


img = logo()
img.save(os.path.join(out, "captionsplus_1024.png"))
for n in (256, 192, 72):
    img.resize((n, n), Image.LANCZOS).save(os.path.join(out, f"captionsplus_{n}.png"))
img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "captionsplus.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
print("logo written")
