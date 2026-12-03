"""
Explainer videos hosted by PHIL, one per app (1080p30 MP4, made offline on this PC).

    python tools/phil/explainers.py act [app ...]                      (his moves, from the voice: out/videos/tmp/<app>_perf.json)
    blender -b -P tools/phil/phil_host.py -- tools/phil/out/host tools/phil/out/videos/tmp/<app>_perf.json ...      (PHIL himself)
    out/videos/tmp/<app>_<scene>.wav: PHIL's voice, made outside this repo. `explainers.py voice` makes a plain Piper stand-in.
    python tools/phil/explainers.py stills | render [app ...]
"""
import os, re, sys, math, json, hashlib, wave, glob, zipfile, subprocess
HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(os.path.dirname(HERE))
OUT = os.path.join(HERE, 'out', 'videos'); TMP = os.path.join(OUT, 'tmp'); os.makedirs(TMP, exist_ok=True)
SHOTS = os.environ.get('EXPLAINER_SHOTS', '')       # folder with pictures of the apps
FFMPEG = r'C:\Program Files\Shutter Encoder\Library\ffmpeg.exe'
W, H, FPS, PANEL = 1920, 1080, 30, 600

# the spoken text is spelled the way the voice says it best (Pee-Pee-Tee, Sen-tree); the text on screen is not
# scene: (heading, what PHIL says, kind, data)   kind: title | flow (boxes) | cards (points) | shot (picture, crop 0-1)
APPS = {
 'suite': ('Production+', '#FF5A4D', 'prodplus_256.png', 'The whole crew in one launcher', [
  ('Production+', "{wide}Ayy, how you doin'? {chest}I'm Phil, and this is my neighbourhood. {side}Production plus. {:skeptic}The whole crew, in one place, {pinch}so even you can find 'em.", 'title', ''),
  ('One launcher', "{side}Every app's on one screen. {chop}Open it, jump to it, close it. {:brow}It asks before it closes anything, {head}'cause I know how you are.", 'shot', ('launch_110.png', (0, 0, 1, 1))),
  ('Meet the crew', "{count}Pee-Pee-Tee plus sends your slides. {side}Placeholder plus stands in for your cameras. {chop}Prompt plus scrolls the script. {pinch}Timer plus keeps everybody on time. {shrug}Interpret plus handles English and French. {wide}Captions plus writes down every word. {point}And Sen-tree plus watches every Pee-Cee.", 'flow', ['Your show', 'Production+', 'Slides and cameras|Scripts and timers|French and captions|Watching every PC']),
  ('See who is connected', "{pinch}See the little circles? Each one's an En-Dee-Eye feed. {point}Filled in means somebody's gettin' it. Empty? {shrug}Nobody's watchin'. {:flat}Don't take it personal.", 'cards', ['Each ring is an NDI feed', 'Filled: something is receiving it', 'For PPT+, Prompt+ and Timer+']),
  ('Move it, update it', "{chop}New Pee-Cee? Export all, import all, done. {side}Updates come right through the launcher, and the Companion module's one button. {:roll}You do know what a button is, {shrug}right?", 'cards', ['Export all, Import all', 'Updates from GitHub', 'Install the Companion module']),
  ('Production+', "{cross}That's Production plus. {kiss}My crew knows their job. {:skeptic}{point}Now let's see if you know yours.", 'title', '')]),
 'ppt': ('PPT+', '#F2306F', 'pptplus_256.png', 'PowerPoint over NDI', [
  ('PPT+', "{point}Ayy, how you doin'? {chest}Phil here. {:skeptic}You still runnin' a show by lookin' over some guy's laptop? {away}Get outta here. {side}This is Pee-Pee-Tee plus.", 'title', ''),
  ('Four feeds from one deck', "{:squint}It reads the deck PowerPoint's already showin', and {count}sends you four feeds over En-Dee-Eye. The slide with the sound, the next slide, the notes, and a mirrored teleprompter. {shrug}Four. {:brow}You need me to count 'em again?", 'flow', ['PowerPoint', 'PPT+', 'Slide + audio|Next slide|Notes|Teleprompter']),
  ('Drive it from anywhere', "{point}Open the web remote on any phone, tablet or Pee-Cee on your network. {chop}Scroll the notes, change slides, and run the prompter. {:roll}So sit down already, {drop}nobody needs you runnin' across the stage.", 'cards', ['Web remote, scan the QR code', 'Scroll notes and prompter', 'Change slides']),
  ('Voice follow', "{pinch}Turn on voice follow, and the notes scroll with the speaker. {:brow}When they slow down, it slows down. {wide}And it all runs offline, on your own Pee-Cee. {flick}No internet, no excuses.", 'cards', ['Follows the words or the pace', 'Any mic: NDI or local input', 'Works without internet']),
  ('Open decks remotely', "{chop}Pick one show folder, and the remote can open, present and close the decks inside it. {head}Worried about wise guys? {point}Put a key on it.", 'cards', ['One show folder, set on the PC', 'Open, present and close', 'Optional key']),
  ('PPT+', "{cross}That's Pee-Pee-Tee plus. {kiss}Slides, notes, prompter. Beautiful. {:wink}{away}Now go do somethin' useful.", 'title', '')]),
 'placeholder': ('Placeholder+', '#3B5BFF', 'placeholderplus_256.png', 'Camera stand-ins and test signal', [
  ('Placeholder+', "{wide}Ayy, {:flat}lemme guess. {shrug}No cameras yet, and you're just standin' there. {side}This is Placeholder plus.", 'title', ''),
  ('Build the show early', "{count}It sends as many as twelve fake cameras over En-Dee-Eye. {chop}So build your switcher and label everything now, {pinch2}not five minutes before doors, like last time.", 'flow', ['Placeholder+', 'NDI', 'CAM 1|CAM 2|CAM 3|up to CAM 12']),
  ('Barely touches the network', "{:squint}Each one sends one frame a second. {pinchL}One! {:brow}And nothin' at all till somethin' connects. {flick}Your network won't even know it's there.", 'cards', ['1 frame a second', 'Nothing sent until connected', 'Turn each camera on or off']),
  ('A proper test signal', "{side}You want a test signal? Colour bars, greyscale ramp, or black with a clock. {chop}You get line up tone, a stereo ident, the works. {:skeptic}If your left and right are backwards after this, {shrug}that's on you.", 'cards', ['Colour bars, ramp or clock', 'Tone at 400 Hz or 1 kHz', 'Stereo ident']),
  ('And me, dancing', "{chest}And then there's me, dancin'. {kiss}You're welcome. {point}You can save me as a video file too, or the bars and tone, {:grin}if you got any taste.", 'loop', ''),
  ('Placeholder+', "{cross}That's Placeholder plus. {point}Be ready before the cameras are. {:roll}For once in your life.", 'title', '')]),
 'prompt': ('Prompt+', '#13B57A', 'promptplus_256.png', 'Script prompter with voice follow', [
  ('Prompt+', "{point}Ayy, listen up. {:skeptic}Your presenter says they know the script. {away}They don't. {side}This is Prompt plus.", 'title', ''),
  ('Write it or import it', "{chop}Write the script here, or bring in text, Word files, or PowerPoint notes. {count}Mark your sections, and put the stage directions in brackets. {:flat}Brackets. {pinch}It ain't complicated.", 'shot', ('prompt_dark.png', (0, .1, .6, 1))),
  ('Two feeds, same line breaks', "{wide}You get two feeds. {chop}One's mirrored for the glass, and one's for the stage manager. {pinch2}The lines break in the same place on both, {:squint}so nobody's arguin' about where we are.", 'flow', ['Your script', 'Prompt+', 'Prompter, mirrored|DSM, with info bar']),
  ('Run it your way', "{point}Run it with the keyboard, the mouse wheel, or your phone. {head}Or turn on voice follow, and it moves when they talk. {:brow}They ramble? {shrug}What do you want from me? I'm a robot.", 'cards', ['Keyboard, wheel or web remote', 'Voice follow, offline', 'Skips cues and section titles']),
  ('Prompt mode', "{side}Prompt mode gives you one big live picture. {chop}Somebody changes a line at the last second? {:roll}They always do. {pinch}Pause it, fix it right there, and keep movin'.", 'cards', ['Big operator view, F9', 'Edit while paused', 'Drag to set side margins']),
  ('Prompt+', "{cross}That's Prompt plus. {kiss}Makes anybody sound smart. {:wink}{shrug}Well. Almost anybody.", 'title', '')]),
 'timer': ('Timer+', '#FF8A1F', 'timerplus_256.png', 'Timers and clocks over NDI', [
  ('Timer+', "{pinch2}Ayy! You're over time already, and I just got here. {chest}I'm Phil. {side}This is Timer plus.", 'title', ''),
  ('Everything in one view', "{wide}The speaker timer is big. Real big. {point}The production clock and the time of day always sit right beside it. {:flat}So don't go tellin' me you didn't see it.", 'shot', ('timer_dark.png', (0, 0, 1, 1))),
  ('Colours that warn you', "{count}Green means you're good. Yellow means wrap it up. {chop}Red means get off my stage. {:brow}Keep talkin', and it counts how late you are. {pinch}In front of everybody.", 'cards', ['Green, yellow, red', 'Counts into over time', 'Drag the marker to change the time']),
  ('Add your own timers', "{chop}Hit Add timer, and make as many as you want. {count}Count down, count up, or down to a time of day. {shrug}Every one gets its own label and colours. {:skeptic}Name 'em somethin' better than timer two, would you?", 'cards', ['Count down or count up', 'Count down to a time', 'Own label, name and colours']),
  ('Overlays and buttons', "{side}Every clock can be its own see through En-Dee-Eye feed. {point}Get the Companion module, and your timers go right on your buttons. {kiss}One press. Done.", 'flow', ['Companion or web remote', 'Timer+', 'Speaker timer|Clocks|Your timers']),
  ('Timer+', "{cross}That's Timer plus. {flick}The speaker thinks they're special? {:squint}{point}The clock don't care.", 'title', '')]),
 'captions': ('Captions+', '#14B4E6', 'captionsplus_256.png', 'Live captions over NDI', [
  ('Captions+', "{shrug}Ayy, what's the matter? {:brow}You didn't catch that? {point}That's why you need captions. {side}This is Captions plus.", 'title', ''),
  ('From mixer to screen', "{chop}Feed it audio from your mixer. It listens, writes the words, {wide}and sends 'em out as a see through En-Dee-Eye feed. {:flat}It listens better than you do.", 'flow', ['Mixer audio', 'Captions+', 'Transparent NDI captions']),
  ('Words you can trust', "{head}It don't just blurt stuff out, like some people. {pinch}It checks a word a few times before it shows it. {count}Want it faster? Check less. Want it right? Check more. {side}And it can use your graphics card to keep up.", 'cards', ['Confirms words before showing', 'Choose speed or accuracy', 'Runs on the graphics card or CPU']),
  ('Know who is talking', "{point}Give every mic a name and a colour. {chop}The glossary fixes names and acronyms. {:skeptic}And if somebody's got a dirty mouth, {flick}it can cover the swearin'. {chest}Don't look at me.", 'cards', ['Speaker names and colours', 'Glossary for names', 'Censor and sound tags']),
  ('Style it', "{side}Roll up, pop on, size, position, outline, shadow, box. {pinch2}Make it look good! {:roll}Yellow on white? {away}Get outta here.", 'shot', ('cap_light.png', (.36, .545, 1, .95))),
  ('Captions+', "{cross}That's Captions plus. {wide}Every word, on screen. {:wink}{point}Even the dumb ones.", 'title', '')]),
 'interpret': ('Interpret+', '#9B6BFF', 'interpretplus_256.png', 'English and French. Work in progress', [
  ('Interpret+', "{point}Ayy, how you doin'? {:brow}You want that in French? {shrug}I don't speak French. {side}This does. Interpret plus. {:flat}It's still a work in progress, so take it easy.", 'title', ''),
  ('Two channels, always on', "{chop}It listens to the floor. English goes straight through on the English channel, {side}and gets spoken in French on the other one. {pinch}They switch to French? It flips. {wide}Two channels, always on.", 'flow', ['Floor audio', 'Interpret+', 'EN channel|FR channel']),
  ('You stay in control', "{count}Pick an output for each channel, mute either one, and solo whatever you want in your headphones. {chest}You're the boss. {:skeptic}{shrug}Apparently.", 'cards', ['An output for each channel', 'Mute EN or FR', 'Solo in your headphones']),
  ('Transcript and glossary', "{side}Both languages land in a live transcript, and you can export it. {pinchL}The glossary keeps the names right. {:squint}Get the big boss's name wrong once, {chop}and they remember it forever.", 'cards', ['Live transcript', 'Export TXT or SRT', 'Glossary and show presets']),
  ('Runs on your PC', "{point}It runs on this Pee-Cee's graphics card. {head}It needs one big download first, about five gigs. {:roll}So do it at home, {pinch2}not on the hotel wifi, ten minutes before the show!", 'cards', ['Free local engine', 'One download, about 5 GB', 'Adjustable lookahead']),
  ('Interpret+', "{cross}That's Interpret plus. {flick}It's still learnin'. {:squint}{point}So rehearse it first. I ain't coverin' for you.", 'title', '')]),
 'sentry': ('Sentry+', '#FFC814', 'sentryplus_256.png', 'Every show PC in one window', [
  ('Sentry+', "{:squint}Hey you, I see you. {point}I see everybody. {side}This is Sen-tree plus. {cross}It watches every Production plus Pee-Cee on your network.", 'title', ''),
  ('One window, every PC', "{chop}There's a little agent on each Pee-Cee. {wide}Sen-tree finds 'em all, and tells you what's runnin', and how many receivers the feeds got. {:flat}No more walkin' around like a tourist.", 'flow', ['Agent on each PC', 'Sentry+', 'Apps|Receivers|Health']),
  ('Launch and stop', "{point}Launch an app on another Pee-Cee from right here. {chest}Or close one, nice and polite, like a gentleman. {:brow}It crashes? {pinch}It can start it back up {flick}before anybody opens their mouth.", 'cards', ['Launch remotely', 'Graceful stop, never a kill', 'Restart after a crash']),
  ('Health at a glance', "{count}It watches the processor, the memory, the graphics card and the network link. {side}You see it all in one place. {:skeptic}If somethin' goes wrong, it goes in the log. {pinch2}So don't tell me yesterday was fine.", 'cards', ['CPU, RAM, GPU and disk', 'Network link check', 'Alert log']),
  ('PowerPoint from your seat', "{chop}Open, present and close the decks in a Pee-Cee's show folder, from your chair. {shrug}Can't remember which Pee-Cee is which? {:roll}Unbelievable. {point}Hit Identify, and it puts the name on the screen.", 'cards', ['Open, present, close decks', 'Identify a PC', 'Open web remotes']),
  ('Sentry+', "{cross}That's Sen-tree plus. {head}I got eyes everywhere. {:wink}{point}So behave.", 'title', '')]),
}
say = lambda text: ' '.join(re.sub(r'\{[^}]*\}', '', text).split())       # {pinch} is a gesture and {:squint} an expression, on the word that follows
wav = lambda app, i: os.path.join(TMP, f'{app}_{i}.wav')

def voice():
    from piper import PiperVoice
    m = glob.glob(os.path.join(ROOT, 'InterpretPlus/pack-build/models/piper/**/en_US-ljspeech-high.onnx'), recursive=True)[0]
    v = PiperVoice.load(m)
    for a, d in APPS.items():
        for i, s in enumerate(d[4]):
            with wave.open(wav(a, i), 'wb') as w: v.synthesize_wav(say(s[1]), w)
    print('voice ok')

if sys.argv[1:2] == ['voice']: voice(); sys.exit()

import numpy as np
from PIL import Image, ImageDraw, ImageFont
def font(n, bold=True):
    f = ImageFont.truetype(r'C:\Windows\Fonts\bahnschrift.ttf', n)
    try: f.set_variation_by_name('Bold SemiCondensed' if bold else 'SemiBold SemiCondensed')
    except Exception: pass
    return f
rgb = lambda h: tuple(int(h[k:k + 2], 16) for k in (1, 3, 5))
ease = lambda x: 1 - (1 - min(1, max(0, x))) ** 3
BG, CARD, TXT, DIM = (14, 14, 17), (28, 28, 34), (245, 245, 248), (160, 160, 172)

def wrap(text, f, width):
    out, line = [], ''
    for w in text.split():
        t = (line + ' ' + w).strip()
        if f.getlength(t) > width and line: out.append(line); line = w
        else: line = t
    return out + [line]

class Phil:
    """PHIL's pictures from phil_host.py, with his face drawn on the screen in every frame: eyes, brows and a mouth shaped by the words."""
    def __init__(s, key):
        s.dir = os.path.join(HERE, 'out', 'host'); s.acts = json.load(open(os.path.join(TMP, key + '_perf.json'))); s.spots = json.load(open(os.path.join(s.dir, key, 'face.json')))
    def sketch(s, v):
        """The flat face, 540 x 380, white on see-through."""
        eL, eR, bL, bR, aL, aR, gx, gy, smile, w, o, rnd, teeth = v; im = Image.new('L', (1080, 760), 0); d = ImageDraw.Draw(im); T = 46
        for cx, e, br, sl, sx in ((290, eL, bL, aL, 1), (790, eR, bR, aR, -1)):
            cx += gx * 34; cy = 290 + gy * 34; h = max(14, 108 * e); d.rounded_rectangle((cx - 64, cy - h, cx + 64, cy + h), radius=min(64, h), fill=255)
            y = 122 - br * 46; k = sl * 84; a, b = (cx - sx * 112, y - k / 2), (cx + sx * 112, y + k / 2); d.line((a, b), fill=255, width=40)
            for q in (a, b): d.ellipse((q[0] - 20, q[1] - 20, q[0] + 20, q[1] + 20), fill=255)
        cx, cy, W2 = 540 + gx * 14, 575, 235 * w
        if o < .1:
            P = [(cx + W2 * u, cy + smile * 84 * (1 - u * u) - smile * 30) for u in np.linspace(-1, 1, 40)]; d.line(P, fill=255, width=T, joint='curve')
            for q in (P[0], P[-1]): d.ellipse((q[0] - T / 2, q[1] - T / 2, q[0] + T / 2, q[1] + T / 2), fill=255)
        else:
            H2 = 40 + 122 * o; n = 2 if rnd > .5 else 2.6; A = np.linspace(0, 2 * np.pi, 80); lift = max(0, smile) * 26 * (1 - rnd)
            def ring(a, b): return [(cx + a * np.sign(np.cos(q)) * abs(np.cos(q)) ** (2 / n), cy + b * np.sign(np.sin(q)) * abs(np.sin(q)) ** (2 / n) - lift * (np.cos(q) ** 2) + lift / 2) for q in A]
            d.polygon(ring(W2, H2), fill=255); d.polygon(ring(max(8, W2 - 36), max(5, H2 - 36)), fill=0)
            if teeth > .4 and H2 > 34:      # upper teeth
                t = Image.new('L', im.size, 0); ImageDraw.Draw(t).polygon(ring(W2 - 36, H2 - 36), fill=255); ImageDraw.Draw(t).rectangle((0, cy - H2 + 36 + min(52, H2 * .5), 1080, 760), fill=0); im.paste(225, (0, 0), t)
        return im.reduce(2)
    def draw(s, t):
        k = min(int(t * FPS + .5), len(s.acts) - 1); im = Image.open(os.path.join(s.dir, 'pose', hashlib.md5(json.dumps(s.acts[k]['body']).encode()).hexdigest() + '.png')).convert('RGBA'); P = np.array(s.spots[k])
        x0, y0 = np.floor(P.min(0)).astype(int); x1, y1 = np.ceil(P.max(0)).astype(int); S = 2; D = (P - (x0, y0)) * S; Q = [(0, 0), (540, 0), (540, 380), (0, 380)]
        A = []; B = []
        for (x, y), (u, w) in zip(D, Q): A += [[x, y, 1, 0, 0, 0, -u * x, -u * y], [0, 0, 0, x, y, 1, -w * x, -w * y]]; B += [u, w]
        c = np.linalg.solve(np.array(A, float), np.array(B, float)); fc = s.sketch(s.acts[k]['face']).transform(((x1 - x0) * S, (y1 - y0) * S), Image.PERSPECTIVE, c, Image.BICUBIC).reduce(S)
        im.paste((255, 255, 255, 255), (int(x0), int(y0)), fc)
        return im

def levels(path):
    w = wave.open(path); r = w.getframerate(); a = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(float)
    n = r // FPS; a = a[:len(a) // n * n].reshape(-1, n); e = np.sqrt((a ** 2).mean(1)); e = np.clip(e / (np.percentile(e, 92) + 1), 0, 1)
    return np.convolve(e, [.25, .5, .25], 'same'), len(a) / FPS

class Video:
    def __init__(s, key, act=False):
        s.key = key; s.name, col, logo, s.tag, s.scenes = APPS[key]; s.col = rgb(col); s.ink = (255, 255, 255) if col == '#3B5BFF' else (14, 14, 17)
        s.logo = Image.open(os.path.join(ROOT, 'ProductionPlus', 'Assets', logo)).convert('RGBA')
        s.plan, t = [], 0
        for i, _ in enumerate(s.scenes):
            e, d = levels(wav(key, i)); d = math.ceil((d + .9) * FPS) / FPS; s.plan.append((t, d, e)); t += d      # whole frames, so a scene's pictures fit wherever it starts
        s.total = t; s.cache = {}
        if act:
            import phil_perform
            fr = phil_perform.perform(key, s.plan, s.scenes, [json.load(open(wav(key, i)[:-4] + '.json')) for i in range(len(s.scenes))]); json.dump(fr, open(os.path.join(TMP, key + '_perf.json'), 'w')); return
        s.phil = Phil(key)
        s.loop = zipfile.ZipFile(os.path.join(ROOT, 'CamPlus', 'Assets', 'phil_loop.zip')) if any(x[2] == 'loop' for x in s.scenes) else None
        sky = np.linspace(0, 1, H)[:, None, None]; c = np.array(s.col, float)
        s.panel = Image.fromarray(np.broadcast_to((c + (255 - c) * (.62 - .35 * sky)).astype(np.uint8), (H, PANEL, 3)).copy())
    def layer(s, key, size, paint):
        if key not in s.cache:
            im = Image.new('RGBA', size, (0, 0, 0, 0)); paint(im, ImageDraw.Draw(im)); s.cache[key] = im
        return s.cache[key]
    def put(s, f, im, x, y, p):
        """slide in from the right while fading up"""
        if p <= 0: return
        if p < 1: im = im.copy(); im.putalpha(im.getchannel('A').point(lambda v: int(v * p)))
        f.paste(im, (int(x + 60 * (1 - p)), int(y)), im)
    def box(s, i, n, text, w, h, on):
        def paint(im, d):
            d.rectangle((0, 0, w, h), fill=s.col if on else CARD)
            fs = 46
            while fs > 24 and (len(L := wrap(text, font(fs), w - 40)) * fs * 1.15 > h - 16 or max(font(fs).getlength(q) for q in L) > w - 30): fs -= 2
            y = h / 2 - (len(L) - 1) * fs * .575
            for q in L: d.text((w / 2, y), q, font=font(fs), fill=s.ink if on else TXT, anchor='mm'); y += fs * 1.15
        return s.layer(('b', i, n), (w + 1, h + 1), paint)
    def frame(s, t):
        i = max(k for k, p in enumerate(s.plan) if p[0] <= t); t0, dur, lev = s.plan[i]; u = t - t0; head, _, kind, data = s.scenes[i]
        f = Image.new('RGB', (W, H), BG); f.paste(s.panel, (0, 0)); ph = s.phil.draw(t)
        f.paste(ph, (0, 0), ph)
        X, RW = PANEL + 80, W - PANEL - 160
        if kind == 'title':
            p = ease(u / .6); lg = s.layer('logo', (300, 300), lambda im, d: im.paste(s.logo.resize((300, 300), Image.LANCZOS)))
            s.put(f, lg, X, 250, p)
            s.put(f, s.layer('name', (RW, 190), lambda im, d: d.text((0, 10), s.name, font=font(150), fill=TXT)), X, 570, ease((u - .2) / .6))
            s.put(f, s.layer('tag', (RW, 80), lambda im, d: d.text((4, 8), s.tag, font=font(52, False), fill=s.col)), X, 765, ease((u - .5) / .6))
        else:
            s.put(f, s.layer(('h', i), (RW, 120), lambda im, d: d.text((0, 10), head, font=font(80), fill=TXT)), X, 90, ease(u / .5))
            d = ImageDraw.Draw(f); d.rectangle((X, 212, X + int(220 * ease(u / .8)), 222), fill=s.col)
            if kind == 'cards':
                for k, c in enumerate(data):
                    def paint(im, d, k=k, c=c):
                        d.rectangle((0, 0, RW, 200), fill=CARD); d.ellipse((40, 45, 150, 155), fill=s.col); d.text((95, 101), str(k + 1), font=font(64), fill=s.ink, anchor='mm')
                        fs = 58
                        while font(fs).getlength(c) > RW - 230: fs -= 2
                        d.text((195, 101), c, font=font(fs), fill=TXT, anchor='lm')
                    s.put(f, s.layer(('c', i, k), (RW + 1, 201), paint), X, 290 + k * 225, ease((u - .4 - k * (dur - 2) / 3.2) / .5))
            elif kind == 'flow':
                outs = data[2].split('|'); bw = 310; mid = 610; gap = (RW - 3 * bw) // 2; oh = min(170, 640 // len(outs) - 24)
                for k in (0, 1): s.put(f, s.box(i, k, data[k], bw, 230, k == 1), X + k * (bw + gap), mid - 115, ease((u - .3 - k * .9) / .5))
                for k, o in enumerate(outs):
                    y = mid + (k - (len(outs) - 1) / 2) * (oh + 24); p = ease((u - 2.2 - k * .7) / .5)
                    s.put(f, s.box(i, 2 + k, o, bw, oh, False), X + 2 * (bw + gap), y - oh / 2, p)
                    if p >= 1:
                        a, b = X + 2 * bw + gap + 8, X + 2 * (bw + gap) - 8; d.line((a, mid + (y - mid) * .15, b, y), fill=DIM, width=5)
                        q = (u * .8 + k * .23) % 1; cx, cy = a + (b - a) * q, mid + (y - mid) * (.15 + .85 * q); d.ellipse((cx - 11, cy - 11, cx + 11, cy + 11), fill=s.col)
                if u > 1.8:
                    a, b = X + bw + 8, X + bw + gap - 8; d.line((a, mid, b, mid), fill=DIM, width=5); cx = a + (b - a) * (u * .8 % 1); d.ellipse((cx - 11, mid - 11, cx + 11, mid + 11), fill=s.col)
            elif kind == 'shot':
                def load(im, d):
                    q = Image.open(os.path.join(SHOTS, data[0])).convert('RGB'); c = data[1]; q = q.crop((int(c[0] * q.width), int(c[1] * q.height), int(c[2] * q.width), int(c[3] * q.height)))
                    z = min((RW - 8) / q.width, 742 / q.height); q = q.resize((int(q.width * z), int(q.height * z)), Image.LANCZOS)
                    d.rectangle((0, 0, q.width + 7, q.height + 7), fill=s.col); im.paste(q, (4, 4))
                s.put(f, s.layer(('s', i), (RW, 750), load), X, 275, ease((u - .4) / .7))
            elif kind == 'loop':
                import io
                q = Image.open(io.BytesIO(s.loop.read(f'frames/f{int(t * 30) % 240:03d}.jpg'))).convert('RGB'); q = q.resize((RW, RW * q.height // q.width), Image.LANCZOS)
                f.paste(q, (X, 275)); d.rectangle((X, 275, X + RW, 275 + q.height), outline=s.col, width=4)
        ImageDraw.Draw(f).rectangle((PANEL, H - 10, PANEL + int((W - PANEL) * t / s.total), H), fill=s.col)
        return f
    def render(s):
        with zipfile.ZipFile(os.path.join(ROOT, 'CamPlus', 'Assets', 'phil_loop.zip')) as z: m = os.path.join(TMP, s.key + '_music.wav'); open(m, 'wb').write(z.read('loop.wav'))
        r = wave.open(wav(s.key, 0)).getframerate(); a = np.zeros(int(s.total * r) + r, np.int16)      # the whole voice track
        for i, (t0, _, _) in enumerate(s.plan):
            w = wave.open(wav(s.key, i)); b = np.frombuffer(w.readframes(w.getnframes()), np.int16); k = int((t0 + .25) * r); a[k:k + len(b)] = b
        v = os.path.join(TMP, s.key + '_voice.wav'); w = wave.open(v, 'wb'); w.setparams((1, 2, r, 0, 'NONE', '')); w.writeframes(a.tobytes()); w.close()
        out = os.path.join(OUT, s.name + ' explained.mp4')
        p = subprocess.Popen([FFMPEG, '-y', '-loglevel', 'error', '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-s', f'{W}x{H}', '-r', str(FPS), '-i', '-', '-i', v, '-stream_loop', '-1', '-i', m,
            # quiet music, ducked to silence at the end
            '-filter_complex', f'[1:a]aresample=48000,volume=1.0,aformat=channel_layouts=stereo[v];[2:a]aresample=48000,volume=0.07,afade=t=out:st={s.total - 1.5:.2f}:d=1.5[m];[v][m]amix=inputs=2:duration=longest:dropout_transition=0,volume=1.8,alimiter=limit=0.9[a]',
            '-map', '0:v', '-map', '[a]', '-t', f'{s.total:.2f}', '-vf', 'scale=out_color_matrix=bt709:out_range=tv', '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709', '-color_range', 'tv',
            '-c:v', 'libx264', '-preset', 'fast', '-crf', '19', '-bf', '0', '-g', '15',      # a whole frame every half second: the launcher's pop-out shows a broken picture until the first one it catches
             '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '192k', '-movflags', '+faststart', out], stdin=subprocess.PIPE)
        for k in range(int(s.total * FPS)): p.stdin.write(s.frame(k / FPS).tobytes())
        p.stdin.close(); assert p.wait() == 0, s.key
        print(s.name, f'{s.total:.0f} s, {os.path.getsize(out) / 1e6:.1f} MB', flush=True)

if __name__ == '__main__':
    todo = sys.argv[2:] or list(APPS)
    if sys.argv[1] == 'act':
        for a in todo: Video(a, act=True); print(a, 'acted')
    elif sys.argv[1] == 'stills':
        S = Image.new('RGB', (6 * 400, 225 * len(todo)))
        for r, a in enumerate(todo):
            v = Video(a)
            for i, (t0, d, _) in enumerate(v.plan): S.paste(v.frame(t0 + d - 1.2).resize((396, 222), Image.LANCZOS), (i * 400, r * 225))
            print(a, f'{v.total:.0f} s')
        S.save(os.path.join(TMP, 'stills.png'))
    else:
        ps = [subprocess.Popen([sys.executable, __file__, 'one', a]) for a in todo] if sys.argv[1] == 'render' else []
        if ps: sys.exit(max(p.wait() for p in ps))
        for a in todo: Video(a).render()
