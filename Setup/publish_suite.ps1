# Publishes the Production+ suite (launcher + PPT+ + Placeholder+ + Prompt+) into ONE self-contained
# folder (dist_prod\app). The apps share a single copy of the .NET runtime.
param([string]$Version = "1.0.0")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "dist_prod\app"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
$projects = @("ProductionPlus\ProductionPlus.csproj", "PptNdi\PptNdi.csproj", "CamPlus\CamPlus.csproj", "PromptPlus\PromptPlus.csproj", "TimerPlus\TimerPlus.csproj", "InterpretPlus\InterpretPlus.csproj", "CaptionsPlus\CaptionsPlus.csproj")
foreach ($p in $projects) {
    $name = [IO.Path]::GetFileNameWithoutExtension($p)
    dotnet publish "$root\$p" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none "-p:Version=$Version" "-p:OutDir=$root\build_suite\$name\" -o $out
    if ($LASTEXITCODE) { throw "publish failed: $p" }
}
# Apps for other software: not in the install. Each is its own self-contained zip on the release; the launcher installs it on the PCs that need it.
foreach ($name in "CablesPlus", "AmaranPlus", "PtzPlus") {
    $dir = Join-Path $root "dist_prod\optional\$name"
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    dotnet publish "$root\$name\$name.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none "-p:Version=$Version" "-p:OutDir=$root\build_suite\$name\" -o $dir
    if ($LASTEXITCODE) { throw "publish failed: $name" }
    Compress-Archive -Path "$dir\*" -DestinationPath (Join-Path $root "dist_prod\$name.zip") -Force
}
# Remote+ (Go): the agent the Production+ agent keeps running on each PC, plus the shop PC's server in RemotePlus\Server.
# ffmpeg (screen capture) is too big for git, so it is fetched once into RemotePlus\ffmpeg.
if (-not (Get-Command go -ErrorAction SilentlyContinue)) { throw "Go is needed to build Remote+ (https://go.dev/dl/)" }
if (-not (Test-Path "$root\RemotePlus\ffmpeg\ffmpeg.exe")) { & "$root\tools\get-ffmpeg.ps1" }
$rp = Join-Path $out "RemotePlus"
$env:GOOS = "windows"; $env:GOARCH = "amd64"; $env:CGO_ENABLED = "0"
Push-Location "$root\RemotePlus"
try {
    go build -trimpath -ldflags "-s -w -H=windowsgui -X main.version=$Version" -o "$rp\RemotePlus.exe" ./agent
    if ($LASTEXITCODE) { throw "Remote+ agent build failed" }
    go build -trimpath -ldflags "-s -w -X main.version=$Version" -o "$rp\Server\RemotePlusServer.exe" ./server
    if ($LASTEXITCODE) { throw "Remote+ server build failed" }
} finally { Pop-Location }
Copy-Item "$root\RemotePlus\ffmpeg" "$rp\ffmpeg" -Recurse
Copy-Item "$root\RemotePlus\LICENSES" "$rp\LICENSES" -Recurse
Copy-Item "$root\RemotePlus\scripts\install-agent.ps1" "$rp"   # Remote+ setup runs it (elevated) to follow admin prompts
Copy-Item "$root\RemotePlus\scripts\install-server.ps1", "$root\RemotePlus\README.md" "$rp\Server"
# Companion: the Production+ module package and the Timer+ page, in <install>\Companion
$comp = Join-Path $out "Companion"
New-Item -ItemType Directory -Force $comp | Out-Null
python "$root\ProdPlusCompanion\tools\pack.py" $comp
if ($LASTEXITCODE) { throw "module pack failed" }
node "$root\ProdPlusCompanion\tools\build_page.js" "$comp\Timer+ page.companionconfig"
if ($LASTEXITCODE) { throw "page build failed" }
Copy-Item "$root\ProdPlusCompanion\companion\HELP.md" "$comp\Production+ module help.md"
Copy-Item "$root\ProdPlusCompanion\README.txt" "$comp\README.txt"
Get-ChildItem $out -Filter *.exe | Select-Object Name, Length
"{0:N0} MB in {1} files" -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), (Get-ChildItem $out -Recurse -File).Count
