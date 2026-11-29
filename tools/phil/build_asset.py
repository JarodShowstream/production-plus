"""
Builds CamPlus/Assets/phil_loop.zip (the PHIL dance loop for Placeholder+): 240 frames + music.

PHIL is a 3D model rendered in Blender (phil3d.py). The finished zip is committed to the repo, so normal
builds (and CI, which has no Blender) just use it. Re-render it with:

    python tools/phil/build_asset.py --render                 (needs Blender 5, numpy, pillow)
    python tools/phil/build_asset.py --render --frames DIR    (reuse frames already rendered by phil3d.py)
"""
import glob, json, os, subprocess, sys, zipfile
from PIL import Image, ImageDraw, ImageFont, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..", "..")
DST = os.path.join(ROOT, "CamPlus", "Assets", "phil_loop.zip")
ASSETS = os.path.join(ROOT, "CamPlus", "Assets")
W, H = 1280, 720

if "--render" not in sys.argv:
    if os.path.exists(DST): print("phil_loop.zip present"); sys.exit(0)
    sys.exit("phil_loop.zip is missing: run tools/phil/build_asset.py --render on a PC with Blender")

out = os.path.join(HERE, "out"); os.makedirs(out, exist_ok=True)
subprocess.run([sys.executable, os.path.join(HERE, "music.py"), os.path.join(out, "loop.wav")], check=True)
if "--frames" in sys.argv:
    raw = sys.argv[sys.argv.index("--frames") + 1]
else:
    blender = next(iter(sorted(glob.glob(r"C:\Program Files\Blender Foundation\Blender*\blender.exe"), reverse=True)), None)
    if not blender: sys.exit("Blender not found")
    raw = os.path.join(out, "blender"); os.makedirs(raw, exist_ok=True)
    subprocess.run([blender, "-b", "-P", os.path.join(HERE, "phil3d.py"), "--", os.path.abspath(raw)], check=True)

# branding as on the other placeholders (Placeholder+ top-left, Showstream bottom-right) and a soft bloom
app = Image.open(os.path.join(ASSETS, "placeholderplus_256.png")).convert("RGBA").resize((54, 54), Image.LANCZOS)
ss = Image.open(os.path.join(ASSETS, "showstream-white.png")).convert("RGBA")
ss = ss.resize((int(ss.width * 30 / ss.height), 30), Image.LANCZOS); ss.putalpha(ss.split()[3].point(lambda a: int(a * 0.75)))
try:
    f1 = ImageFont.truetype("C:/Windows/Fonts/bahnschrift.ttf", 26); f1.set_variation_by_name("SemiBold")
    f2 = ImageFont.truetype("C:/Windows/Fonts/bahnschrift.ttf", 15)
except Exception:
    f1 = f2 = ImageFont.load_default()
frames = sorted(glob.glob(os.path.join(raw, "f*.png")))
with zipfile.ZipFile(DST, "w", zipfile.ZIP_STORED) as z:
    z.writestr("loop.json", json.dumps({"fps": 30, "frames": len(frames), "width": W, "height": H, "sampleRate": 48000, "bpm": 120, "beats": 16}))
    for i, fp in enumerate(frames):
        im = Image.open(fp).convert("RGB")
        bloom = im.point(lambda v: min(255, max(0, v - 160) * 3)).filter(ImageFilter.GaussianBlur(12))
        base = im.convert("RGBA")
        base.alpha_composite(Image.merge("RGBA", (*bloom.split(), bloom.convert("L").point(lambda v: int(v * 0.4)))))
        base.alpha_composite(app, (28, 24))
        d = ImageDraw.Draw(base)
        d.text((94, 28), "PLACEHOLDER+", fill=(255, 255, 255, 235), font=f1)
        d.text((95, 60), "TEST LOOP · PHIL", fill=(200, 200, 215, 220), font=f2)
        base.alpha_composite(ss, (W - ss.width - 30, H - 56))
        p = os.path.join(out, f"f{i:03d}.jpg")
        base.convert("RGB").save(p, quality=84, subsampling=2)
        z.write(p, f"frames/f{i:03d}.jpg")
    z.write(os.path.join(out, "loop.wav"), "loop.wav")
print(f"{DST}: {len(frames)} frames, {os.path.getsize(DST) / 1e6:.1f} MB")
