"""
Explainer videos hosted by PHIL, one per app (1080p30 MP4, made offline on this PC).

    InterpretPlus/pack-build/py/Scripts/python.exe tools/phil/explainers.py voice          (Piper speaks every scene)
    python tools/phil/explainers.py stills | render [app ...]
"""
import os, sys, math, json, wave, glob, zipfile, subprocess
HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(os.path.dirname(HERE))
OUT = os.path.join(HERE, 'out', 'videos'); TMP = os.path.join(OUT, 'tmp'); os.makedirs(TMP, exist_ok=True)
SHOTS = os.environ.get('EXPLAINER_SHOTS', '')       # folder with pictures of the apps
FFMPEG = r'C:\Program Files\Shutter Encoder\Library\ffmpeg.exe'
W, H, FPS, PANEL = 1920, 1080, 30, 600

# scene: (heading, what PHIL says, kind, data)   kind: title | flow (boxes) | cards (points) | shot (picture, crop 0-1)
APPS = {
 'ppt': ('PPT+', '#F2306F', 'pptplus_256.png', 'PowerPoint over NDI', [
  ('PPT+', "Hi, I'm Phil. This is P P T plus. It takes your PowerPoint show and sends it to your switcher over N D I.", 'title', ''),
  ('Four feeds from one deck', "It reads the presentation that PowerPoint is showing, and sends four feeds: the current slide with its sound, the next slide, the speaker notes, and a mirrored teleprompter.", 'flow', ['PowerPoint', 'PPT+', 'Slide + audio|Next slide|Notes|Teleprompter']),
  ('Drive it from anywhere', "Open the web remote on any phone, tablet or P C on your network. Scroll the notes, change slides, and run the prompter.", 'cards', ['Web remote, scan the QR code', 'Scroll notes and prompter', 'Change slides']),
  ('Voice follow', "Turn on voice follow, and the notes scroll with the speaker. The speech recognition runs offline, on your own P C.", 'cards', ['Follows the words or the pace', 'Any mic: NDI or local input', 'Works without internet']),
  ('Open decks remotely', "Choose one show folder, and the remote can open, present and close the decks inside it. You can add a key if you want one.", 'cards', ['One show folder, set on the PC', 'Open, present and close', 'Optional key']),
  ('PPT+', "That's P P T plus. Slides, notes and prompter, on your network.", 'title', '')]),
 'placeholder': ('Placeholder+', '#3B5BFF', 'placeholderplus_256.png', 'Camera stand-ins and test signal', [
  ('Placeholder+', "Hi, I'm Phil. This is Placeholder plus. It gives you cameras before the cameras arrive.", 'title', ''),
  ('Build the show early', "It sends up to twelve stand in camera feeds over N D I, so you can build and label your whole switcher before load in.", 'flow', ['Placeholder+', 'NDI', 'CAM 1|CAM 2|CAM 3|up to CAM 12']),
  ('Barely touches the network', "Each stand in sends just one frame a second, and nothing at all until something connects.", 'cards', ['1 frame a second', 'Nothing sent until connected', 'Turn each camera on or off']),
  ('A proper test signal', "There's a test signal too. Colour bars, a greyscale ramp, or black with a clock, with line up tone and a stereo ident.", 'cards', ['Colour bars, ramp or clock', 'Tone at 400 Hz or 1 kHz', 'Stereo ident']),
  ('And me, dancing', "You can also send me, dancing to music. Or save me, or the bars and tone, as a video file.", 'loop', ''),
  ('Placeholder+', "That's Placeholder plus. Be ready before the cameras are.", 'title', '')]),
 'prompt': ('Prompt+', '#13B57A', 'promptplus_256.png', 'Script prompter with voice follow', [
  ('Prompt+', "Hi, I'm Phil. This is Prompt plus, a script prompter that sends its picture over N D I.", 'title', ''),
  ('Write it or import it', "Write your script here, or import text, Word files, or PowerPoint speaker notes. Mark sections, and add stage directions in brackets.", 'shot', ('prompt_dark.png', (0, .1, .6, 1))),
  ('Two feeds, same line breaks', "You get a mirrored prompter feed for the glass, and a second feed for the stage manager. Lines break in exactly the same places on both.", 'flow', ['Your script', 'Prompt+', 'Prompter, mirrored|DSM, with info bar']),
  ('Run it your way', "Run it with the keyboard, the mouse wheel, or a phone. Or let voice follow listen to the presenter, and move the text as they speak.", 'cards', ['Keyboard, wheel or web remote', 'Voice follow, offline', 'Skips cues and section titles']),
  ('Prompt mode', "Prompt mode fills the window with a big live picture. Pause, and you can edit the script right there.", 'cards', ['Big operator view, F9', 'Edit while paused', 'Drag to set side margins']),
  ('Prompt+', "That's Prompt plus. Keep your presenter on script.", 'title', '')]),
 'timer': ('Timer+', '#FF8A1F', 'timerplus_256.png', 'Timers and clocks over NDI', [
  ('Timer+', "Hi, I'm Phil. This is Timer plus. Timers and clocks, ready to lay over your picture.", 'title', ''),
  ('Everything in one view', "The speaker timer is always big. The production clock and the time of day are always there beside it.", 'shot', ('timer_dark.png', (0, 0, 1, 1))),
  ('Colours that warn you', "The speaker timer goes green, then yellow, then red, and keeps counting into over time.", 'cards', ['Green, yellow, red', 'Counts into over time', 'Drag the marker to change the time']),
  ('Add your own timers', "Press Add timer, and make as many as you need. Count down, count up, or count down to a time of day. Each one has its own label and colours.", 'cards', ['Count down or count up', 'Count down to a time', 'Own label, name and colours']),
  ('Overlays and buttons', "Every clock can be its own transparent N D I feed. And with the Companion module, you can put your custom timers on buttons.", 'flow', ['Companion or web remote', 'Timer+', 'Speaker timer|Clocks|Your timers']),
  ('Timer+', "That's Timer plus. Nobody runs over without knowing it.", 'title', '')]),
 'captions': ('Captions+', '#14B4E6', 'captionsplus_256.png', 'Live captions over NDI', [
  ('Captions+', "Hi, I'm Phil. This is Captions plus. It turns speech into live captions, on your own P C.", 'title', ''),
  ('From mixer to screen', "Feed it audio from your mixer. It listens, writes the words, and sends captions as a transparent N D I feed.", 'flow', ['Mixer audio', 'Captions+', 'Transparent NDI captions']),
  ('Words you can trust', "A word appears once repeated readings agree on it. Wait for more agreement for accuracy, or less for speed. It can use your graphics card to keep up.", 'cards', ['Confirms words before showing', 'Choose speed or accuracy', 'Runs on the graphics card or CPU']),
  ('Know who is talking', "Give each microphone channel a name and a colour. The glossary fixes names and acronyms, and swear words can be covered.", 'cards', ['Speaker names and colours', 'Glossary for names', 'Censor and sound tags']),
  ('Style it', "Choose roll up or pop on, then set the size, position, outline, shadow and box.", 'shot', ('cap_light.png', (.36, .545, 1, .95))),
  ('Captions+', "That's Captions plus. Every word, on screen.", 'title', '')]),
 'interpret': ('Interpret+', '#9B6BFF', 'interpretplus_256.png', 'English and French. Work in progress', [
  ('Interpret+', "Hi, I'm Phil. This is Interpret plus, for shows in English and French. It's still a work in progress.", 'title', ''),
  ('Two channels, always on', "It listens to the floor. English goes straight through to the English channel, and is spoken in French on the French one. Then the same in reverse.", 'flow', ['Floor audio', 'Interpret+', 'EN channel|FR channel']),
  ('You stay in control', "Choose an output for each channel, mute either one, and solo the floor, English or French in your headphones.", 'cards', ['An output for each channel', 'Mute EN or FR', 'Solo in your headphones']),
  ('Transcript and glossary', "Both languages appear in a live transcript you can export. The glossary keeps names and terms right.", 'cards', ['Live transcript', 'Export TXT or SRT', 'Glossary and show presets']),
  ('Runs on your PC', "The local engine uses this P C's graphics card. It needs one download of about five gigabytes first.", 'cards', ['Free local engine', 'One download, about 5 GB', 'Adjustable lookahead']),
  ('Interpret+', "That's Interpret plus. Still growing, and worth a rehearsal first.", 'title', '')]),
 'sentry': ('Sentry+', '#FFC814', 'sentryplus_256.png', 'Every show PC in one window', [
  ('Sentry+', "Hi, I'm Phil. This is Sentry plus. It watches every Production plus P C on your network.", 'title', ''),
  ('One window, every PC', "A small agent runs on each P C. Sentry plus finds them, and shows what is running and how many receivers each app has.", 'flow', ['Agent on each PC', 'Sentry+', 'Apps|Receivers|Health']),
  ('Launch and stop', "Launch an app on another P C, or close it gently, just like pressing its own close button. It can also restart an app after a crash.", 'cards', ['Launch remotely', 'Graceful stop, never a kill', 'Restart after a crash']),
  ('Health at a glance', "Check the processor, memory, graphics card and network link, and see how each feed that reports is doing. Alerts go to a log.", 'cards', ['CPU, RAM, GPU and disk', 'Network link check', 'Alert log']),
  ('PowerPoint from your seat', "Open, present and close the decks in a P C's show folder. And Identify puts a P C's name on its own screen.", 'cards', ['Open, present, close decks', 'Identify a PC', 'Open web remotes']),
  ('Sentry+', "That's Sentry plus. On guard, so you don't have to be.", 'title', '')]),
}
wav = lambda app, i: os.path.join(TMP, f'{app}_{i}.wav')

def voice():
    from piper import PiperVoice
    m = glob.glob(os.path.join(ROOT, 'InterpretPlus/pack-build/models/piper/**/en_US-ljspeech-high.onnx'), recursive=True)[0]
    v = PiperVoice.load(m)
    for a, d in APPS.items():
        for i, s in enumerate(d[4]):
            with wave.open(wav(a, i), 'wb') as w: v.synthesize_wav(s[1], w)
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
    """The PHIL picture, with his face redrawn every frame: blinking eyes and a mouth that follows the voice."""
    def __init__(s):
        im = Image.open(os.path.join(HERE, 'out', 'phil_cut.png')); s.cut = im.mode == 'RGBA' and im.getchannel('A').getextrema()[0] < 20
        K = 1696 / 1568; s.k = 930 / (1270 * K)
        box = [int(v * K) for v in (465, 765, 1095, 2035)]
        a = np.asarray(im.convert('RGBA')).copy()
        x0, x1, y0, y1 = (int(v * K) for v in (738, 893, 872, 972))      # wipe the printed face, row by row, with the screen colours beside it
        l = a[y0:y1, x0 - 6:x0, :3].mean(1)[:, None]; r = a[y0:y1, x1:x1 + 6, :3].mean(1)[:, None]; t = np.linspace(0, 1, x1 - x0)[None, :, None]
        a[y0:y1, x0:x1, :3] = (l * (1 - t) + r * t).astype(np.uint8)
        if not s.cut:                                                     # no cut-out: the studio white becomes see-through
            lum = a[..., :3].min(2).astype(float); a[..., 3] = (255 * np.clip((235 - lum) / 60, 0, 1)).astype(np.uint8)
        p = Image.fromarray(a).crop(box); s.im = p.resize((int(p.width * s.k), int(p.height * s.k)), Image.LANCZOS)
        f = lambda x, y: ((x * K - box[0]) * s.k, (y * K - box[1]) * s.k)
        s.eyes, s.mouth, s.u = (f(770, 903), f(857, 905)), f(814, 942), K * s.k
        s.head = (0, 0, s.im.width, int(f(0, 1054)[1]))
    def draw(s, t, level):
        im = s.im.copy(); S = 4; x0, y0 = int(s.eyes[0][0] - 40), int(s.eyes[0][1] - 40); w, h = int(87 * s.u + 80), 130
        fc = Image.new('L', (w * S, h * S), 0); d = ImageDraw.Draw(fc)
        blink = .12 if t % 3.7 < .13 else 1
        for ex, ey in s.eyes:
            cx, cy, rx, ry = (ex - x0) * S, (ey - y0) * S, 10 * s.u * S, 18 * s.u * S * blink; d.ellipse((cx - rx, cy - ry, cx + rx, cy + ry), fill=255)
        cx, cy = (s.mouth[0] - x0) * S, (s.mouth[1] - y0) * S; rx, ry = 27 * s.u * S, (9 + 20 * level) * s.u * S
        if level > .1: d.chord((cx - rx, cy - ry, cx + rx, cy + ry), 0, 180, fill=255)
        else: d.arc((cx - rx, cy - 30 * s.u * S, cx + rx, cy + 16 * s.u * S), 25, 155, fill=255, width=int(7 * s.u * S))
        im.paste((255, 255, 255, 255), (x0, y0), fc.resize((w, h), Image.LANCZOS))
        up = int(round(4 * level + 2 + 2 * math.sin(t * 2.4)))
        hd = im.crop(s.head); out = Image.new('RGBA', (im.width, im.height + 10)); out.paste(im, (0, 10)); out.alpha_composite(hd, (0, 10 - up))
        return out

def levels(path):
    w = wave.open(path); r = w.getframerate(); a = np.frombuffer(w.readframes(w.getnframes()), np.int16).astype(float)
    n = r // FPS; a = a[:len(a) // n * n].reshape(-1, n); e = np.sqrt((a ** 2).mean(1)); e = np.clip(e / (np.percentile(e, 92) + 1), 0, 1)
    return np.convolve(e, [.25, .5, .25], 'same'), len(a) / FPS

class Video:
    def __init__(s, key):
        s.key = key; s.name, col, logo, s.tag, s.scenes = APPS[key]; s.col = rgb(col); s.ink = (255, 255, 255) if col == '#3B5BFF' else (14, 14, 17)
        s.phil = Phil(); s.logo = Image.open(os.path.join(ROOT, 'ProductionPlus', 'Assets', logo)).convert('RGBA')
        s.plan, t = [], 0
        for i, _ in enumerate(s.scenes):
            e, d = levels(wav(key, i)); s.plan.append((t, d + .9, e)); t += d + .9
        s.total = t; s.cache = {}
        s.loop = zipfile.ZipFile(os.path.join(ROOT, 'CamPlus', 'Assets', 'phil_loop.zip')) if any(x[2] == 'loop' for x in s.scenes) else None
        sky = np.linspace(0, 1, H)[:, None, None]; c = np.array(s.col, float)
        s.panel = Image.fromarray(np.broadcast_to((c + (255 - c) * (.62 - .35 * sky)).astype(np.uint8), (H, PANEL, 3)).copy())
        d = ImageDraw.Draw(s.panel, 'RGBA'); d.ellipse((110, 985, 490, 1040), fill=(0, 0, 0, 60))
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
        n = int((u - .25) * FPS); level = float(lev[n]) if 0 <= n < len(lev) else 0
        f = Image.new('RGB', (W, H), BG); f.paste(s.panel, (0, 0)); ph = s.phil.draw(t, level)
        f.paste(ph, (int(PANEL / 2 - ph.width / 2 + 7 * math.sin(t * 1.3)), 1020 - ph.height), ph)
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
            # lower, slightly metallic voice for a robot; quiet music, ducked to silence at the end
            '-filter_complex', f'[1:a]asetrate={int(r * .88)},aresample=48000,atempo={1 / .88:.4f},aecho=0.8:0.5:12:0.25,volume=1.6,aformat=channel_layouts=stereo[v];[2:a]aresample=48000,volume=0.07,afade=t=out:st={s.total - 1.5:.2f}:d=1.5[m];[v][m]amix=inputs=2:duration=longest:dropout_transition=0,volume=1.8,alimiter=limit=0.9[a]',
            '-map', '0:v', '-map', '[a]', '-t', f'{s.total:.2f}', '-c:v', 'libx264', '-preset', 'fast', '-crf', '19', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '192k', '-movflags', '+faststart', out], stdin=subprocess.PIPE)
        for k in range(int(s.total * FPS)): p.stdin.write(s.frame(k / FPS).tobytes())
        p.stdin.close(); assert p.wait() == 0, s.key
        print(s.name, f'{s.total:.0f} s, {os.path.getsize(out) / 1e6:.1f} MB', flush=True)

if __name__ == '__main__':
    todo = sys.argv[2:] or list(APPS)
    if sys.argv[1] == 'stills':
        S = Image.new('RGB', (6 * 400, 225 * len(todo)))
        for r, a in enumerate(todo):
            v = Video(a)
            for i, (t0, d, _) in enumerate(v.plan): S.paste(v.frame(t0 + d - 1.2).resize((396, 222), Image.LANCZOS), (i * 400, r * 225))
            print(a, f'{v.total:.0f} s', 'cut-out' if v.phil.cut else 'no alpha')
        S.save(os.path.join(TMP, 'stills.png'))
    else:
        ps = [subprocess.Popen([sys.executable, __file__, 'one', a]) for a in todo] if sys.argv[1] == 'render' else []
        if ps: sys.exit(max(p.wait() for p in ps))
        for a in todo: Video(a).render()
