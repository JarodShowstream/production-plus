# Builds the Interpret+ local translation pack in InterpretPlus\pack-build (not committed):
# a private Python environment with faster-whisper/CTranslate2 (+ CUDA libs), piper-tts, and the models.
$ErrorActionPreference = "Stop"
$root = Join-Path $PSScriptRoot "..\pack-build"
New-Item -ItemType Directory -Force $root | Out-Null
$log = Join-Path $root "setup.log"
function Log($m) { "$(Get-Date -Format HH:mm:ss) $m" | Tee-Object -FilePath $log -Append }
Log "creating venv"
python -m venv "$root\py"
$py = "$root\py\Scripts\python.exe"
& $py -m pip install --upgrade pip --quiet
Log "installing engines"
& $py -m pip install --quiet faster-whisper ctranslate2 sentencepiece "piper-tts" huggingface_hub nvidia-cublas-cu12 "nvidia-cudnn-cu12==9.*" soundfile numpy 2>&1 | Out-File -Append $log
Log "installing converter (transformers + CPU torch) for the Marian models"
& $py -m pip install --quiet transformers torch --index-url https://download.pytorch.org/whl/cpu --extra-index-url https://pypi.org/simple 2>&1 | Out-File -Append $log
Log "downloading models"
& $py (Join-Path $PSScriptRoot "fetch_models.py") $root 2>&1 | Tee-Object -FilePath $log -Append
Log "DONE"
