# Installs the Interpret+ local translation engine on this PC (run by Interpret+, no admin needed):
#   powershell -NoProfile -ExecutionPolicy Bypass -File install_pack.ps1 -Pack <folder>
# Downloads uv (a small Python installer), a private Python, the speech/translation engines and the models
# into <folder>. About 5 GB. Prints "STEP n/5 ..." lines for the app; details go to <folder>\install.log.
# Versions are the ones Interpret+ was tested with.
param([Parameter(Mandatory)][string]$Pack)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$engine = $PSScriptRoot
New-Item -ItemType Directory -Force $Pack | Out-Null
$log = Join-Path $Pack "install.log"
Remove-Item (Join-Path $Pack "pack.ok") -ErrorAction SilentlyContinue
function Step($n, $m) { "STEP $n/5 $m"; "$(Get-Date -Format HH:mm:ss) STEP $n/5 $m" | Out-File -Append -Encoding utf8 $log }
function Run([string]$exe, [string[]]$argv) {
    "$(Get-Date -Format HH:mm:ss) > $exe $($argv -join ' ')" | Out-File -Append -Encoding utf8 $log
    $p = Start-Process -FilePath $exe -ArgumentList $argv -NoNewWindow -Wait -PassThru `
         -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.err"
    Get-Content "$log.out", "$log.err" -ErrorAction SilentlyContinue | Out-File -Append -Encoding utf8 $log
    if ($p.ExitCode -ne 0) { throw "$([IO.Path]::GetFileName($exe)) failed (exit $($p.ExitCode)). See $log" }
}

try {
    $drive = (Get-Item $Pack).PSDrive
    if ($drive -and $drive.Free -lt 7GB) { throw "Not enough disk space on $($drive.Name): ($([math]::Round($drive.Free / 1GB, 1)) GB free, needs about 7 GB)." }

    Step 1 "Downloading the installer tool"
    $tools = Join-Path $Pack "tools"; New-Item -ItemType Directory -Force $tools | Out-Null
    $uv = Join-Path $tools "uv.exe"
    if (-not (Test-Path $uv)) {
        $zip = Join-Path $tools "uv.zip"
        Invoke-WebRequest "https://github.com/astral-sh/uv/releases/latest/download/uv-x86_64-pc-windows-msvc.zip" -OutFile $zip -UseBasicParsing
        Expand-Archive $zip -DestinationPath $tools -Force
        Remove-Item $zip
    }
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $Pack "python"   # keep Python inside the pack
    $env:UV_CACHE_DIR = Join-Path $Pack "cache"
    $env:UV_NO_PROGRESS = "1"

    Step 2 "Installing Python"
    if (-not (Test-Path "$Pack\py\Scripts\python.exe")) { Run $uv @("venv", "$Pack\py", "--python", "3.12", "--seed") }
    $py = "$Pack\py\Scripts\python.exe"

    Step 3 "Installing the speech and translation engines (about 3 GB)"
    Run $uv @("pip", "install", "--python", $py, "faster-whisper==1.2.1", "ctranslate2==4.9.1", "sentencepiece==0.2.3", "piper-tts==1.8.0",
              "huggingface_hub==2.5.0", "nvidia-cublas-cu12==12.9.2.10", "nvidia-cudnn-cu12==9.28.1.4", "soundfile==0.14.0", "numpy==2.5.5")
    # only needed once, to convert the translation models; CPU build
    Run $uv @("pip", "install", "--python", $py, "transformers==5.24.1", "torch==2.15.0",
              "--index-url", "https://download.pytorch.org/whl/cpu", "--extra-index-url", "https://pypi.org/simple", "--index-strategy", "unsafe-best-match")

    Step 4 "Downloading the voice and translation models (about 2 GB)"
    Run $py @("-I", "$engine\fetch_models.py", $Pack)

    Step 5 "Tidying up"
    Remove-Item $env:UV_CACHE_DIR -Recurse -Force -ErrorAction SilentlyContinue
    "Interpret+ local engine installed $(Get-Date -Format s)" | Out-File -Encoding utf8 (Join-Path $Pack "pack.ok")
    "DONE"
}
catch {
    "$(Get-Date -Format HH:mm:ss) FAILED $($_.Exception.Message)" | Out-File -Append -Encoding utf8 $log
    "FAILED $($_.Exception.Message)"
    exit 1
}
