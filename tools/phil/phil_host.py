"""
PHIL as the video host (Blender 5): the model from phil3d.py standing on the floor, see-through background, real shadow,
talking with his hands like an Italian: lots of gestures. The acting comes from phil_perform.py. The face is left blank: explainers.py draws it, at the places written to face.json.

    blender -b -P phil_host.py -- <out_dir> <app>_perf.json ... [--preview]
"""
import os, sys, json, math, hashlib
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(HERE, "phil3d.py"), encoding="utf-8").read()
exec(src[:src.index("# ------------------------------------------------------------------ the dance")])   # materials, model, joints, FACES
from bpy_extras.object_utils import world_to_camera_view
from mathutils import Matrix
W, H = 600, 1080      # the size of the panel he stands on
for objs in FACES.values():
    for o in objs: o.hide_render = True
root.rotation_euler = (0, 0, math.radians(14))

def lamp(loc, energy, size, color=(1, 1, 1)):
    d = bpy.data.lights.new("l", "AREA"); d.energy, d.size, d.color = energy, size, color
    o = bpy.data.objects.new("l", d); o.location = loc; scn.collection.objects.link(o)
    o.rotation_euler = (Vector((0, 0, .8)) - Vector(loc)).to_track_quat("-Z", "Y").to_euler()
lamp((1.6, -2.6, 3.4), 95, 1.2); lamp((-3, -2, 1.6), 35, 1.6); lamp((-1.8, 1.8, 2.4), 260, 1); lamp((1.9, 1.8, 2.2), 260, 1)
bpy.ops.mesh.primitive_plane_add(size=12, location=(0, 0, 0)); bpy.context.object.is_shadow_catcher = True
w = bpy.data.worlds.new("w"); scn.world = w; w.use_nodes = True
w.node_tree.nodes["Background"].inputs["Color"].default_value = (1, 1, 1, 1); w.node_tree.nodes["Background"].inputs["Strength"].default_value = .12

cd = bpy.data.cameras.new("cam"); cd.sensor_fit = "VERTICAL"; cd.sensor_height = 24; cd.lens = 85
cam = bpy.data.objects.new("cam", cd); scn.collection.objects.link(cam); scn.camera = cam
cam.location = (0, -6.9, 1.3); cam.rotation_euler = (Vector((.03, 0, .74)) - cam.location).to_track_quat("-Z", "Y").to_euler()

r = scn.render; r.engine = "CYCLES"; r.resolution_x, r.resolution_y = W, H; r.film_transparent = True
r.image_settings.file_format, r.image_settings.color_mode = "PNG", "RGBA"
scn.cycles.samples = 64; scn.cycles.use_denoising = True
scn.view_settings.view_transform = "Standard"
pr = bpy.context.preferences.addons["cycles"].preferences
for kind in ("OPTIX", "CUDA"):
    try:
        pr.compute_device_type = kind; pr.get_devices()
        for d in pr.devices: d.use = d.type == kind
        scn.cycles.device = "GPU"; break
    except Exception: pass

bpy.context.view_layer.update()
spine = joint("spine", (0, 0, .70), hips); bpy.context.view_layer.update()      # he leans and twists above the hips, so the feet stay planted
for o in (torso, neckj, armL[0], armR[0]): parent_keep(o, spine)
knuckles = {}
for name, sx, wr in (("armL", -1, armL[2]), ("armR", 1, armR[2])):
    for k in range(3):
        q = knuckles[name, k] = joint(f"{name}_knuckle{k}", (sx * .30, -.025 + k * .025, .535), wr); bpy.context.view_layer.update(); parent_keep(bpy.data.objects[f"{name}_finger{k}"], q)

r.use_persistent_data = True; scn.cycles.samples = 24; scn.cycles.max_bounces = 4; r.image_settings.compression = 40
try: scn.cycles.denoiser = "OPTIX"      # on the graphics card: the default one is several times slower
except Exception: pass
R = math.radians
def depth(wr, el):
    """How far the forearm and hand are inside his chest (negative: clear of it)."""
    inv = Matrix.Translation(-sum((Vector(q) for q in torso.bound_box), Vector()) / 8) @ torso.matrix_world.inverted(); a, c = inv @ el.matrix_world.translation, inv @ wr.matrix_world.translation
    tip = inv @ (wr.matrix_world @ Vector((0, 0, -.12))); hx, hy, hz = [d / 2 for d in torso.dimensions]; worst = -1
    for p, q, r0 in ((a, c, .045), (c, tip, .035)):
        for i in range(7):
            v = p.lerp(q, i / 6); worst = max(worst, min(hx - abs(v.x), hy - abs(v.y), hz - abs(v.z)) + r0)
    return worst
def play(frames, out, only=None):
    """One video's acting (phil_perform.py) to pictures in pose/, named after the pose so one that exists is not rendered again (delete the folder if the model or light changes), and the corners of his screen in each, for the face."""
    os.makedirs(out, exist_ok=True); fresh = 0; face = []; deep = -1
    for f, fr in enumerate(frames):
        if only and f not in only: continue
        b = fr["body"]; lean, twist, nod, tilt = b[12:]
        spine.rotation_euler = (R(nod * .35), R(lean), R(twist)); neckj.rotation_euler = (R(nod), R(tilt), R(-twist * .7))
        for (sh, el, wr), name, sx, arm in ((armL, "armL", -1, b[:6]), (armR, "armR", 1, b[6:12])):
            fwd, o, bend, turn, wrist, pinch = arm
            sh.rotation_euler = (R(-fwd), R(-sx * o), 0); el.rotation_euler = (R(-bend), 0, R(sx * turn)); wr.rotation_euler = (R(wrist), 0, 0)
            for k in range(3): knuckles[name, k].rotation_euler = (R((1 - k) * 28 * pinch), 0, 0)
        bpy.context.view_layer.update(); deep = max(deep, depth(armL[2], armL[1]), depth(armR[2], armR[1]))
        P = []
        for x, z in ((-.135, .095), (.135, .095), (.135, -.095), (-.135, -.095)):
            v = world_to_camera_view(scn, cam, neckj.matrix_world @ Vector((x, -.184, 1.29 + z - 1.08))); P.append((v.x * W, (1 - v.y) * H))
        face.append(P); r.filepath = os.path.join(out, "..", "pose", hashlib.md5(json.dumps(b).encode()).hexdigest() + ".png")
        if not os.path.exists(r.filepath): bpy.ops.render.render(write_still=True); fresh += 1
    json.dump(face, open(os.path.join(out, "face.json"), "w"))
    print("HOST OK", out[-24:], len(face), "pictures,", fresh, "new,", f"deepest arm in chest {deep * 1000:.0f} mm", flush=True)
for a in argv[1:]:
    if a == "--preview": continue
    fr = json.load(open(a)); key = os.path.basename(a).split("_")[0]
    play(fr, os.path.join(OUT, key), set(range(40, len(fr), len(fr) // 12)) if PREVIEW else None)
