"""
PHIL dance loop for Placeholder+.
Renders 240 frames (8 s at 30 fps = 4 bars at 120 BPM) of PHIL dancing in a virtual studio. Everything is a
periodic function of the loop phase, so frame 240 would be frame 0: the loop is seamless.

    python render.py [out_dir] [--preview]
"""
import math, os, sys, json
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageChops

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].startswith("--") else os.path.join(HERE, "out", "frames")
PREVIEW = "--preview" in sys.argv
W, H, FPS, BEATS, BPM = 1280, 720, 30, 16, 120
N = int(FPS * BEATS * 60 / BPM)          # 240
CUT = os.path.join(HERE, "phil_cut.png")
ASSETS = os.path.join(HERE, "..", "..", "CamPlus", "Assets")
TAU = 2 * math.pi

# ------------------------------------------------------------------ the puppet
# source rectangles (in PHIL.png pixels) and the joint each part turns about
SCALE = 0.40
src = Image.open(CUT).convert("RGBA")
PARTS = {
    #  name        box (x0, y0, x1, y1)        pivot (x, y)   parent        z
    "thighL":   ((672, 1552, 808, 1802), (740, 1580), "pelvis", 1),
    "shinL":    ((676, 1790, 804, 2052), (740, 1812), "thighL", 1),
    "footL":    ((622, 2010, 818, 2166), (742, 2034), "shinL", 2),
    "thighR":   ((884, 1552, 1012, 1806), (950, 1582), "pelvis", 1),
    "shinR":    ((892, 1796, 1008, 2048), (950, 1816), "thighR", 1),
    "footR":    ((882, 2012, 1030, 2166), (952, 2036), "shinR", 2),
    "uarmL":    ((520, 1205, 612, 1428), (582, 1248), "torso", 0),
    "farmL":    ((518, 1410, 612, 1602), (572, 1428), "uarmL", 0),
    "handL":    ((508, 1592, 604, 1740), (560, 1602), "farmL", 0),
    "uarmR":    ((1036, 1190, 1162, 1436), (1086, 1250), "torso", 0),
    "farmR":    ((1070, 1420, 1168, 1618), (1120, 1438), "uarmR", 0),
    "handR":    ((1050, 1600, 1170, 1758), (1124, 1614), "farmR", 0),
    "pelvis":   ((690, 1530, 1012, 1640), (850, 1580), "torso", 3),
    "torso":    ((592, 1150, 1082, 1548), (850, 1590), None, 4),
    "head":     ((648, 830, 1042, 1166), (846, 1160), "torso", 5),
}
ORDER = sorted(PARTS, key=lambda k: PARTS[k][3])   # back to front: arms, legs, feet, pelvis, torso, head

def crop_part(box):
    im = src.crop(box)
    return im.resize((max(1, round(im.width * SCALE)), max(1, round(im.height * SCALE))), Image.LANCZOS)

PART_IMG = {k: crop_part(v[0]) for k, v in PARTS.items()}

# PHIL's screen: replace the printed face with animated ones
SCREEN = (786, 914, 970, 1064)        # inner screen, source px
def make_face(kind):
    head = src.crop(PARTS["head"][0]).copy()
    ox, oy = PARTS["head"][0][0], PARTS["head"][0][1]
    d = ImageDraw.Draw(head)
    x0, y0, x1, y1 = SCREEN[0] - ox, SCREEN[1] - oy, SCREEN[2] - ox, SCREEN[3] - oy
    d.rounded_rectangle([x0, y0, x1, y1], radius=10, fill=(30, 30, 32, 255))
    glow = Image.new("RGBA", head.size, (0, 0, 0, 0)); g = ImageDraw.Draw(glow)
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    ex, ey, w = 46, -16, (255, 255, 255, 255)
    if kind == "smile":
        for sx in (-1, 1): g.ellipse([cx + sx * ex - 9, cy + ey - 15, cx + sx * ex + 9, cy + ey + 15], fill=w)
        g.arc([cx - 34, cy - 10, cx + 34, cy + 34], 20, 160, fill=w, width=9)
    elif kind == "blink":
        for sx in (-1, 1): g.rounded_rectangle([cx + sx * ex - 13, cy + ey - 3, cx + sx * ex + 13, cy + ey + 4], radius=3, fill=w)
        g.arc([cx - 34, cy - 10, cx + 34, cy + 34], 20, 160, fill=w, width=9)
    elif kind == "happy":     # ^ ^ and a big grin
        for sx in (-1, 1):
            g.line([(cx + sx * ex - 16, cy + ey + 8), (cx + sx * ex, cy + ey - 10), (cx + sx * ex + 16, cy + ey + 8)], fill=w, width=9, joint="curve")
        g.chord([cx - 36, cy - 8, cx + 36, cy + 40], 0, 180, fill=w)
    elif kind == "wink":
        g.ellipse([cx - ex - 9, cy + ey - 15, cx - ex + 9, cy + ey + 15], fill=w)
        g.line([(cx + ex - 16, cy + ey + 6), (cx + ex, cy + ey - 8), (cx + ex + 16, cy + ey + 6)], fill=w, width=9, joint="curve")
        g.arc([cx - 34, cy - 10, cx + 34, cy + 34], 20, 160, fill=w, width=9)
    soft = glow.filter(ImageFilter.GaussianBlur(7))
    head.alpha_composite(soft); head.alpha_composite(soft); head.alpha_composite(glow)
    return head.resize((round(head.width * SCALE), round(head.height * SCALE)), Image.LANCZOS)

FACES = {k: make_face(k) for k in ("smile", "blink", "happy", "wink")}

# ------------------------------------------------------------------ choreography
# Angles in degrees (positive = clockwise on screen). Keyframes per beat over the 16-beat loop;
# periodic Catmull-Rom between them, so the motion is smooth and wraps cleanly.
def cyc(keys, b):
    """keys: list of 16 values (one per beat) or (beat, value) pairs; periodic smooth interpolation."""
    if isinstance(keys[0], tuple):
        pts = sorted(keys)
    else:
        pts = [(i, v) for i, v in enumerate(keys)]
    n = len(pts); b = b % BEATS
    for i in range(n):
        t0, v0 = pts[i]; t1, v1 = pts[(i + 1) % n]
        if t1 <= t0: t1 += BEATS
        bb = b if b >= t0 else b + BEATS
        if t0 <= bb < t1:
            u = (bb - t0) / (t1 - t0)
            vm = pts[(i - 1) % n][1]; vp = pts[(i + 2) % n][1]
            u2, u3 = u * u, u * u * u
            return 0.5 * ((2 * v0) + (-vm + v1) * u + (2 * vm - 5 * v0 + 4 * v1 - vp) * u2 + (-vm + 3 * v0 - 3 * v1 + vp) * u3)
    return pts[0][1]

def pose(b):
    """Joint angles and body offsets at beat position b (0..16)."""
    beat_phase = b % 1.0
    bounce = abs(math.sin(math.pi * b))                     # up on every beat
    p = {}
    # bars 1-4 (beats 0-3): groove, arms swinging; 4-7: raise the roof; 8-11: disco point; 12-15: wave
    p["sway"] = cyc([-14, 14, -14, 14,  0, 0, 0, 0,  -26, 26, -26, 26,  -10, 10, -10, 10], b)
    p["bob"] = -10 * bounce + 4
    p["tilt"] = cyc([-4, 4, -4, 4,  -2, 2, -2, 2,  -6, 6, -6, 6,  -3, 3, -3, 3], b)
    p["head"] = cyc([-8, 8, -8, 8,  -10, 10, -10, 10,  6, -6, 6, -6,  -10, 10, -10, 10], b) + 4 * math.sin(TAU * b)
    # shoulders: 0 = arm hanging; +ve swings the left arm out to the left (clockwise for L = out), mirrored for R
    p["uarmL"] = cyc([25, -10, 25, -10,  135, 150, 135, 150,  135, 20, 135, 20,  95, 95, 95, 95], b)
    p["farmL"] = cyc([-25, -35, -25, -35,  -60, -20, -60, -20,  0, -60, 0, -60,  -50, 40, -50, 40], b)
    p["uarmR"] = cyc([10, -25, 10, -25,  -150, -135, -150, -135,  -20, -135, -20, -135,  -95, -95, -95, -95], b)
    p["farmR"] = cyc([35, 25, 35, 25,  60, 20, 60, 20,  60, 0, 60, 0,  -40, 50, -40, 50], b)
    p["handL"] = 12 * math.sin(TAU * b / 2); p["handR"] = -12 * math.sin(TAU * b / 2)
    # legs: a step to the side and back, knees "bending" read as a small counter-rotation
    p["thighL"] = cyc([4, 10, 4, 10,  6, 6, 6, 6,  14, 2, 14, 2,  4, 10, 4, 10], b) - 3 * bounce
    p["shinL"] = -p["thighL"] * 0.6
    p["thighR"] = cyc([-10, -4, -10, -4,  -6, -6, -6, -6,  -2, -14, -2, -14,  -10, -4, -10, -4], b) + 3 * bounce
    p["shinR"] = -p["thighR"] * 0.6
    p["footL"] = -p["thighL"] - p["shinL"]; p["footR"] = -p["thighR"] - p["shinR"]
    p["pelvis"] = 0; p["torso"] = 0
    # face
    if 4 <= b % 16 < 8: p["face"] = "happy"
    elif 13.0 <= b % 16 < 13.5: p["face"] = "wink"
    elif (2.75 <= b % 16 < 2.95) or (10.75 <= b % 16 < 10.95): p["face"] = "blink"
    else: p["face"] = "smile"
    p["bounce"] = bounce
    return p

# ------------------------------------------------------------------ puppet drawing
def rot(v, deg):
    r = math.radians(deg); c, s = math.cos(r), math.sin(r)
    return (v[0] * c - v[1] * s, v[0] * s + v[1] * c)

def draw_phil(canvas, p, origin):
    """origin = screen position of the torso pivot (hips). Returns the list of (img, pos) placed."""
    world = {}   # part -> (pivot screen pos, accumulated angle)
    tor_ang = p["tilt"]
    world["torso"] = (origin, tor_ang)
    def place(name):
        if name in world: return world[name]
        box, piv, parent, _ = PARTS[name]
        ppos, pang = place(parent)
        ppiv = PARTS[parent][1]
        off = rot(((piv[0] - ppiv[0]) * SCALE, (piv[1] - ppiv[1]) * SCALE), pang)
        pos = (ppos[0] + off[0], ppos[1] + off[1])
        ang = pang + p.get(name, 0)
        world[name] = (pos, ang)
        return world[name]
    for k in PARTS: place(k)
    for name in ORDER:
        box, piv, _, _ = PARTS[name]
        img = FACES[p["face"]] if name == "head" else PART_IMG[name]
        pos, ang = world[name]
        # rotate the part about its pivot: put the pivot at the centre of a padded canvas first
        px, py = (piv[0] - box[0]) * SCALE, (piv[1] - box[1]) * SCALE
        R = int(math.hypot(max(px, img.width - px), max(py, img.height - py))) + 2
        pad = Image.new("RGBA", (2 * R, 2 * R), (0, 0, 0, 0))
        pad.paste(img, (int(round(R - px)), int(round(R - py))))
        if abs(ang) > 0.05: pad = pad.rotate(-ang, resample=Image.BICUBIC, center=(R, R))
        canvas.alpha_composite(pad, (int(round(pos[0] - R)), int(round(pos[1] - R))))
        if name.startswith("uarm"):      # shoulder ball over the seam
            pass
    return world

# ------------------------------------------------------------------ the virtual set
YY, XX = np.mgrid[0:H, 0:W].astype(np.float32)
HORIZON = 470.0
logo_ss = Image.open(os.path.join(ASSETS, "showstream-white.png")).convert("RGBA")
logo_app = Image.open(os.path.join(ASSETS, "placeholderplus_256.png")).convert("RGBA")
_lg = Image.open(os.path.join(ASSETS, "showstream-white.png")).convert("RGBA")
_lg = _lg.resize((int(_lg.width * 150 / _lg.height), 150), Image.LANCZOS)
_lc = Image.new("L", (W, H), 0); _lc.paste(_lg.split()[3], (int(640 - _lg.width / 2), 175))
LOGO_A = np.asarray(_lc).astype(np.float32) / 255.0 * 0.5
PALETTE = np.array([[242, 48, 111], [59, 91, 255], [19, 181, 122], [255, 138, 31]], np.float32) / 255.0

def lerp_palette(u):
    u = u % 1.0 * 4; i = np.floor(u).astype(int) % 4; f = (u - np.floor(u))[..., None]
    return PALETTE[i] * (1 - f) + PALETTE[(i + 1) % 4] * f

def background(phase):
    """phase 0..1 over the loop. Returns float RGB H×W×3 in 0..1."""
    img = np.zeros((H, W, 3), np.float32)
    # back wall: dark studio blue-violet
    wall = np.clip(1 - YY / HORIZON, 0, 1)[..., None]
    img[:] = np.array([0.02, 0.02, 0.06]) + wall * np.array([0.06, 0.03, 0.12])
    # LED wall: a big rounded screen behind PHIL with slow flowing colour bands
    lx0, lx1, ly0, ly1 = 250, 1030, 70, 430
    inside = (XX > lx0) & (XX < lx1) & (YY > ly0) & (YY < ly1)
    u = (XX - lx0) / (lx1 - lx0); v = (YY - ly0) / (ly1 - ly0)
    flow = 0.5 * np.sin(TAU * (u * 1.5 - phase * 2) + np.sin(TAU * (v + phase)) * 1.2) + 0.5
    col = lerp_palette(u * 0.6 + v * 0.3 + phase)
    led = col * (0.35 + 0.45 * flow[..., None])
    # LED pixel grid texture
    grid = ((XX.astype(int) % 6) > 0) & ((YY.astype(int) % 6) > 0)
    led *= np.where(grid, 1.0, 0.55)[..., None]
    img = np.where(inside[..., None], led * 0.75, img)
    # Showstream logo on the LED wall
    img = np.where((LOGO_A > 0)[..., None] & inside[..., None], img * (1 - LOGO_A[..., None] * 0.55) + LOGO_A[..., None] * 0.55, img)
    # wall frame glow
    edge = inside & ((XX < lx0 + 4) | (XX > lx1 - 4) | (YY < ly0 + 4) | (YY > ly1 - 4))
    img[edge] = img[edge] * 0.5 + 0.35
    # side pillars of light (left/right), pulsing on the beat
    beat = (phase * BEATS) % 1.0
    pulse = math.exp(-beat * 5.0)
    for cx, k in ((120, 0), (1160, 2)):
        d = np.abs(XX - cx)
        pil = np.exp(-(d / 22.0) ** 2) * (YY < HORIZON)
        img += pil[..., None] * PALETTE[k] * (0.35 + 0.5 * pulse)
    # floor: glossy, perspective grid scrolling toward camera (8 cells per loop → seamless)
    floor = YY >= HORIZON
    depth = np.where(floor, 220.0 / np.maximum(YY - HORIZON + 8, 1), 0)
    gz = (depth * 4 + phase * 8) % 1.0
    gx = ((XX - W / 2) * depth / 60.0) % 1.0
    lines = (np.minimum(gz, 1 - gz) < 0.04 * (1 + 0.0 * depth)) | (np.minimum(gx, 1 - gx) < 0.03)
    fl = np.array([0.03, 0.03, 0.07]) + np.where(lines, 1, 0)[..., None] * lerp_palette(gx * 0.0 + phase + 0.25) * 0.35
    fade = np.clip((YY - HORIZON) / (H - HORIZON), 0, 1)[..., None]
    img = np.where(floor[..., None], fl * (0.35 + 0.65 * fade), img)
    # moving spotlights from the top: soft cones sweeping across the set
    for i, (base_x, col_i, speed) in enumerate(((330, 0, 1), (640, 1, -2), (950, 3, 1))):
        ang = 0.35 * math.sin(TAU * (phase * speed) + i * 1.7)
        dx = XX - (base_x + math.tan(ang) * YY)
        width = 30 + YY * 0.16
        cone = np.exp(-(dx / width) ** 2) * np.clip(YY / 300, 0, 1) * (YY < HORIZON + 160)
        img += cone[..., None] * PALETTE[col_i] * 0.22
    # spotlight pool on the floor under PHIL
    pool = np.exp(-(((XX - W / 2) / 260) ** 2 + ((YY - 640) / 40) ** 2))
    img += pool[..., None] * np.array([1.0, 0.95, 0.9]) * (0.22 + 0.12 * pulse)
    # sparkles drifting up (positions wrap with the loop)
    rng = np.random.default_rng(7)
    for _ in range(60):
        x0 = rng.uniform(0, W); y0 = rng.uniform(0, H); sp = rng.integers(1, 3); sz = rng.uniform(1.0, 2.6)
        y = (y0 - phase * sp * H) % H
        x = x0 + 12 * math.sin(TAU * (phase * 2 + x0 / 97))
        tw = 0.5 + 0.5 * math.sin(TAU * (phase * 4 * sp + y0))
        ys, xs = int(y), int(x)
        if 2 <= ys < H - 2 and 2 <= xs < W - 2:
            img[ys - 1:ys + 2, xs - 1:xs + 2] += 0.5 * tw * sz / 2.6
    return img

def to_img(f):
    return Image.fromarray((np.clip(f, 0, 1) * 255).astype(np.uint8), "RGB")

# ------------------------------------------------------------------ compose
def frame(i):
    phase = i / N
    b = phase * BEATS
    p = pose(b)
    bg = background(phase)
    base = to_img(bg).convert("RGBA")
    # PHIL on his own layer (also used for the floor reflection and shadow)
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    hips = (W / 2 + p["sway"], 405 + p["bob"])
    draw_phil(layer, p, hips)
    # floor contact: shadow + reflection
    feet_y = 405 + (2166 - 1590) * SCALE
    sh = Image.new("L", (W, H), 0)
    ImageDraw.Draw(sh).ellipse([W / 2 - 130 + p["sway"] * 0.5, feet_y - 14, W / 2 + 130 + p["sway"] * 0.5, feet_y + 14], fill=int(150 - 40 * p["bounce"]))
    sh = sh.filter(ImageFilter.GaussianBlur(10))
    base.paste((0, 0, 0, 255), (0, 0), sh)
    refl = layer.transpose(Image.FLIP_TOP_BOTTOM)
    off = int(2 * feet_y - H) + 2
    ra = refl.split()[3].point(lambda a: int(a * 0.22))
    refl.putalpha(ra)
    rcan = Image.new("RGBA", (W, H), (0, 0, 0, 0)); rcan.paste(refl, (0, off))
    # fade the reflection out with distance below the feet
    grad = Image.linear_gradient("L").resize((W, H)).point(lambda v: 255 - v)
    mask = Image.new("L", (W, H), 0); mask.paste(grad.crop((0, 0, W, H - int(feet_y))).resize((W, H - int(feet_y))), (0, int(feet_y)))
    rcan.putalpha(ImageChops.multiply(rcan.split()[3], mask))
    base.alpha_composite(rcan)
    # backlight halo and coloured rim light, so the black robot reads against the dark set
    a = layer.split()[3]
    rim_col = tuple(int(v * 255) for v in lerp_palette(np.array(phase + 0.15)))
    halo = a.filter(ImageFilter.GaussianBlur(30)).point(lambda v: int(v * 0.42))
    base.alpha_composite(Image.merge("RGBA", (*Image.new("RGB", (W, H), rim_col).split(), halo)))
    base.alpha_composite(layer)
    solid = a.point(lambda v: 255 if v > 140 else 0)
    edge = ImageChops.subtract(solid, solid.filter(ImageFilter.MinFilter(5))).filter(ImageFilter.GaussianBlur(1.8))
    edge = ImageChops.multiply(edge, a).point(lambda v: int(v * 0.55))
    base.alpha_composite(Image.merge("RGBA", (*Image.new("RGB", (W, H), tuple(min(255, int(c2 * 0.6 + 110)) for c2 in rim_col)).split(), edge)))
    # brand bug: Placeholder+ logo top-left, Showstream bottom-right, as on the other placeholders
    app = logo_app.resize((54, 54), Image.LANCZOS)
    base.alpha_composite(app, (28, 24))
    d = ImageDraw.Draw(base)
    try:
        from PIL import ImageFont
        f1 = ImageFont.truetype("C:/Windows/Fonts/bahnschrift.ttf", 26); f1.set_variation_by_name("SemiBold")
        f2 = ImageFont.truetype("C:/Windows/Fonts/bahnschrift.ttf", 15)
    except Exception:
        f1 = f2 = None
    d.text((94, 28), "PLACEHOLDER+", fill=(255, 255, 255, 235), font=f1)
    d.text((95, 60), "TEST LOOP · PHIL", fill=(200, 200, 215, 220), font=f2)
    ss = logo_ss.resize((int(logo_ss.width * 30 / logo_ss.height), 30), Image.LANCZOS)
    ss.putalpha(ss.split()[3].point(lambda a: int(a * 0.75)))
    base.alpha_composite(ss, (W - ss.width - 30, H - 30 - 26))
    return base.convert("RGB")

if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    idx = [0, 30, 75, 120, 150, 195, 225, 239] if PREVIEW else range(N)
    for i in idx:
        frame(i).save(os.path.join(OUT, f"f{i:03d}.jpg"), quality=82, subsampling=2)
        if i % 30 == 0: print("frame", i, flush=True)
    if PREVIEW:
        ims = [Image.open(os.path.join(OUT, f"f{i:03d}.jpg")).resize((640, 360)) for i in idx]
        sheet = Image.new("RGB", (1280, 360 * 4))
        for k, im in enumerate(ims): sheet.paste(im, ((k % 2) * 640, (k // 2) * 360))
        sheet.save(os.path.join(HERE, "out", "sheet.jpg"), quality=85)
