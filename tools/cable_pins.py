# Cables+ pin icons: python tools/cable_pins.py  ->  CablesPlus/Assets/Pins/cable_<m|a|b|c|d>_<in|out>.ico and the app icon
# Input (what apps play into) is blue, Output (what apps record from) is green; the letter says which cable.
import os
from PIL import Image, ImageDraw, ImageFont
out = os.path.join(os.path.dirname(__file__), "..", "CablesPlus", "Assets")
font_path = r"C:\Windows\Fonts\bahnschrift.ttf"

def pin(letter, colour, arrow_in):
    s = 256; im = Image.new("RGBA", (s, s)); d = ImageDraw.Draw(im)
    d.rounded_rectangle((8, 8, s - 8, s - 8), radius=48, fill=colour)
    f = ImageFont.truetype(font_path, 170); f.set_variation_by_name("Bold")
    if letter: d.text((s / 2, s / 2 - 6), letter, font=f, fill="#0E0E11", anchor="mm")
    else: d.rounded_rectangle((70, 112, 186, 144), radius=16, fill="#0E0E11")   # the plain CABLE: a bar, no letter
    # small arrow in the corner: into the cable for Input, out of it for Output
    x, y = s - 62, s - 62
    pts = [(x - 26, y - 22), (x + 22, y), (x - 26, y + 22)] if arrow_in else [(x + 26, y - 22), (x - 22, y), (x + 26, y + 22)]
    d.polygon(pts, fill="#0E0E11")
    return im

sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (256, 256)]
for l in "MABCD":
    pin("" if l == "M" else l, "#14B4E6", True).save(os.path.join(out, "Pins", f"cable_{l.lower()}_in.ico"), sizes=sizes)
    pin("" if l == "M" else l, "#30D158", False).save(os.path.join(out, "Pins", f"cable_{l.lower()}_out.ico"), sizes=sizes)
app = pin("C", "#14B4E6", True); app.save(os.path.join(out, "cablesplus.ico"), sizes=sizes); app.save(os.path.join(out, "cablesplus_256.png"))
