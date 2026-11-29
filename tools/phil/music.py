"""
Original music for the PHIL loop, synthesised from scratch (no samples, no third-party material), so it is
free to use anywhere. Upbeat four-on-the-floor pop at 120 BPM, 4 bars = exactly 8.000 s.
Everything is rendered into a circular buffer (note tails wrap round to the start), so the loop is seamless.

    python music.py out/loop.wav
"""
import math, sys, wave
import numpy as np

SR, BPM, BARS = 48000, 120, 4
BEAT = 60 / BPM
N = int(round(SR * BARS * 4 * BEAT))          # 384000 samples
rng = np.random.default_rng(42)
L = np.zeros(N); R = np.zeros(N)

def add(sig, start_beats, pan=0.0, gain=1.0):
    """Mix sig into the loop at a beat position, wrapping tails round to the start."""
    s = int(round(start_beats * BEAT * SR)) % N
    idx = (np.arange(len(sig)) + s) % N
    gl, gr = gain * math.cos((pan + 1) * math.pi / 4) * 1.414, gain * math.sin((pan + 1) * math.pi / 4) * 1.414
    np.add.at(L, idx, sig * gl); np.add.at(R, idx, sig * gr)

def t_(sec): return np.arange(int(sec * SR)) / SR
def midi(n): return 440.0 * 2 ** ((n - 69) / 12)

def lowpass(x, cutoff):
    a = math.exp(-2 * math.pi * cutoff / SR); y = np.empty_like(x); acc = 0.0
    for i, v in enumerate(x): acc = (1 - a) * v + a * acc; y[i] = acc
    return y

def env(t, a, d, s, r_start, r):
    e = np.where(t < a, t / a, np.where(t < a + d, 1 - (1 - s) * (t - a) / d, s))
    return e * np.where(t > r_start, np.clip(1 - (t - r_start) / r, 0, 1), 1)

# ---------------------------------------------------------------- drums
def kick():
    t = t_(0.45)
    f = 45 + 70 * np.exp(-t * 38)
    ph = 2 * math.pi * np.cumsum(f) / SR
    return np.sin(ph) * np.exp(-t * 7.5) + 0.25 * np.sin(ph * 2) * np.exp(-t * 30)

def clap():
    t = t_(0.28)
    n = rng.standard_normal(len(t))
    n = n - lowpass(n, 900)                       # high-pass
    bursts = sum(np.exp(-np.maximum(t - k * 0.011, 0) * 60) * (t >= k * 0.011) for k in range(3))
    return n * (0.35 * bursts + np.exp(-t * 16)) * 0.5

def hat(open_=False):
    t = t_(0.25 if open_ else 0.06)
    n = rng.standard_normal(len(t)); n = n - lowpass(n, 6500)
    return n * np.exp(-t * (14 if open_ else 70)) * 0.35

for b in range(16):
    add(kick(), b, 0, 0.95)
    if b % 2 == 1: add(clap(), b, 0.05, 0.55)
    add(hat(), b + 0.5, 0.35, 0.5)
    add(hat(), b + 0.25, 0.3, 0.18); add(hat(), b + 0.75, 0.3, 0.18)
    if b % 4 == 3: add(hat(True), b + 0.5, -0.3, 0.35)

# ---------------------------------------------------------------- harmony: C – G – Am – F
CHORDS = [(48, [60, 64, 67]), (43, [59, 62, 67]), (45, [60, 64, 69]), (41, [60, 65, 69])]

def bass_note(n, dur):
    t = t_(dur)
    f = midi(n)
    ph = 2 * math.pi * f * t
    saw = 2 * ((f * t) % 1) - 1
    sig = 0.6 * np.sin(ph) + 0.35 * saw
    sig = lowpass(sig, 380 + 900 * np.exp(-t * 20).mean())
    return sig * env(t, 0.004, 0.08, 0.7, dur - 0.03, 0.03)

def stab(notes, dur):
    t = t_(dur); sig = np.zeros(len(t))
    for n in notes:
        for det in (-0.12, 0.0, 0.12):
            f = midi(n + 12) * 2 ** (det / 12)
            sig += 2 * ((f * t + rng.random()) % 1) - 1
    sig = lowpass(sig / (len(notes) * 3), 2600)
    return sig * env(t, 0.005, 0.12, 0.35, dur - 0.05, 0.05)

def pad(notes, dur):
    t = t_(dur); sig = np.zeros(len(t))
    for n in notes:
        for det in (-0.08, 0.08):
            f = midi(n) * 2 ** (det / 12); sig += np.sin(2 * math.pi * f * t + rng.random() * 6)
    return sig / (len(notes) * 2) * env(t, 0.4, 0.2, 0.8, dur - 0.4, 0.4)

for bar, (root, notes) in enumerate(CHORDS):
    b0 = bar * 4
    # bass: octave-bouncing eighths
    for k in range(8):
        add(bass_note(root + (12 if k % 2 else 0), BEAT / 2 * 0.92), b0 + k * 0.5, 0, 0.55)
    # off-beat chord stabs
    for k in range(4): add(stab(notes, BEAT * 0.35), b0 + k + 0.5, -0.15 if k % 2 else 0.15, 0.32)
    add(pad(notes, BEAT * 4), b0, 0, 0.12)

# ---------------------------------------------------------------- lead: a bright little hook (bars 3–4 answer bars 1–2)
def pluck(n, dur):
    t = t_(dur); f = midi(n)
    sq = np.sign(np.sin(2 * math.pi * f * t)) * 0.5 + 0.5 * np.sin(2 * math.pi * f * 2 * t)
    return lowpass(sq, 3200) * np.exp(-t * 6) * env(t, 0.003, 0.05, 1, dur - 0.02, 0.02)

HOOK = [  # (beat, midi note, beats)
    (0, 72, .5), (.5, 76, .5), (1, 79, .5), (2, 76, .5), (2.5, 79, 1),
    (4, 74, .5), (4.5, 79, .5), (5, 83, .5), (6, 81, .5), (6.5, 79, 1),
    (8, 76, .5), (8.5, 81, .5), (9, 84, .5), (10, 83, .5), (10.5, 81, 1),
    (12, 77, .5), (12.5, 81, .5), (13, 84, .5), (14, 83, .25), (14.25, 81, .25), (14.5, 79, 1.5),
]
for b, n, d in HOOK:
    add(pluck(n, d * BEAT), b, 0.2, 0.22)
    add(pluck(n, d * BEAT) * 0.35, b + 0.75, -0.45, 0.22)       # dotted-eighth echo

# ---------------------------------------------------------------- master
mix = np.stack([L, R], axis=1)
mix = np.tanh(mix * 1.1) / np.tanh(1.1)                         # gentle glue
mix *= 10 ** (-1.0 / 20) / np.max(np.abs(mix))                   # peak −1 dBFS
pcm = (mix * 32767).astype(np.int16)
out = sys.argv[1] if len(sys.argv) > 1 else "loop.wav"
with wave.open(out, "wb") as w:
    w.setnchannels(2); w.setsampwidth(2); w.setframerate(SR); w.writeframes(pcm.tobytes())
rms = 20 * math.log10(np.sqrt(np.mean(mix ** 2)) + 1e-12)
jump = np.abs(mix[0] - mix[-1]).max()
print(f"{out}: {N} samples = {N / SR:.3f} s, RMS {rms:.1f} dBFS, loop-point step {jump:.4f}")
