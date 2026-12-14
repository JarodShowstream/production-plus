# Fetches the LGPL Windows ffmpeg that Remote+ uses for screen capture into RemotePlus\ffmpeg (too big for git).
# Build-time only (build.ps1 runs it when the folder is empty); never run on show machines.
param([string]$Branch = "8.1")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dest = Join-Path $root 'RemotePlus\ffmpeg'
$name = "ffmpeg-n$Branch-latest-win64-lgpl-$Branch.zip"
$url  = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$name"
$tmp  = Join-Path $env:TEMP ("ffmpeg-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
  Write-Host "Downloading $url"
  Invoke-WebRequest -Uri $url -OutFile (Join-Path $tmp $name) -UseBasicParsing
  Expand-Archive (Join-Path $tmp $name) -DestinationPath $tmp
  $bin = Join-Path (Get-ChildItem $tmp -Directory | Select-Object -First 1).FullName 'bin\ffmpeg.exe'
  # check it before it goes anywhere near the installer: an LGPL build with the GPU capture filter
  if (((& $bin -hide_banner -buildconf) -join "`n") -match '--enable-gpl') { throw "This is a GPL build. Use a *-lgpl* zip." }
  if (((& $bin -hide_banner -filters) -join "`n") -notmatch '\bddagrab\b') { throw "This ffmpeg has no ddagrab (GPU desktop capture)." }
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  Copy-Item $bin $dest -Force
  Copy-Item (Join-Path (Split-Path (Split-Path $bin)) 'LICENSE.txt') (Join-Path $dest 'LICENSE.txt') -Force
  $exe = Join-Path $dest 'ffmpeg.exe'
  $enc = (& $exe -hide_banner -encoders) -join "`n"
  @(
    "ffmpeg bundled with Remote+",
    "Source zip: $url",
    "Version: $(& $exe -hide_banner -version | Select-Object -First 1)",
    "License: LGPL (see LICENSE.txt). Corresponding source: https://ffmpeg.org/releases/ (same version) + build scripts at https://github.com/BtbN/FFmpeg-Builds",
    "H.264 encoders present: $(('h264_nvenc','h264_qsv','h264_amf','h264_mf' | Where-Object { $enc -match "\b$_\b" }) -join ', ')",
    "SHA256 ffmpeg.exe: $((Get-FileHash $exe -Algorithm SHA256).Hash)"
  ) | Set-Content (Join-Path $dest 'BUILD.txt') -Encoding ASCII
  Get-Content (Join-Path $dest 'BUILD.txt')
} finally {
  Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
