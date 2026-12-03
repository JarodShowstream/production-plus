"""PHIL's acting for one video, worked out from its voice track: where every joint is in every frame, his mouth shape and his expression.
Nothing loops: the {gestures} and {:expressions} in the script start on their word, the stressed syllables add beats, and the rest is seeded by the video's name.

    python phil_perform.py      (self-check)"""
import re, math, zlib
import numpy as np
FPS = 30
# an arm: shoulder forward, shoulder out, elbow bend, forearm turned out, wrist bend, fingers pinched 0-1
REST, SHRUG, WIDE, HIGH = (6, 8, 25, 0, 0, 0), (16, 14, 84, 16, -35, 0), (42, 22, 88, 18, -25, 0), (57, 38, 80, 20, -25, 0)
PINCH, KISS, FLICK, AWAY0 = (42, 45, 89, -6, 10, 1), (59, 45, 78, -5, 10, 1), (48, 22, 62, 14, -30, 0), (58, 45, 75, -15, 20, 0)
CHOP_UP, CHOP, SIDE, CHEST = (44, 45, 99, 6, 0, 0), (34, 32, 62, -24, 0, 0), (20, 30, 60, 34, -10, 0), (58, 45, 66, -38, 0, 0)      # the elbows go out so the hands can come in front without passing through his chest
POINT, PALM, CROSS, CROSS2, TEMPLE, OUT = (55, 32, 30, -29, 0, .5), (38, 45, 77, -38, -25, 0), (48, 45, 73, -38, 0, 0), (47, 45, 74, -36, 0, 0), (55, 45, 92, 13, 10, .6), (26, 30, 40, 30, -25, 0)
TALK = [(19, 33, 70, -24, 0, 0), (29, 45, 89, -21, -5, 0), (10, 10, 48, 4, 0, 0), (20, 14, 78, 10, -20, 0), (30, 45, 97, -12, 5, .4)]
# gesture: steps of (seconds in, left arm, right arm, lean sideways, twist, nod, head tilt); the last pose is held a moment
G = {
 'pinch': [(0, REST, PINCH, 3, -8, 6, 5)], 'pinchL': [(0, PINCH, REST, -3, 8, 6, -5)], 'pinch2': [(0, PINCH, PINCH, 0, 0, 8, 0)],
 'shrug': [(0, SHRUG, SHRUG, 0, 0, -3, 8)], 'wide': [(0, WIDE, WIDE, 0, 0, -6, -3), (.6, HIGH, WIDE, 0, 0, -8, -4)],
 'chop': [(0, CHEST, CHOP_UP, 2, -6, 0, 3), (.3, CHEST, CHOP, 2, -8, 8, 3), (.62, CHEST, CHOP_UP, 2, -6, 0, 3), (.9, CHEST, CHOP, 2, -8, 8, 3)],
 'point': [(0, REST, POINT, 2, -4, 5, -3)], 'side': [(0, REST, SIDE, 4, -14, 0, 5)], 'kiss': [(0, REST, KISS, -2, 4, 8, -4), (.55, REST, FLICK, 3, -8, -8, 5)],
 'flick': [(0, REST, KISS, 0, 0, -4, 3), (.3, REST, OUT, 3, -10, -7, 6)], 'chest': [(0, REST, CHEST, 0, 4, -3, -4)], 'away': [(0, REST, AWAY0, -2, 8, 3, -4), (.28, REST, OUT, 5, -14, -3, 7)],
 'count': [(0, PALM, CHOP_UP, 0, 6, 6, 0), (.35, PALM, CHEST, 0, 5, 10, 0), (.7, PALM, CHOP_UP, 0, 6, 5, 2), (1.05, PALM, CHEST, 0, 5, 10, 2), (1.4, PALM, CHOP_UP, 0, 6, 5, -2), (1.75, PALM, CHEST, 0, 5, 10, -2)],
 'cross': [(0, CROSS, CROSS2, 0, 0, -5, 3)], 'head': [(0, REST, TEMPLE, 2, -4, 5, 6)], 'drop': [(0, HIGH, HIGH, 0, 0, -6, 0), (.35, REST, REST, 0, 0, 8, -5)]}
# expression: eye height left, right, brow lift left, right, brow slant left, right (inner end down), gaze x, y, smile
FACE = {'': (1, 1, .1, .1, 0, 0, 0, 0, .5), 'flat': (.42, .42, -.3, -.3, 0, 0, 0, 0, -.15), 'roll': (.85, .85, .8, .8, -.2, -.2, .9, -1, -.3), 'brow': (1.2, 1.2, 1.1, 1.1, -.15, -.15, 0, 0, .2),
        'squint': (.38, .38, -.5, -.5, .55, .55, 0, 0, -.1), 'smile': (1, 1, .4, .4, 0, 0, 0, 0, 1), 'grin': (.7, .7, .6, .6, 0, 0, 0, 0, 1.2), 'wink': (1.1, .08, .7, -.3, 0, .2, 0, 0, 1), 'skeptic': (.6, 1.15, -.45, 1.1, .3, -.1, .4, 0, -.2)}
# mouth: width, opening, roundness, top teeth
MOUTH = dict(X=(1, 0, 0, 0), M=(.9, 0, 0, 0), F=(.8, .22, 0, 1), S=(.95, .25, 0, 1), L=(.85, .45, 0, .6), E=(1.15, .42, 0, .8), A=(1, 1, .2, .6), O=(.62, .85, 1, 0), U=(.42, .5, 1, 0))
RULES = [(r'oo|ou(?!gh)|ew|w|u$', 'U'), (r'oa|ow|aw|au|o', 'O'), (r'ee|ea|ie|i|y|e(?!$)', 'E'), (r'a|u', 'A'), (r'[fv]+|ph', 'F'), (r'[mbp]+', 'M'), (r'th|l+|[dtn]+', 'L'), (r'sh|ch|[szjxcgkqr]+', 'S'), (r'h|e$|.', '')]
def sounds(word):
    w = re.sub('[^a-z]', '', word.lower()); out = []
    while w:
        for rx, v in RULES:
            m = re.match(rx, w)
            if m: w = w[m.end():]; out += [(v, 2 if v in 'AEOU' else 1)] * bool(v); break
    return out or [('E', 1)]

def perform(key, plan, scenes, words):
    """plan: (start, length, loudness a frame) of each scene; words: for each scene, its [word, start, end] list. Returns a list of frames.
    Every scene is its own performance and starts and ends in the same relaxed pose, so a changed scene can be redone alone."""
    return [f for (_, dur, lev), sc, ws in zip(plan, scenes, words) for f in scene(key + sc[1], [(0, dur, lev)], [sc], [ws])]

def scene(key, plan, scenes, words):
    rng = np.random.default_rng(zlib.crc32(key.encode())); total = plan[-1][1]; n = round(total * FPS)
    cues, faces, mouth, loud, ends = [], [], np.tile(MOUTH['X'], (n, 1)).astype(float), np.zeros(n), []
    for (t0, dur, lev), sc, ws in zip(plan, scenes, words):
        at = t0 + .25; k = int(at * FPS); m = min(len(lev), n - k); loud[k:k + m] = lev[:m]; i = 0
        for tok in re.findall(r'\{[^}]*\}|[^\s{}]+', sc[1]):
            if tok[0] != '{':
                if tok[-1] in '.?!,': ends.append(at + ws[i][2])
                i += 1; continue
            t = at + ws[min(i, len(ws) - 1)][1]
            (faces if tok[1] == ':' else cues).append((max(0, t - (.1 if tok[1] == ':' else .22)), tok.strip('{}:')))
        for w, a, b in ws:
            S = sounds(w); q = at + a; step = (max(b, a + .08) - a) / sum(x[1] for x in S)
            for v, l in S: mouth[int(q * FPS):max(int(q * FPS) + 1, int((q + l * step) * FPS))] = MOUTH[v]; q += l * step
    # targets: gestures, and between them loose talking hands that change at the ends of phrases
    ev = []      # time, pose
    for j, (t, g) in enumerate(cues):
        nxt = cues[j + 1][0] if j + 1 < len(cues) else total; steps = G[g]; mirror = g not in ('side', 'count', 'cross') and rng.random() < .35
        sc = 1 + rng.uniform(-.1, .1)
        for dt, L, R, *body in steps:
            if t + dt >= nxt: break
            L, R = [tuple(v * sc if c < 5 else v for c, v in enumerate(a)) for a in (L, R)]
            if mirror: L, R = R, L; body = [-body[0], -body[1], body[2], -body[3]]
            ev.append((t + dt, (*L, *R, *body)))
        free = t + steps[-1][0] + rng.uniform(.9, 1.4)
        for e in [free] + [x for x in ends if x > free + .6]:
            if e < nxt - .5: p = [TALK[rng.integers(len(TALK))] for _ in 'LR']; ev.append((e, (*p[0], *p[1], rng.uniform(-3, 3), rng.uniform(-7, 7), rng.uniform(-2, 4), rng.uniform(-5, 5))))
    home = np.array((*TALK[0], *TALK[2], 0, 0, 0, 0), float); ev = [x for x in ev if x[0] < total - .55] + [(total - .55, home)]; ev.sort(key=lambda x: x[0])
    # stressed syllables: a push of the hands and a nod
    beats, last = {}, -9
    for f in range(1, n - 1):
        if loud[f] > .6 and loud[f] >= loud[f - 1] and loud[f] > loud[f + 1] and f - last > 9: beats[f] = (loud[f], rng.choice([0, 1, 2])); last = f
    x = home.copy(); v = np.zeros(16); tgt = x.copy(); e = 0; body = []
    stiff = np.array([13, 13, 14, 13, 17, 16] * 2 + [7, 7, 11, 9], float); phase = rng.uniform(0, 6, 4)
    for f in range(n):
        t = f / FPS
        while e < len(ev) and ev[e][0] <= t: tgt = np.array(ev[e][1], float); e += 1
        if f in beats:
            s, side = beats[f]; v[14] += 45 * s
            if side != 1: v[8] -= 130 * s; v[10] += 60 * s
            if side != 0: v[2] -= 130 * s; v[4] += 60 * s
        for _ in range(4): v += (stiff ** 2 * (tgt - x) - 2 * .72 * stiff * v) / 120; x = x + v / 120
        y = x.copy(); w = min(1, t / .5); y[12] += w * 1.2 * math.sin(t * 1.1 + phase[0]); y[13] += w * 1.8 * math.sin(t * .73 + phase[1]); y[15] += w * 1.5 * math.sin(t * .9 + phase[2])
        for o in (0, 6):       # a pinched hand shakes
            sh = max(0, y[o + 5] - .5) * 2 * math.sin(2 * math.pi * 3.1 * t + phase[3] + o); y[o] += 2 * sh; y[o + 2] -= 9 * sh; y[o + 4] += 14 * sh; y[o + 5] = min(1, max(0, y[o + 5]))
            y[o + 1] = max(2, y[o + 1]); y[o + 2] = min(99, max(5, y[o + 2]))      # further and the hand goes into his chest
        u = min(1, max(0, 1 - (n - 1 - f) / 10)); y += (home - y) * u * u * (3 - 2 * u)      # and home, exactly
        body.append([round(float(q), 3) for q in y])
    # face
    k3 = np.array([.25, .5, .25]); m = np.stack([np.convolve(np.pad(mouth[:, c], 1, mode='edge'), k3, 'valid') for c in range(4)], 1)
    m[:, 1] *= np.clip(.35 + .85 * loud, 0, 1.1) * (loud > .05)
    fc, cur, out, j, until = np.array(FACE['']), '', [], 0, 0; blink = rng.uniform(1, 3); look = np.zeros(2); nl = 1.
    for f in range(n):
        t = f / FPS
        while j < len(faces) and faces[j][0] <= t: cur, until = faces[j][1], faces[j][0] + 2.6; j += 1
        if t > until or t > total - .45: cur = ''
        fc = fc + (np.array(FACE[cur]) - fc) * .34
        if t > nl: look = rng.uniform(-.35, .35, 2) * (rng.random() < .6); nl = t + rng.uniform(.6, 2.2)
        if t > blink + .13: blink = t + rng.uniform(1.6, 4.5)
        if t > total - .3: look = np.zeros(2)
        g = fc.copy(); g[6:8] += look
        if blink <= t and cur != 'wink': g[:2] *= .08
        out.append([round(float(q), 3) for q in (*g, *m[f])])
    return [dict(body=b, face=c) for b, c in zip(body, out)]

if __name__ == '__main__':
    assert [s[0] for s in sounds('Phil')] == ['F', 'E', 'L'] and sounds('map')[0][0] == 'M' and sounds('show')[-1][0] == 'O'
    sc = [('', '{pinch}Hello there, {:roll}you boob. {wide}Move it!', '', '')]; ws = [[[w, i * .4, i * .4 + .35] for i, w in enumerate('Hello there, you boob. Move it!'.split())]]
    A, B = [perform(k, [(0, 4, np.abs(np.sin(np.arange(90) / 4)))], sc, ws) for k in 'ab']
    assert len(A) == 120 and A != B and all(np.isfinite(f['body'] + f['face']).all() for f in A)
    assert max(max(f['body'][5], f['body'][11]) for f in A) > .5 and max(f['face'][10] for f in A) > .3      # he pinched, and he opened his mouth
    two = perform('a', [(0, 4, np.abs(np.sin(np.arange(90) / 4)))] * 2, sc + [('', sc[0][1] + ' ', '', '')], ws * 2)
    assert two[:120] == A and max(abs(p - q) for p, q in zip(two[119]['body'], two[120]['body'])) < .5      # the other scene leaves this one alone, and the join does not jump
    print('phil_perform OK')
