# Builds an installer:  build.ps1 [-Product ProductionPlus|PPTPlus|PlaceholderPlus|PromptPlus] [-SkipPublish] [-Version 1.2.3]
#  ProductionPlus = the whole suite (launcher + PPT+ + Placeholder+ + Prompt+ + Timer+ + Interpret+ + Captions+) in one installer, sharing one runtime.
#  1. publishes the app(s) as a self-contained folder (<dist>\app)
#  2. builds the small uninstaller
#  3. zips the app and embeds app + uninstaller into "<Name> Setup.exe"
param([string]$Product = "ProductionPlus", [switch]$SkipPublish, [string]$Version = "")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$p = @{
  ProductionPlus = @{ Proj = "SUITE"; Name = "Production+"; Exe = "ProductionPlus.exe"; Tag = "Showstream live production suite"; Assets = "ProductionPlus\Assets"; Logo = "prodplus_256.png"; Icon = "prodplus.ico"; Dist = "dist_prod"
    # ';' must be escaped as %3B on the MSBuild command line
    Extra = @("-p:SetupStartFolder=Production+",
              "-p:SetupShortcuts=Production+|ProductionPlus.exe|Production+ suite launcher%3BPPT+|PptNdi.exe|PowerPoint presenter view to NDI%3BPlaceholder+|PlaceholderPlus.exe|NDI placeholders and test signal%3BPrompt+|PromptPlus.exe|Script prompter with voice follow%3BTimer+|TimerPlus.exe|NDI timers and clocks%3BInterpret+|InterpretPlus.exe|English-French interpretation%3BCaptions+|CaptionsPlus.exe|Live captions over NDI%3BSentry+|ProductionPlus.exe|See and control every Production+ PC|--sentry|sentryplus.ico",
              "-p:SetupProcs=ProductionPlus%3BPptNdi%3BPlaceholderPlus%3BPromptPlus%3BTimerPlus%3BInterpretPlus%3BCaptionsPlus%3BCablesPlus%3BAmaranPlus%3BPtzPlus%3BRemotePlus",
              "-p:SetupAppsDir=ProductionPlus\Apps",
              "-p:SetupLegacy=PPTPlus%3BPlaceholderPlus%3BPromptPlus%3BCamPlus") }
  PPTPlus = @{ Proj = "PptNdi\PptNdi.csproj"; Name = "PPT+"; Exe = "PptNdi.exe"; Tag = "PowerPoint presenter view to NDI"; Assets = "PptNdi\Assets"; Logo = "pptplus_256.png"; Icon = "pptplus.ico"; Dist = "dist" }
  PromptPlus = @{ Proj = "PromptPlus\PromptPlus.csproj"; Name = "Prompt+"; Exe = "PromptPlus.exe"; Tag = "Script prompter with Prompter and DSM feeds over NDI"; Assets = "PromptPlus\Assets"; Logo = "promptplus_256.png"; Icon = "promptplus.ico"; Dist = "dist_prompt" }
  PlaceholderPlus = @{ Proj = "CamPlus\CamPlus.csproj"; Name = "Placeholder+"; Exe = "PlaceholderPlus.exe"; Tag = "Low-bandwidth NDI placeholders and test signal"; Assets = "CamPlus\Assets"; Logo = "placeholderplus_256.png"; Icon = "placeholderplus.ico"; Dist = "dist_ph" }
}[$Product]
if (-not $p) { throw "Unknown product $Product" }
$dist = Join-Path $root $p.Dist

# version: -Version (e.g. v1.0.3 from the release tag), else the latest git tag, else 1.0.0.
# The launcher compares it with the latest GitHub release to offer updates.
if (-not $Version) { $Version = (git -C $root describe --tags --abbrev=0 2>$null) }
$Version = "$Version".Trim() -replace '^[vV]', ''
if ($Version -notmatch '^\d+\.\d+(\.\d+)?$') { $Version = "1.0.0" }
"Building $($p.Name) version $Version"

# the Whisper voice model (PPT+ and Prompt+ voice follow) is too big for git: fetch it so every installer includes it
if ($Product -in "ProductionPlus","PPTPlus","PromptPlus" -and -not (Test-Path "$root\PromptPlus\Models\ggml-base.en.bin")) {
    & "$root\tools\get-whisper-model.ps1"
    if (-not (Test-Path "$root\PromptPlus\Models\ggml-base.en.bin")) { throw "Whisper model download failed" }
}

# the PHIL dance loop for Placeholder+ is rendered from tools/phil (skipped when it is up to date)
if ($Product -in "ProductionPlus","PlaceholderPlus") {
    python "$root\tools\phil\build_asset.py"
    if ($LASTEXITCODE) { throw "PHIL loop build failed" }
}
New-Item -ItemType Directory -Force $dist | Out-Null

if (-not $SkipPublish) {
    if ($p.Proj -eq "SUITE") {
        & "$PSScriptRoot\publish_suite.ps1" -Version $Version
    } else {
        Remove-Item "$dist\app" -Recurse -Force -ErrorAction SilentlyContinue
        dotnet publish "$root\$($p.Proj)" -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=false -p:DebugType=none "-p:Version=$Version" "-p:OutDir=$root\build_$Product\" -o "$dist\app"
        if ($LASTEXITCODE) { throw "publish failed" }
    }
}

$common = @("-c", "Release", "--no-incremental", "-p:Version=$Version", "-p:SetupKey=$Product", "-p:SetupAppName=$($p.Name)", "-p:SetupExe=$($p.Exe)",
            "-p:SetupTagline=$($p.Tag)", "-p:SetupAssets=$root\$($p.Assets)", "-p:SetupLogo=$root\$($p.Assets)\$($p.Logo)",
            "-p:SetupIcon=$root\$($p.Assets)\$($p.Icon)", "-p:PayloadDir=$dist")
if ($p.Extra) { $common += $p.Extra }

dotnet build "$PSScriptRoot\Setup.csproj" @common -p:Payload=false "-p:OutDir=$root\build_setup\$Product\uninst\"
if ($LASTEXITCODE) { throw "uninstaller build failed" }
Copy-Item "$root\build_setup\$Product\uninst\PPTPlusSetup.exe" "$dist\uninstall.exe" -Force

Remove-Item "$dist\payload.zip" -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory("$dist\app", "$dist\payload.zip", [IO.Compression.CompressionLevel]::Optimal, $false)

dotnet build "$PSScriptRoot\Setup.csproj" @common -p:Payload=true "-p:OutDir=$root\build_setup\$Product\full\"
if ($LASTEXITCODE) { throw "installer build failed" }
$out = "$dist\$($p.Name) Setup.exe"
Copy-Item "$root\build_setup\$Product\full\PPTPlusSetup.exe" $out -Force
Get-Item $out | Select-Object FullName, Length
