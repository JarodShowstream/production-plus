import pathlib, re
def ed(f, pairs):
    p = pathlib.Path(f); c = p.read_text("utf-8-sig").replace("\r\n", "\n")
    for a, b in pairs:
        assert a in c, (f, a[:70]); c = c.replace(a, b, 1)
    p.write_text(c, "utf-8")
B = "Setup/build.ps1"
ed(B, [
('param([string]$Product = "ProductionPlus", [switch]$SkipPublish)',
 'param([string]$Product = "ProductionPlus", [switch]$SkipPublish, [string]$Version = "")'),
('$dist = Join-Path $root $p.Dist\n',
 r'''$dist = Join-Path $root $p.Dist

# version: -Version (e.g. v1.0.3 from the release tag), else the latest git tag, else 1.0.0
if (-not $Version) { $Version = (git -C $root describe --tags --abbrev=0 2>$null) }
$Version = ($Version -replace '^[vV]', '').Trim()
if ($Version -notmatch '^\d+\.\d+(\.\d+)?$') { $Version = "1.0.0" }
"Building version $Version"

# the PHIL dance loop for Placeholder+ is rendered from tools/phil (skipped when up to date)
if ($Product -in "ProductionPlus","PlaceholderPlus") {
    python "$root\tools\phil\build_asset.py"
    if ($LASTEXITCODE) { throw "PHIL loop build failed" }
}
'''),
('        & "$PSScriptRoot\publish_suite.ps1"', '        & "$PSScriptRoot\publish_suite.ps1" -Version $Version'),
('            -p:PublishSingleFile=false -p:DebugType=none "-p:OutDir=$root\build_$Product\\" -o "$dist\app"',
 '            -p:PublishSingleFile=false -p:DebugType=none "-p:Version=$Version" "-p:OutDir=$root\build_$Product\\" -o "$dist\app"'),
('$common = @("-c", "Release", "--no-incremental", ', '$common = @("-c", "Release", "--no-incremental", "-p:Version=$Version", '),
])
P = "Setup/publish_suite.ps1"
c = pathlib.Path(P).read_text("utf-8-sig").replace("\r\n", "\n")
c = c.replace('$ErrorActionPreference = "Stop"', 'param([string]$Version = "1.0.0")\n$ErrorActionPreference = "Stop"', 1)
c = c.replace('-p:PublishSingleFile=false -p:DebugType=none "-p:OutDir=', '-p:PublishSingleFile=false -p:DebugType=none "-p:Version=$Version" "-p:OutDir=', 1)
assert 'param([string]$Version' in c and '-p:Version=$Version' in c
pathlib.Path(P).write_text(c, "utf-8")
W = ".github/workflows/release.yml"
ed(W, [
('''      - name: Build the installer
        shell: pwsh
        run: ./Setup/build.ps1 -Product ProductionPlus''',
'''      - name: Python packages for the PHIL loop
        run: python -m pip install --quiet numpy pillow

      - name: Build the installer
        shell: pwsh
        run: ./Setup/build.ps1 -Product ProductionPlus -Version "${{ github.ref_type == 'tag' && github.ref_name || '' }}"'''),
('''      - uses: actions/checkout@v4
''', '''      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
'''),
])
print("ok")
