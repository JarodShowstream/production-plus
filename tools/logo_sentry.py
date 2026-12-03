"""Draws the Sentry+ logo (armoured watchdog, gold on black, same family as the other suite logos) into ProductionPlus/Assets."""
import math
import os
from PIL import Image, ImageDraw, ImageFilter, ImageFont

K = 2                      # supersampling
S = 1024
C = 512                    # everything is mirrored around this axis
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.join(here, "..", "ProductionPlus", "Assets")
LIGHT, SHADE, BLACK = (250, 220, 30, 255), (214, 158, 0, 255), (16, 17, 19, 255)


def layer():
    return Image.new("RGBA", (S * K, S * K), (0, 0, 0, 0))


def sc(pts):
    return [(x * K, y * K) for x, y in pts]


def box(*b):
    return tuple(v * K for v in b)


def octagon(r, cy=C):
    return sc([(C + r * math.cos(math.radians(22.5 + 45 * i)), cy + r * math.sin(math.radians(22.5 + 45 * i))) for i in range(8)])


def logo(text):
    """text: "SENTRY", or "S" for the small icon sizes where a word would blur."""
    word = len(text) > 1
    h = Image.linear_gradient("L").resize((S * K, S * K))
    grad = Image.blend(h, h.transpose(Image.ROTATE_90), 0.5)
    tile = Image.composite(Image.new("RGBA", grad.size, (232, 152, 0, 255)), Image.new("RGBA", grad.size, (255, 206, 20, 255)), grad)
    mask = Image.new("L", grad.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle(box(40, 40, S - 40, S - 40), radius=220 * K, fill=255)
    img = layer()
    img.paste(tile, (0, 0), mask)

    # armour plate
    d = ImageDraw.Draw(img)
    d.polygon(octagon(424), fill=BLACK)

    art = layer()
    d = ImageDraw.Draw(art)
    u = 0.78                                            # head scale
    X = lambda x: x * u
    Y = lambda y: 404 + (y - 506) * u
    for s in (-1, 1):
        p = lambda pts: sc([(C + s * X(x), Y(y)) for x, y in pts])
        # (distance from the axis, height) in head units
        d.polygon(p([(0, 372), (82, 352), (194, 196), (226, 420), (212, 520), (166, 610), (102, 668), (84, 760), (46, 806), (0, 816)]), fill=LIGHT)
        # armour facets: outer cheek, ear edge and muzzle side
        d.polygon(p([(194, 196), (226, 420), (212, 520), (166, 610), (102, 668), (138, 566), (186, 440)]), fill=SHADE)
        d.polygon(p([(102, 668), (84, 760), (46, 806), (0, 816), (0, 790), (46, 752), (62, 676)]), fill=SHADE)
        d.polygon(p([(176, 278), (120, 368), (186, 420)]), fill=BLACK)                    # inner ear
        d.polygon(p([(164, 468), (44, 534), (62, 558), (126, 546)]), fill=BLACK)          # eye
        d.line(p([(30, 392), (22, 470)]), fill=BLACK, width=9 * K)                        # helmet seams
        d.polygon(p([(0, 676), (56, 676), (36, 722), (0, 744)]), fill=BLACK)              # nose
        # rank chevrons as the collar
        for i in range(2 if word else 1):
            o = i * 38                                  # the inner edge stays clear of the chin all the way round
            q = lambda pts: sc([(C + s * x, y) for x, y in pts])
            d.polygon(q([(196, 560 + o), (196, 588 + o), (0, 706 + o), (0, 678 + o)]), fill=SHADE if i else LIGHT)
    d.line(sc([(C, Y(736)), (C, Y(782))]), fill=BLACK, width=12 * K)

    # dog tag: chamfered plate, stencil letters
    top, bottom, w, cut = (766, 858, 196, 26) if word else (728, 884, 100, 32)
    # black gap so the tag reads as a separate plate
    g = 14
    d.polygon(sc([(C - w - g, top - g), (C + w + g, top - g), (C + w + g, bottom), (C - w - g, bottom)]), fill=BLACK)
    d.polygon(sc([(C - w + cut, top), (C + w - cut, top), (C + w, top + cut), (C + w, bottom - cut), (C + w - cut, bottom),
                  (C - w + cut, bottom), (C - w, bottom - cut), (C - w, top + cut)]), fill=LIGHT)
    font = ImageFont.truetype("STENCIL.TTF", (88 if word else 176) * K)
    assert font.getlength(text) < (2 * w - 24) * K, "tag text too wide"
    l, t, r, b = d.textbbox((0, 0), text, font=font)     # centre on the ink, not the font metrics
    d.text((C * K - (l + r) / 2, (top + bottom) / 2 * K - (t + b) / 2), text, font=font, fill=BLACK)

    plate = Image.new("L", grad.size, 0)
    ImageDraw.Draw(plate).polygon(octagon(424), fill=255)
    glow = Image.new("RGBA", grad.size, LIGHT)
    lit = art.convert("L").point(lambda v: 255 if v > 90 else 0)
    glow.putalpha(lit.filter(ImageFilter.GaussianBlur(14 * K)).point(lambda v: int(v * 0.32)))
    img = Image.composite(Image.alpha_composite(Image.alpha_composite(img, glow), art), img, plate)

    # plus badge, top right (as on the other logos)
    shadow = layer()
    ImageDraw.Draw(shadow).ellipse(box(690, 90, 930, 330), fill=(0, 0, 0, 90))
    img = Image.alpha_composite(img, shadow.filter(ImageFilter.GaussianBlur(12 * K)))
    d = ImageDraw.Draw(img)
    d.ellipse(box(680, 80, 920, 320), fill=(255, 255, 255, 255))
    d.rounded_rectangle(box(782, 120, 818, 280), radius=14 * K, fill=BLACK)
    d.rounded_rectangle(box(720, 182, 880, 218), radius=14 * K, fill=BLACK)
    return img.resize((S, S), Image.LANCZOS)


big, small = logo("SENTRY"), logo("S")
big.save(os.path.join(out, "sentryplus_1024.png"))
big.resize((256, 256), Image.LANCZOS).save(os.path.join(out, "sentryplus_256.png"))
sizes = [16, 24, 32, 48, 64, 128, 256]
frames = [(small if n <= 64 else big).resize((n, n), Image.LANCZOS) for n in sizes]
frames[-1].save(os.path.join(out, "sentryplus.ico"), sizes=[(n, n) for n in sizes], append_images=frames[:-1])
print("logo written")
