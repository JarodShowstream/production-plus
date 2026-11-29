"""Step 1: lift PHIL off the white backdrop of the marketing render (PHIL.png) and cut him into puppet parts."""
import json, os, sys
from collections import deque
import numpy as np
from PIL import Image, ImageFilter

SRC = sys.argv[1] if len(sys.argv) > 1 else "D:/Showstream Dropbox/Info Show Stream/SHOW STREAM/MARKETING/PHIL/PHIL.png"
im = Image.open(SRC).convert("RGB")
a = np.asarray(im).astype(np.int16)
H, W, _ = a.shape
lum = a.mean(axis=2)
# PHIL is matte black with white rings and a glowing face. Take the dark body, close the small gaps the
# rings make, fill the enclosed holes (face, rings), then soften the outline using brightness.
dark = Image.fromarray(((lum < 165) * 255).astype(np.uint8))
closed = dark.filter(ImageFilter.MaxFilter(21)).filter(ImageFilter.MinFilter(21))
cm = np.asarray(closed) > 0
cm[2166:, :] = False                              # floor shadow under the soles
outside = np.zeros((H, W), bool); q = deque()
for x in range(W):
    for y in (0, H - 1):
        if not cm[y, x]: outside[y, x] = True; q.append((y, x))
for y in range(H):
    for x in (0, W - 1):
        if not cm[y, x] and not outside[y, x]: outside[y, x] = True; q.append((y, x))
while q:
    y, x = q.popleft()
    for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
        ny, nx = y + dy, x + dx
        if 0 <= ny < H and 0 <= nx < W and not cm[ny, nx] and not outside[ny, nx]:
            outside[ny, nx] = True; q.append((ny, nx))
solid = ~outside
inner = np.asarray(Image.fromarray((solid * 255).astype(np.uint8)).filter(ImageFilter.MinFilter(7))) > 0
# edge band: alpha from how much darker than the backdrop (~236) the pixel is
soft = np.clip((236.0 - lum) / (236.0 - 60.0), 0, 1)
alpha_f = np.where(inner, 1.0, np.where(solid, np.maximum(soft, 0.0), 0.0))
alpha = Image.fromarray((alpha_f * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(0.7))
rgba = im.copy(); rgba.putalpha(alpha)
rgba.save(os.path.join(os.path.dirname(os.path.abspath(__file__)), "phil_cut.png"))
ys, xs = np.where(np.asarray(alpha) > 128)
print("PHIL bbox", xs.min(), xs.max(), ys.min(), ys.max())
