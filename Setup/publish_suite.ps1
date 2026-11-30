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
