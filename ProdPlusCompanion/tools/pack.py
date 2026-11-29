# Builds showstream-productionplus-<version>.tgz in the layout Companion's "Import module package" expects:
# a single top-level folder (pkg/) holding companion/manifest.json, main.js, package.json …
import json, sys, tarfile, io, time
from pathlib import Path
root = Path(__file__).resolve().parent.parent
out = Path(sys.argv[1]) if len(sys.argv) > 1 else root
ver = json.loads((root / "companion/manifest.json").read_text("utf-8"))["version"]
dest = out / f"showstream-productionplus-{ver}.tgz"
files = ["companion/manifest.json", "companion/HELP.md", "main.js", "presets.js", "package.json"]
def add_dir(tf, name):
    ti = tarfile.TarInfo(name); ti.type = tarfile.DIRTYPE; ti.mode = 0o755; ti.mtime = int(time.time()); tf.addfile(ti)
with tarfile.open(dest, "w:gz", format=tarfile.USTAR_FORMAT) as tf:
    add_dir(tf, "pkg/")          # must be the first entry: Companion strips it
    add_dir(tf, "pkg/companion/")
    for f in files:
        data = (root / f).read_bytes()
        ti = tarfile.TarInfo("pkg/" + f); ti.size = len(data); ti.mode = 0o644; ti.mtime = int(time.time())
        tf.addfile(ti, io.BytesIO(data))
print(dest)
