"""Downloads and prepares the Interpret+ local models into <pack>/models (run inside the pack venv)."""
import os, subprocess, sys
from huggingface_hub import snapshot_download, hf_hub_download
pack = sys.argv[1]; models = os.path.join(pack, "models"); os.makedirs(models, exist_ok=True)
# speech recognition: Whisper large-v3-turbo, CTranslate2 format for faster-whisper (MIT)
snapshot_download("mobiuslabsgmbh/faster-whisper-large-v3-turbo", local_dir=os.path.join(models, "whisper-large-v3-turbo"))
# translation: Helsinki-NLP opus-mt (CC-BY-4.0), converted to CTranslate2 int8
for pair in ("en-fr", "fr-en"):
    out = os.path.join(models, f"opus-mt-{pair}")
    if not os.path.exists(os.path.join(out, "model.bin")):
        subprocess.run([sys.executable, "-m", "ctranslate2.converters.transformers", "--model", f"Helsinki-NLP/opus-mt-{pair}",
                        "--output_dir", out, "--quantization", "int8", "--copy_files", "source.spm", "target.spm", "--force"], check=True)
# voices: Piper (each voice's licence checked separately; see LICENCES.md)
for path in ("fr/fr_FR/siwis/medium/fr_FR-siwis-medium.onnx", "fr/fr_FR/siwis/medium/fr_FR-siwis-medium.onnx.json",
             "en/en_US/ljspeech/high/en_US-ljspeech-high.onnx", "en/en_US/ljspeech/high/en_US-ljspeech-high.onnx.json",
             "fr/fr_FR/siwis/medium/MODEL_CARD", "en/en_US/ljspeech/high/MODEL_CARD"):
    hf_hub_download("rhasspy/piper-voices", path, local_dir=os.path.join(models, "piper"))
print("models ready")
