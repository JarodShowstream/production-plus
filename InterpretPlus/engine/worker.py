"""
Interpret+ local engine worker (runs inside the local pack's Python).
Protocol: one JSON object per line on stdin and stdout.

  in:  {"op":"probe","id":7,"pcm":"<base64 16 kHz mono int16>"}           -> {"id":7,"op":"probe","lang":"en"|"fr","p":0.93}
  in:  {"op":"segment","id":7,"pcm":"...","glossary":{"term":"Term"}}      -> {"id":7,"op":"segment","lang":..,"text":..,
                                                                              "translation":..,"tts":"<base64 int16>","tts_rate":22050,
                                                                              "ms":{"asr":..,"mt":..,"tts":..}}
  in:  {"op":"ping"}                                                        -> {"op":"ready","device":"cuda"|"cpu"}

Language: Whisper's own detection, English or French only; anything uncertain counts as English.
Only floor audio is ever sent here, so the interpreter channels are never translated (no loops).
"""
import base64, json, os, sys, time
import numpy as np

PACK = os.environ.get("INTERPRET_PACK") or os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "pack-build")
MODELS = os.path.join(PACK, "models")


def log(*a):
    print(*a, file=sys.stderr, flush=True)


def load():
    from faster_whisper import WhisperModel
    import ctranslate2, sentencepiece as spm
    from piper import PiperVoice
    try:
        asr = WhisperModel(os.path.join(MODELS, "whisper-large-v3-turbo"), device="cuda", compute_type="int8_float16"); dev = "cuda"
    except Exception as e:
        log("CUDA unavailable, using CPU:", e)
        asr = WhisperModel(os.path.join(MODELS, "whisper-large-v3-turbo"), device="cpu", compute_type="int8"); dev = "cpu"
    mt = {}
    for pair in ("en-fr", "fr-en"):
        d = os.path.join(MODELS, f"opus-mt-{pair}")
        mt[pair] = (ctranslate2.Translator(d, device="cpu", compute_type="int8"),
                    spm.SentencePieceProcessor(model_file=os.path.join(d, "source.spm")),
                    spm.SentencePieceProcessor(model_file=os.path.join(d, "target.spm")))
    voices = {"fr": PiperVoice.load(os.path.join(MODELS, "piper", "fr", "fr_FR", "siwis", "medium", "fr_FR-siwis-medium.onnx")),
              "en": PiperVoice.load(os.path.join(MODELS, "piper", "en", "en_US", "ljspeech", "high", "en_US-ljspeech-high.onnx"))}
    return asr, mt, voices, dev


def pcm(b64):
    return np.frombuffer(base64.b64decode(b64), dtype=np.int16).astype(np.float32) / 32768.0


def detect(asr, audio):
    """English or French; uncertain or anything else = English."""
    _, _, probs = asr.detect_language(audio) if hasattr(asr, "detect_language") else (None, None, None)
    if not probs:
        segs, info = asr.transcribe(audio, beam_size=1, without_timestamps=True)
        list(segs); probs = info.all_language_probs or [(info.language, info.language_probability)]
    p = dict(probs)
    en, fr = p.get("en", 0.0), p.get("fr", 0.0)
    return ("fr", fr) if fr > en and fr > 0.6 else ("en", max(en, 1 - fr))


def translate(mt, pair, text):
    tr, s_in, s_out = mt[pair]
    toks = s_in.encode(text, out_type=str)
    res = tr.translate_batch([toks + ["</s>"]], beam_size=2, max_decoding_length=256)
    return s_out.decode([t for t in res[0].hypotheses[0] if t != "</s>"])


def speak(voices, lang, text):
    import io, wave
    v = voices[lang]
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        v.synthesize_wav(text, w) if hasattr(v, "synthesize_wav") else v.synthesize(text, w)
    buf.seek(0)
    with wave.open(buf, "rb") as w:
        rate = w.getframerate(); frames = w.readframes(w.getnframes())
    return base64.b64encode(frames).decode(), rate


# phrases Whisper is known to invent from subtitled training data (silence, music, noise)
HALLUCINATIONS = ("sous-titrage société radio-canada", "sous-titrage st'", "sous-titres réalisés par", "amara.org",
                  "thank you for watching", "thanks for watching", "merci d'avoir regardé", "subtitles by", "please subscribe")


def is_hallucination(text):
    t = text.lower().strip(" .!?")
    return any(h in t for h in HALLUCINATIONS) or t in ("", "you", "merci", "thank you")


def glossary_fix(text, glossary):
    import re
    for k, v in (glossary or {}).items():
        if k: text = re.sub(r"(?<!\w)" + re.escape(k) + r"(?!\w)", v, text, flags=re.IGNORECASE)
    return text


def main():
    asr, mt, voices, dev = load()
    print(json.dumps({"op": "ready", "device": dev}), flush=True)
    for line in sys.stdin:
        try:
            m = json.loads(line)
            if m.get("op") == "ping":
                print(json.dumps({"op": "ready", "device": dev}), flush=True); continue
            audio = pcm(m["pcm"])
            if m["op"] == "probe":
                lang, p = detect(asr, audio)
                print(json.dumps({"id": m["id"], "op": "probe", "lang": lang, "p": round(float(p), 3)}), flush=True); continue
            t0 = time.perf_counter()
            # no prompts or hotwords: English names as hints make Whisper invent text on French speech;
            # the glossary corrects names and terms afterwards instead
            segs, info = asr.transcribe(audio, beam_size=3, vad_filter=False, without_timestamps=True,
                                        condition_on_previous_text=False)
            text = " ".join(s.text.strip() for s in segs if s.no_speech_prob < 0.6).strip()
            if is_hallucination(text): text = ""
            lang = "fr" if info.language == "fr" and info.language_probability > 0.6 else "en"
            t1 = time.perf_counter()
            text = glossary_fix(text, m.get("glossary"))
            out = {"id": m["id"], "op": "segment", "lang": lang, "text": text, "translation": "", "tts": "", "tts_rate": 22050, "ms": {}}
            if text:
                target = "fr" if lang == "en" else "en"
                tr = glossary_fix(translate(mt, f"{lang}-{target}", text), m.get("glossary"))
                t2 = time.perf_counter()
                out["translation"] = tr
                out["tts"], out["tts_rate"] = speak(voices, target, tr)
                t3 = time.perf_counter()
                out["ms"] = {"asr": round((t1 - t0) * 1000), "mt": round((t2 - t1) * 1000), "tts": round((t3 - t2) * 1000)}
            print(json.dumps(out), flush=True)
        except Exception as e:
            print(json.dumps({"op": "error", "id": (m.get("id") if isinstance(m, dict) else None), "error": str(e)}), flush=True)


if __name__ == "__main__":
    main()
