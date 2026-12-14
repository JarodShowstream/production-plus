"""Draws the Cables+ app logo (same family as the other suite logos) into CablesPlus/Assets: python tools/cables_logo.py"""
import os
from PIL import Image, ImageDraw, ImageFilter

S = 1024
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.join(here, "..", "CablesPlus", "Assets")
A, B = (255, 112, 67), (214, 22, 72)   # coral -> crimson; the app's accent is #FF4E5B
DARK = (176, 18, 58, 255)
WHITE = (255, 255, 255, 255)


def gradient(w, h, a, b):
    g = Image.new("RGBA", (w, h))
    px = g.load()
    for y in range(h):
        for x in range(w):
            t = (x + y) / (w + h - 2)
            px[x, y] = tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3)) + (255,)
    return g


def plug():
    """A jack plug on its cable, pointing right, on a double-size canvas so the cable still leaves the tile after rotating."""
    p = Image.new("RGBA", (2 * S, 2 * S), (0, 0, 0, 0))
    d = ImageDraw.Draw(p)

    def box(x0, y0, x1, y1):   # coordinates as on the 1024 tile
        return (x0 + S // 2, y0 + S // 2, x1 + S // 2, y1 + S // 2)

    d.rounded_rectangle(box(-500, 457, 330, 567), radius=55, fill=WHITE)                       # cable
    d.polygon([(x + S // 2, y + S // 2) for x, y in ((300, 452), (400, 412), (400, 612), (300, 572))], fill=WHITE)   # strain relief
    d.rounded_rectangle(box(380, 352, 650, 672), radius=60, fill=WHITE)                        # body
    for x in (452, 515, 578):
        d.rounded_rectangle(box(x - 13, 395, x + 13, 629), radius=13, fill=DARK)               # grip grooves
    d.rectangle(box(646, 412, 704, 612), fill=WHITE)                                           # collar
    d.rectangle(box(700, 464, 910, 560), fill=WHITE)                                           # shaft
    for x in (760, 842):
        d.rectangle(box(x, 458, x + 22, 566), fill=DARK)                                       # insulator rings
    d.ellipse(box(860, 464, 966, 560), fill=WHITE)                                             # tip
    return p


def logo():
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle((40, 40, S - 40, S - 40), radius=220, fill=255)
    tile = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    tile.paste(gradient(S, S, A, B), (0, 0), mask)
    glyph = plug().rotate(135, resample=Image.BICUBIC, center=(S, S), translate=(-20, 10)).crop((S // 2, S // 2, S // 2 + S, S // 2 + S))
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    shadow.paste((0, 0, 0, 70), (0, 0), glyph.split()[3])
    layer = Image.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(14)).transform((S, S), Image.AFFINE, (1, 0, -6, 0, 1, -10)), glyph)
    clipped = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    clipped.paste(layer, (0, 0), Image.composite(layer.split()[3], Image.new("L", (S, S), 0), mask))
    img = Image.alpha_composite(tile, clipped)
    # plus, top right, white like Timer+'s
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((782, 110, 838, 330), radius=22, fill=WHITE)
    d.rounded_rectangle((700, 192, 920, 248), radius=22, fill=WHITE)
    return img


if __name__ == "__main__":
    img = logo()
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "cablesplus_256.png"))
    img.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "cablesplus.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
    print("logo written")
