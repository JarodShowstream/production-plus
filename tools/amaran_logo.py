"""Draws the Amaran+ app logo (same family as the other suite logos) into AmaranPlus/Assets: python tools/amaran_logo.py"""
import math
import os
from PIL import Image, ImageDraw, ImageFilter

S = 1024
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.join(here, "..", "AmaranPlus", "Assets")
A, B = (255, 214, 102), (255, 140, 40)   # warm amber -> orange; the app's accent is #FFC94D
WHITE = (255, 255, 255, 255)


def gradient(w, h, a, b):
    g = Image.new("RGBA", (w, h))
    px = g.load()
    for y in range(h):
        for x in range(w):
            t = (x + y) / (w + h - 2)
            px[x, y] = tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3)) + (255,)
    return g


def lamp():
    """A soft light: round face and rays fanning down-left, the way a key light throws."""
    p = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(p)
    cx, cy, r = 600, 430, 190
    d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=WHITE)
    for i in range(5):
        a = math.radians(160 + i * 22)   # rays from about 160 to 248 degrees
        x0, y0 = cx + math.cos(a) * (r + 60), cy - math.sin(a) * (r + 60)
        x1, y1 = cx + math.cos(a) * (r + 230), cy - math.sin(a) * (r + 230)
        d.line((x0, y0, x1, y1), fill=WHITE, width=54)
        for x, y in ((x0, y0), (x1, y1)):
            d.ellipse((x - 27, y - 27, x + 27, y + 27), fill=WHITE)
    return p


def logo():
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((40, 40, S - 40, S - 40), radius=220, fill=255)
    tile = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    tile.paste(gradient(S, S, A, B), (0, 0), mask)
    glyph = lamp()
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    shadow.paste((0, 0, 0, 70), (0, 0), glyph.split()[3])
    layer = Image.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(14)).transform((S, S), Image.AFFINE, (1, 0, -6, 0, 1, -10)), glyph)
    clipped = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    clipped.paste(layer, (0, 0), Image.composite(layer.split()[3], Image.new("L", (S, S), 0), mask))
    img = Image.alpha_composite(tile, clipped)
    d = ImageDraw.Draw(img)   # plus, top right, white like the others
    d.rounded_rectangle((782, 110, 838, 330), radius=22, fill=WHITE)
    d.rounded_rectangle((700, 192, 920, 248), radius=22, fill=WHITE)
    return img


if __name__ == "__main__":
    img = logo()
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "amaranplus_256.png"))
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "amaranplus.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
    print("logo written")
