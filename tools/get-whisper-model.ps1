# Downloads the Whisper speech model used by Prompt+ and PPT+ voice follow (ggml-base.en, ~148 MB).
# It's too big for GitHub, so it isn't in the repo. Builds work without it; voice follow needs it.
$dest = Join-Path $PSScriptRoot "..\PromptPlus\Models\ggml-base.en.bin"
New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
Invoke-WebRequest "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin" -OutFile $dest
"{0:N0} MB saved to {1}" -f ((Get-Item $dest).Length / 1MB), (Resolve-Path $dest)
