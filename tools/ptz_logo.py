"""Draws the PTZ+ app logo (same family as the other suite logos) into AmaranPlus/Assets: python tools/amaran_logo.py"""
import math
import os
from PIL import Image, ImageDraw, ImageFilter

S = 1024
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.join(here, "..", "PtzPlus", "Assets")
A, B = (120, 215, 255), (30, 110, 220)   # sky -> deep blue; the app's accent is #4FC3F7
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
    """A PTZ camera: round head with a big lens, on a yoke and base."""
    p = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(p)
    d.rounded_rectangle((300, 270, 700, 640), radius=170, fill=WHITE)              # head
    d.ellipse((380, 340, 620, 580), fill=(0, 0, 0, 0))                            # lens ring cut out
    d.ellipse((430, 390, 570, 530), fill=WHITE)                                   # lens
    d.rounded_rectangle((455, 640, 545, 760), radius=20, fill=WHITE)              # neck
    d.rounded_rectangle((300, 750, 700, 830), radius=40, fill=WHITE)              # base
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
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "ptzplus_256.png"))
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "ptzplus.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
    print("logo written")
