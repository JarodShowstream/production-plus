"""
Builds CamPlus/Assets/phil_loop.zip (PHIL dance loop frames + music) for Placeholder+.
Skips the work when the zip is newer than the scripts and the cut-out. Needs: numpy, pillow.

    python tools/phil/build_asset.py [--force]
"""
import json, os, subprocess, sys, zipfile
HERE = os.path.dirname(os.path.abspath(__file__))
DST = os.path.join(HERE, "..", "..", "CamPlus", "Assets", "phil_loop.zip")
SRC = [os.path.join(HERE, f) for f in ("render.py", "music.py", "phil_cut.png", "build_asset.py")]
if os.path.exists(DST) and "--force" not in sys.argv and os.path.getmtime(DST) > max(os.path.getmtime(f) for f in SRC):
    print("phil_loop.zip is up to date"); sys.exit(0)
out = os.path.join(HERE, "out"); frames = os.path.join(out, "frames")
os.makedirs(frames, exist_ok=True)
for f in os.listdir(frames): os.remove(os.path.join(frames, f))
subprocess.run([sys.executable, os.path.join(HERE, "music.py"), os.path.join(out, "loop.wav")], check=True)
subprocess.run([sys.executable, os.path.join(HERE, "render.py"), frames], check=True)
names = sorted(f for f in os.listdir(frames) if f.endswith(".jpg"))
with zipfile.ZipFile(DST, "w", zipfile.ZIP_STORED) as z:
    z.writestr("loop.json", json.dumps({"fps": 30, "frames": len(names), "width": 1280, "height": 720, "sampleRate": 48000, "bpm": 120, "beats": 16}))
    for n in names: z.write(os.path.join(frames, n), "frames/" + n)
    z.write(os.path.join(out, "loop.wav"), "loop.wav")
print(f"{DST}: {len(names)} frames, {os.path.getsize(DST) / 1e6:.1f} MB")
