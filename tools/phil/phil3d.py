"""
PHIL in 3D (Blender 5): builds the robot, rigs his joints, keyframes the dance (8 s loop = 4 bars at 120 BPM)
and renders 240 frames of him in a virtual studio.

    blender -b -P phil3d.py -- <out_dir> [--preview]
"""
import bpy, math, os, sys
from mathutils import Vector

argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
OUT = argv[0] if argv else os.path.join(os.path.dirname(os.path.abspath(__file__)), "out", "blender")
PREVIEW = "--preview" in argv
FPS, BEATS, N = 30, 16, 240
TAU = 2 * math.pi
os.makedirs(OUT, exist_ok=True)

# ------------------------------------------------------------------ clean scene
bpy.ops.wm.read_factory_settings(use_empty=True)
scn = bpy.context.scene
scn.frame_start, scn.frame_end = 0, N - 1
scn.render.fps = FPS

def mat(name, color, rough=0.45, emit=None, strength=0.0, metal=0.0):
    m = bpy.data.materials.new(name); m.use_nodes = True
    b = m.node_tree.nodes["Principled BSDF"]
    b.inputs["Base Color"].default_value = (*color, 1); b.inputs["Roughness"].default_value = rough
    b.inputs["Metallic"].default_value = metal
    if emit:
        b.inputs["Emission Color"].default_value = (*emit, 1); b.inputs["Emission Strength"].default_value = strength
    return m

BLACK = mat("phil_black", (0.018, 0.018, 0.02), rough=0.42)
SCREEN = mat("phil_screen", (0.03, 0.03, 0.035), rough=0.25)
WHITE = mat("phil_ring", (0.9, 0.9, 0.9), rough=0.3, emit=(1, 1, 1), strength=0.6)
GLOW = mat("phil_glow", (1, 1, 1), emit=(1, 1, 1), strength=6.0)

def obj_add(o, parent=None, m=None):
    if m: o.data.materials.append(m)
    if parent: o.parent = parent
    return o

def box(name, size, loc, parent=None, m=BLACK, bevel=0.02):
    bpy.ops.mesh.primitive_cube_add(size=1, location=loc)
    o = bpy.context.object; o.name = name; o.scale = size
    bpy.ops.object.transform_apply(scale=True)
    if bevel:
        mod = o.modifiers.new("bevel", "BEVEL"); mod.width = bevel; mod.segments = 4
    bpy.ops.object.shade_smooth()
    return obj_add(o, parent, m)

def cyl(name, r, h, loc, parent=None, m=BLACK, bevel=0.012):
    bpy.ops.mesh.primitive_cylinder_add(radius=r, depth=h, location=loc, vertices=40)
    o = bpy.context.object; o.name = name
    if bevel:
        mod = o.modifiers.new("bevel", "BEVEL"); mod.width = bevel; mod.segments = 3; mod.limit_method = "ANGLE"
    bpy.ops.object.shade_smooth()
    return obj_add(o, parent, m)

def ball(name, r, loc, parent=None, m=BLACK):
    bpy.ops.mesh.primitive_uv_sphere_add(radius=r, location=loc, segments=32, ring_count=16)
    o = bpy.context.object; o.name = name; bpy.ops.object.shade_smooth()
    return obj_add(o, parent, m)

def ring(name, r, loc, parent=None, minor=0.006):
    bpy.ops.mesh.primitive_torus_add(major_radius=r, minor_radius=minor, location=loc, major_segments=48, minor_segments=8)
    o = bpy.context.object; o.name = name; bpy.ops.object.shade_smooth()
    return obj_add(o, parent, WHITE)

def joint(name, loc, parent=None):
    """An empty at a joint: children rotate about it."""
    e = bpy.data.objects.new(name, None); e.location = loc; scn.collection.objects.link(e)
    if parent:
        e.parent = parent; e.matrix_parent_inverse = parent.matrix_world.inverted()
    return e

def parent_keep(child, parent):
    m = child.matrix_world.copy(); child.parent = parent; child.matrix_world = m

# ------------------------------------------------------------------ PHIL (units: metres, he's ~1.3 m tall)
root = joint("root", (0, 0, 0))
hips = joint("hips", (0, 0, 0.62), root)
torso = box("torso", (0.50, 0.36, 0.40), (0, 0, 0.88), m=BLACK, bevel=0.035); parent_keep(torso, hips)
pelvis = box("pelvis", (0.30, 0.26, 0.12), (0, 0, 0.64), m=BLACK, bevel=0.03); parent_keep(pelvis, hips)
for sx in (-1, 1):   # the white seams between pelvis and thighs
    r = ring(f"pelvis_seam{sx}", 0.075, (sx * 0.085, 0, 0.585)); r.rotation_euler = (0, 0, 0); parent_keep(r, hips)
neckj = joint("neck", (0, 0, 1.08), hips)
neck = cyl("neck", 0.07, 0.06, (0, 0, 1.10)); parent_keep(neck, neckj)
neck_ring = ring("neck_ring", 0.07, (0, 0, 1.085)); parent_keep(neck_ring, neckj)
head = box("head", (0.40, 0.34, 0.32), (0, 0, 1.29), m=BLACK, bevel=0.03); parent_keep(head, neckj)
# screen: a dark inset with a glowing rounded frame
frame = box("screen_frame", (0.30, 0.01, 0.22), (0, -0.172, 1.29), m=GLOW, bevel=0.03); parent_keep(frame, neckj)
screen = box("screen", (0.27, 0.012, 0.19), (0, -0.176, 1.29), m=SCREEN, bevel=0.025); parent_keep(screen, neckj)

def face_curve(name, pts, width=0.009):
    cu = bpy.data.curves.new(name, "CURVE"); cu.dimensions = "3D"; cu.bevel_depth = width; cu.bevel_resolution = 3
    sp = cu.splines.new("POLY"); sp.points.add(len(pts) - 1)
    for i, (x, z) in enumerate(pts): sp.points[i].co = (x, -0.184, 1.29 + z, 1)
    o = bpy.data.objects.new(name, cu); scn.collection.objects.link(o); o.data.materials.append(GLOW)
    parent_keep(o, neckj)
    return o

def arc(cx, cz, rx, rz, a0, a1, n=18):
    return [(cx + rx * math.cos(math.radians(a)), cz + rz * math.sin(math.radians(a))) for a in [a0 + (a1 - a0) * i / (n - 1) for i in range(n)]]

FACES = {
    "smile": [face_curve("smile_eyeL", arc(-0.055, 0.025, 0.006, 0.02, 0, 360), 0.009), face_curve("smile_eyeR", arc(0.055, 0.025, 0.006, 0.02, 0, 360), 0.009),
              face_curve("smile_mouth", arc(0, -0.01, 0.045, 0.03, 200, 340))],
    "blink": [face_curve("blink_eyeL", [(-0.075, 0.025), (-0.035, 0.025)]), face_curve("blink_eyeR", [(0.035, 0.025), (0.075, 0.025)]),
              face_curve("blink_mouth", arc(0, -0.01, 0.045, 0.03, 200, 340))],
    "happy": [face_curve("happy_eyeL", [(-0.08, 0.015), (-0.055, 0.04), (-0.03, 0.015)]), face_curve("happy_eyeR", [(0.03, 0.015), (0.055, 0.04), (0.08, 0.015)]),
              face_curve("happy_mouth", arc(0, -0.005, 0.055, 0.045, 190, 350) + [(-0.054, -0.012)], 0.011)],
    "wink":  [face_curve("wink_eyeL", arc(-0.055, 0.025, 0.006, 0.02, 0, 360), 0.009), face_curve("wink_eyeR", [(0.03, 0.015), (0.055, 0.04), (0.08, 0.015)]),
              face_curve("wink_mouth", arc(0, -0.01, 0.045, 0.03, 200, 340))],
}

def limb(prefix, sx):
    """Arm: shoulder ball, upper arm, elbow ring, forearm, wrist ring, hand. Returns the joint empties."""
    x = sx * 0.30
    sh = joint(f"{prefix}_shoulder", (x, 0, 1.03), hips)
    b = ball(f"{prefix}_shoulder_ball", 0.062, (x, 0, 1.03)); parent_keep(b, sh)
    up = cyl(f"{prefix}_upper", 0.052, 0.20, (x, 0, 0.92)); parent_keep(up, sh)
    r1 = ring(f"{prefix}_ring1", 0.053, (x, 0, 0.995)); parent_keep(r1, sh)
    el = joint(f"{prefix}_elbow", (x, 0, 0.81), sh)
    eb = ball(f"{prefix}_elbow_ball", 0.05, (x, 0, 0.81)); parent_keep(eb, el)
    r2 = ring(f"{prefix}_ring2", 0.053, (x, 0, 0.81)); parent_keep(r2, el)
    fo = cyl(f"{prefix}_fore", 0.048, 0.18, (x, 0, 0.71)); parent_keep(fo, el)
    wr = joint(f"{prefix}_wrist", (x, 0, 0.61), el)
    r3 = ring(f"{prefix}_ring3", 0.046, (x, 0, 0.615)); parent_keep(r3, wr)
    palm = box(f"{prefix}_palm", (0.05, 0.075, 0.08), (x, 0, 0.565), bevel=0.018); parent_keep(palm, wr)
    for k in range(3):
        f = box(f"{prefix}_finger{k}", (0.018, 0.02, 0.05), (x, -0.025 + k * 0.025, 0.51), bevel=0.008); parent_keep(f, wr)
    th = box(f"{prefix}_thumb", (0.018, 0.02, 0.04), (x - sx * 0.035, -0.03, 0.55), bevel=0.008); th.rotation_euler = (0, sx * 0.5, 0); parent_keep(th, wr)
    return sh, el, wr

def leg(prefix, sx):
    x = sx * 0.11
    hp = joint(f"{prefix}_hip", (x, 0, 0.58), hips)
    th = cyl(f"{prefix}_thigh", 0.072, 0.26, (x, 0, 0.45)); parent_keep(th, hp)
    kn = joint(f"{prefix}_knee", (x, 0, 0.30), hp)
    kb = ball(f"{prefix}_knee_ball", 0.064, (x, 0, 0.30)); parent_keep(kb, kn)
    rk = ring(f"{prefix}_knee_ring", 0.066, (x, 0, 0.285)); parent_keep(rk, kn)
    sh = cyl(f"{prefix}_shin", 0.068, 0.22, (x, 0, 0.17)); parent_keep(sh, kn)
    an = joint(f"{prefix}_ankle", (x, 0, 0.06), kn)
    foot = box(f"{prefix}_foot", (0.14, 0.22, 0.06), (x, -0.03, 0.03), bevel=0.02); parent_keep(foot, an)
    cuff = box(f"{prefix}_cuff", (0.12, 0.12, 0.06), (x, 0.0, 0.08), bevel=0.02); cuff.rotation_euler = (0.25, 0, 0); parent_keep(cuff, an)
    return hp, kn, an

armL = limb("armL", -1); armR = limb("armR", 1)
legL = leg("legL", -1); legR = leg("legR", 1)
JOINTS = {"uarmL": armL[0], "farmL": armL[1], "handL": armL[2], "uarmR": armR[0], "farmR": armR[1], "handR": armR[2],
          "thighL": legL[0], "shinL": legL[1], "footL": legL[2], "thighR": legR[0], "shinR": legR[1], "footR": legR[2], "head": neckj}

# ------------------------------------------------------------------ the dance (same choreography as the 2D version)
def cyc(keys, b):
    pts = [(i, v) for i, v in enumerate(keys)]; n = len(pts); b = b % BEATS
    i = int(math.floor(b)) % n; u = b - math.floor(b)
    v0, v1 = pts[i][1], pts[(i + 1) % n][1]; vm, vp = pts[(i - 1) % n][1], pts[(i + 2) % n][1]
    return 0.5 * ((2 * v0) + (-vm + v1) * u + (2 * vm - 5 * v0 + 4 * v1 - vp) * u * u + (-vm + 3 * v0 - 3 * v1 + vp) * u ** 3)

def pose(b):
    bounce = abs(math.sin(math.pi * b)); p = {}
    p["sway"] = cyc([-14, 14, -14, 14, 0, 0, 0, 0, -26, 26, -26, 26, -10, 10, -10, 10], b)
    p["bob"] = -10 * bounce + 4
    p["tilt"] = cyc([-4, 4, -4, 4, -2, 2, -2, 2, -6, 6, -6, 6, -3, 3, -3, 3], b)
    p["twist"] = cyc([10, -10, 10, -10, 0, 0, 0, 0, 18, -18, 18, -18, 6, -6, 6, -6], b)
    p["head"] = cyc([-8, 8, -8, 8, -10, 10, -10, 10, 6, -6, 6, -6, -10, 10, -10, 10], b) + 4 * math.sin(TAU * b)
    p["headturn"] = cyc([0, 0, 0, 0, 0, 0, 0, 0, 20, -20, 20, -20, 0, 0, 0, 0], b)
    p["uarmL"] = cyc([25, -10, 25, -10, 135, 150, 135, 150, 135, 20, 135, 20, 95, 95, 95, 95], b)
    p["farmL"] = cyc([-25, -35, -25, -35, -60, -20, -60, -20, 0, -60, 0, -60, -50, 40, -50, 40], b)
    p["uarmR"] = cyc([10, -25, 10, -25, -150, -135, -150, -135, -20, -135, -20, -135, -95, -95, -95, -95], b)
    p["farmR"] = cyc([35, 25, 35, 25, 60, 20, 60, 20, 60, 0, 60, 0, -40, 50, -40, 50], b)
    p["handL"] = 12 * math.sin(TAU * b / 2); p["handR"] = -12 * math.sin(TAU * b / 2)
    p["thighL"] = cyc([4, 10, 4, 10, 6, 6, 6, 6, 14, 2, 14, 2, 4, 10, 4, 10], b) - 3 * bounce
    p["thighR"] = cyc([-10, -4, -10, -4, -6, -6, -6, -6, -2, -14, -2, -14, -10, -4, -10, -4], b) + 3 * bounce
    p["shinL"] = -p["thighL"] * 0.6; p["shinR"] = -p["thighR"] * 0.6
    p["footL"] = -p["thighL"] - p["shinL"]; p["footR"] = -p["thighR"] - p["shinR"]
    p["knee"] = 0.8 * bounce   # knees bend forward a little on each beat (3D only)
    bb = b % 16
    p["face"] = "happy" if 4 <= bb < 8 else "wink" if 13.0 <= bb < 13.5 else "blink" if (2.75 <= bb < 2.95 or 10.75 <= bb < 10.95) else "smile"
    return p

SCALE_PX = 0.0024   # 2D pixel offsets → metres for sway/bob
for f in range(N):
    b = f / N * BEATS; p = pose(b)
    root.location = (p["sway"] * SCALE_PX * 1.6, 0, -p["bob"] * SCALE_PX * 0.9 - 0.02)
    root.keyframe_insert("location", frame=f)
    hips.rotation_euler = (0, math.radians(p["tilt"]), math.radians(p["twist"]))
    hips.keyframe_insert("rotation_euler", frame=f)
    for k, j in JOINTS.items():
        a = math.radians(p[k] if k != "head" else p["head"])
        rx = 0
        if k.startswith("shin"): rx = -math.radians(18 * p["knee"])
        if k.startswith("thigh"): rx = math.radians(14 * p["knee"])
        if k.startswith("foot"): rx = math.radians(4 * p["knee"])
        rz = math.radians(p["headturn"]) if k == "head" else 0
        j.rotation_euler = (rx, a, rz)
        j.keyframe_insert("rotation_euler", frame=f)
    for name, objs in FACES.items():
        for o in objs:
            o.hide_render = name != p["face"]; o.keyframe_insert("hide_render", frame=f)

# ------------------------------------------------------------------ the virtual set
PAL = [(0.95, 0.19, 0.44), (0.23, 0.36, 1.0), (0.07, 0.71, 0.48), (1.0, 0.54, 0.12)]

def emit_mat(name, color, strength):
    m = bpy.data.materials.new(name); m.use_nodes = True
    nt = m.node_tree; nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial"); em = nt.nodes.new("ShaderNodeEmission")
    em.inputs["Color"].default_value = (*color, 1); em.inputs["Strength"].default_value = strength
    nt.links.new(em.outputs[0], out.inputs[0])
    return m, em

phase_holder = bpy.data.objects.new("phase", None); scn.collection.objects.link(phase_holder)
phase_holder["phase"] = 0.0

# LED wall: flowing colour bands; a Value node keyed 0→1 over the loop drives the motion (seamless)
bpy.ops.mesh.primitive_plane_add(size=1, location=(0, 2.6, 1.35)); wall = bpy.context.object
wall.scale = (4.6, 2.3, 1); wall.rotation_euler = (math.radians(90), 0, 0)
m = bpy.data.materials.new("led"); m.use_nodes = True; nt = m.node_tree; nt.nodes.clear()
out = nt.nodes.new("ShaderNodeOutputMaterial"); em = nt.nodes.new("ShaderNodeEmission")
tc = nt.nodes.new("ShaderNodeTexCoord"); sep = nt.nodes.new("ShaderNodeSeparateXYZ")
val = nt.nodes.new("ShaderNodeValue"); val.name = "phase"
mix_u = nt.nodes.new("ShaderNodeMath"); mix_u.operation = "MULTIPLY_ADD"; mix_u.inputs[1].default_value = 0.7
add_t = nt.nodes.new("ShaderNodeMath"); add_t.operation = "ADD"
wave_in = nt.nodes.new("ShaderNodeMath"); wave_in.operation = "MULTIPLY_ADD"; wave_in.inputs[1].default_value = 0.35
frac = nt.nodes.new("ShaderNodeMath"); frac.operation = "FRACT"
ramp = nt.nodes.new("ShaderNodeValToRGB")
cr = ramp.color_ramp; cr.interpolation = "B_SPLINE"
cr.elements[0].position = 0.0; cr.elements[0].color = (*PAL[0], 1); cr.elements[1].position = 1.0; cr.elements[1].color = (*PAL[0], 1)
for i, pos in ((1, 0.25), (2, 0.5), (3, 0.75)):
    e = cr.elements.new(pos); e.color = (*PAL[i], 1)
grid_x = nt.nodes.new("ShaderNodeMath"); grid_x.operation = "MULTIPLY"; grid_x.inputs[1].default_value = 180
grid_xf = nt.nodes.new("ShaderNodeMath"); grid_xf.operation = "PINGPONG"; grid_xf.inputs[1].default_value = 0.5
grid_y = nt.nodes.new("ShaderNodeMath"); grid_y.operation = "MULTIPLY"; grid_y.inputs[1].default_value = 90
grid_yf = nt.nodes.new("ShaderNodeMath"); grid_yf.operation = "PINGPONG"; grid_yf.inputs[1].default_value = 0.5
gmin = nt.nodes.new("ShaderNodeMath"); gmin.operation = "MINIMUM"
gstep = nt.nodes.new("ShaderNodeMath"); gstep.operation = "GREATER_THAN"; gstep.inputs[1].default_value = 0.08
gmul = nt.nodes.new("ShaderNodeMath"); gmul.operation = "MULTIPLY_ADD"; gmul.inputs[1].default_value = 0.55; gmul.inputs[2].default_value = 0.45
strength = nt.nodes.new("ShaderNodeMath"); strength.operation = "MULTIPLY"; strength.inputs[1].default_value = 1.1
L = nt.links.new
L(tc.outputs["Generated"], sep.inputs[0])
L(sep.outputs["X"], mix_u.inputs[0]); L(sep.outputs["Y"], mix_u.inputs[2])          # x*0.7 + y
L(mix_u.outputs[0], wave_in.inputs[0]); L(val.outputs[0], wave_in.inputs[2])       # *0.35 + phase
L(wave_in.outputs[0], frac.inputs[0]); L(frac.outputs[0], ramp.inputs[0])
L(sep.outputs["X"], grid_x.inputs[0]); L(grid_x.outputs[0], grid_xf.inputs[0])
L(sep.outputs["Y"], grid_y.inputs[0]); L(grid_y.outputs[0], grid_yf.inputs[0])
L(grid_xf.outputs[0], gmin.inputs[0]); L(grid_yf.outputs[0], gmin.inputs[1]); L(gmin.outputs[0], gstep.inputs[0])
L(gstep.outputs[0], gmul.inputs[0]); L(gmul.outputs[0], strength.inputs[0])
L(ramp.outputs[0], em.inputs["Color"]); L(strength.outputs[0], em.inputs["Strength"]); L(em.outputs[0], out.inputs[0])
wall.data.materials.append(m)
val.outputs[0].default_value = 0.0; val.outputs[0].keyframe_insert("default_value", frame=0)
val.outputs[0].default_value = 1.0; val.outputs[0].keyframe_insert("default_value", frame=N)
wall_frame = box("wall_frame", (4.75, 0.05, 2.45), (0, 2.68, 1.35), m=mat("wall_frame_m", (0.004, 0.004, 0.006), rough=0.6), bevel=0.02)

# floor: glossy black with a glowing grid that scrolls toward camera (whole cells per loop = seamless)
bpy.ops.mesh.primitive_plane_add(size=30, location=(0, 0, 0)); floor = bpy.context.object
fm = bpy.data.materials.new("floor"); fm.use_nodes = True; nt = fm.node_tree
bsdf = nt.nodes["Principled BSDF"]; bsdf.inputs["Base Color"].default_value = (0.01, 0.01, 0.015, 1); bsdf.inputs["Roughness"].default_value = 0.12
tc = nt.nodes.new("ShaderNodeTexCoord"); sep = nt.nodes.new("ShaderNodeSeparateXYZ")
fv = nt.nodes.new("ShaderNodeValue")
ysh = nt.nodes.new("ShaderNodeMath"); ysh.operation = "MULTIPLY_ADD"; ysh.inputs[1].default_value = 1.0
lx = nt.nodes.new("ShaderNodeMath"); lx.operation = "PINGPONG"; lx.inputs[1].default_value = 0.25
ly = nt.nodes.new("ShaderNodeMath"); ly.operation = "PINGPONG"; ly.inputs[1].default_value = 0.25
lmin = nt.nodes.new("ShaderNodeMath"); lmin.operation = "MINIMUM"
lstep = nt.nodes.new("ShaderNodeMath"); lstep.operation = "LESS_THAN"; lstep.inputs[1].default_value = 0.006
lstr = nt.nodes.new("ShaderNodeMath"); lstr.operation = "MULTIPLY"; lstr.inputs[1].default_value = 0.9
L = nt.links.new
L(tc.outputs["Object"], sep.inputs[0])
L(sep.outputs["X"], lx.inputs[0])
L(sep.outputs["Y"], ysh.inputs[0]); L(fv.outputs[0], ysh.inputs[2]); L(ysh.outputs[0], ly.inputs[0])
L(lx.outputs[0], lmin.inputs[0]); L(ly.outputs[0], lmin.inputs[1]); L(lmin.outputs[0], lstep.inputs[0]); L(lstep.outputs[0], lstr.inputs[0])
bsdf.inputs["Emission Color"].default_value = (0.45, 0.2, 1.0, 1); L(lstr.outputs[0], bsdf.inputs["Emission Strength"])
floor.data.materials.append(fm)
fv.outputs[0].default_value = 0.0; fv.outputs[0].keyframe_insert("default_value", frame=0)
fv.outputs[0].default_value = -2.0; fv.outputs[0].keyframe_insert("default_value", frame=N)   # 4 cells of 0.5 m per loop

# light pillars that pulse on the beat
pillars = []
for i, x in enumerate((-2.9, 2.9)):
    pm, pem = emit_mat(f"pillar{i}", PAL[0] if i == 0 else PAL[2], 6)
    c = cyl(f"pillar{i}", 0.06, 3.4, (x, 2.2, 1.7), m=pm, bevel=0); pillars.append(pem)

# lights: soft key from the front, coloured rims behind, moving spots
def light(name, kind, loc, energy, color=(1, 1, 1), size=1.0, rot=(0, 0, 0)):
    ld = bpy.data.lights.new(name, kind); ld.energy = energy; ld.color = color
    if kind == "AREA": ld.size = size
    if kind == "SPOT": ld.spot_size = math.radians(30); ld.spot_blend = 0.6
    o = bpy.data.objects.new(name, ld); o.location = loc; o.rotation_euler = rot; scn.collection.objects.link(o)
    return o

key = light("key", "AREA", (0.6, -3.2, 2.6), 220, (1, 0.97, 0.94), 2.5)
key.rotation_euler = (math.radians(60), 0, math.radians(10))
fill = light("fill", "AREA", (-2.5, -2.0, 1.5), 120, (0.8, 0.85, 1.0), 2.0)
fill.rotation_euler = (math.radians(70), 0, math.radians(-50))
rimL = light("rimL", "AREA", (-1.6, 1.4, 2.0), 260, PAL[0], 1.0); rimL.rotation_euler = (math.radians(-60), math.radians(-35), 0)
rimR = light("rimR", "AREA", (1.6, 1.4, 2.0), 260, PAL[1], 1.0); rimR.rotation_euler = (math.radians(-60), math.radians(35), 0)
spots = [light(f"spot{i}", "SPOT", (x, -0.5, 3.6), 600, PAL[c]) for i, (x, c) in enumerate(((-1.6, 3), (0, 1), (1.6, 0)))]

for f in range(N):
    ph = f / N; beat = (ph * BEATS) % 1.0; pulse = math.exp(-beat * 5)
    for pem in pillars:
        pem.inputs["Strength"].default_value = 1.0 + 3 * pulse; pem.inputs["Strength"].keyframe_insert("default_value", frame=f)
    for i, s in enumerate(spots):
        sp = (1, -2, 1)[i]
        s.rotation_euler = (math.radians(14 * math.sin(TAU * ph * sp + i)), math.radians(22 * math.sin(TAU * ph * sp * 2 + i * 1.7)), 0)
        s.keyframe_insert("rotation_euler", frame=f)

# every keyed curve: linear, so the loop wraps exactly
for a in bpy.data.actions:
    for fc in getattr(a, "fcurves", []):
        for kp in fc.keyframe_points: kp.interpolation = "LINEAR"
try:
    for a in bpy.data.actions:
        for layer in a.layers:
            for strip in layer.strips:
                for cb in strip.channelbags:
                    for fc in cb.fcurves:
                        for kp in fc.keyframe_points: kp.interpolation = "LINEAR"
except Exception:
    pass

# world: deep studio blue-violet
w = bpy.data.worlds.new("studio"); scn.world = w; w.use_nodes = True
w.node_tree.nodes["Background"].inputs["Color"].default_value = (0.006, 0.004, 0.018, 1)
w.node_tree.nodes["Background"].inputs["Strength"].default_value = 1.0

# camera: slightly low, PHIL centred, LED wall behind
cam_d = bpy.data.cameras.new("cam"); cam_d.lens = 40
cam = bpy.data.objects.new("cam", cam_d); scn.collection.objects.link(cam); scn.camera = cam
cam.location = (0, -4.4, 1.05); cam.rotation_euler = (math.radians(88), 0, 0)

# ------------------------------------------------------------------ render
r = scn.render
r.engine = "BLENDER_EEVEE"
r.resolution_x, r.resolution_y, r.resolution_percentage = 1280, 720, 100
r.image_settings.file_format = "PNG"
scn.eevee.taa_render_samples = 48
try: scn.eevee.use_raytracing = True
except Exception: pass
try: scn.view_settings.view_transform = "Standard"; scn.view_settings.look = "None"
except Exception: pass
frames = [0, 40, 75, 120, 150, 195, 225, 239] if PREVIEW else range(N)
for f in frames:
    scn.frame_set(f)
    r.filepath = os.path.join(OUT, f"f{f:03d}.png")
    bpy.ops.render.render(write_still=True)
print("done")
