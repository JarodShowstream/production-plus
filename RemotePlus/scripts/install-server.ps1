<#
.SYNOPSIS
  Installs the Remote+ server on the shop PC (and, optionally, Caddy
  in front of it for automatic HTTPS).

.DESCRIPTION
  Run from an elevated PowerShell in the folder containing RemotePlusServer.exe.
  - copies the server to C:\ShowStream\RemotePlusServer
  - first-time setup if there's no server.json: asks for the team PIN (typed,
    not shown) and generates the agent token
  - registers a scheduled task that starts it at boot (as SYSTEM)
  - with -Domain and -CaddyExe: writes a Caddyfile, opens ports 80/443 and
    starts Caddy at boot too (Let's Encrypt certificate, renewed automatically)

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-server.ps1 -Domain remote.showstream.ca -CaddyExe C:\Downloads\caddy.exe

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-server.ps1 -Uninstall
#>
param(
  [string]$InstallDir = "C:\ShowStream\RemotePlusServer",
  [string]$Pin = "",
  [string]$Domain = "",
  [string]$CaddyExe = "",
  [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$TaskName  = 'Remote+ Server'
$CaddyTask = 'Remote+ Caddy'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  throw "Run this from an elevated PowerShell (right-click > Run as administrator)."
}

if ($Uninstall) {
  foreach ($t in $TaskName, $CaddyTask) {
    Stop-ScheduledTask -TaskName $t -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue
  }
  Get-Process RemotePlusServer, caddy -ErrorAction SilentlyContinue | Stop-Process -Force
  Get-NetFirewallRule -DisplayName 'Remote+*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  Write-Host "Server tasks and firewall rules removed. Data left in $InstallDir (delete it yourself if you want)." -ForegroundColor Green
  return
}

$src = Join-Path $PSScriptRoot 'RemotePlusServer.exe'
if (-not (Test-Path $src)) { throw "RemotePlusServer.exe must sit next to this script." }

$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
              -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
              -MultipleInstances IgnoreNew
$system = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest

Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
Get-Process RemotePlusServer -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$exe = Join-Path $InstallDir 'RemotePlusServer.exe'
Copy-Item $src $exe -Force
# Config, audit log and machine list are private to admins and SYSTEM.
icacls $InstallDir /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" | Out-Null

$cfgPath = Join-Path $InstallDir 'server.json'
if (-not (Test-Path $cfgPath)) {
  Write-Host "First-time setup:" -ForegroundColor Cyan
  if (-not $Pin) {
    $sec = Read-Host "Choose the team PIN (6-12 digits)" -AsSecureString
    $Pin = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
  }
  & $exe init -config $cfgPath -pin $Pin
  if ($LASTEXITCODE -ne 0) { throw "Setup failed (PIN must be 6-12 digits)." }
  if (-not (Test-Path $cfgPath)) { throw "Setup didn't finish." }
}
$cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json

$action  = New-ScheduledTaskAction -Execute $exe -Argument "-config `"$cfgPath`"" -WorkingDirectory $InstallDir
$trigger = New-ScheduledTaskTrigger -AtStartup
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $system -Settings $settings `
  -Description 'Remote+ server (dashboard + relay).' -Force | Out-Null
Start-ScheduledTask -TaskName $TaskName

$port = ($cfg.listen -split ':')[-1]
if ($cfg.listen -notmatch '^(127\.0\.0\.1|localhost):') {
  Get-NetFirewallRule -DisplayName 'Remote+ Server' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  New-NetFirewallRule -DisplayName 'Remote+ Server' -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow | Out-Null
}

if ($Domain -and $CaddyExe) {
  if (-not (Test-Path $CaddyExe)) { throw "Caddy not found at $CaddyExe" }
  $caddyDir = Join-Path $InstallDir 'caddy'
  New-Item -ItemType Directory -Force -Path $caddyDir | Out-Null
  Copy-Item $CaddyExe (Join-Path $caddyDir 'caddy.exe') -Force
  $upstream = $cfg.listen -replace '^:', '127.0.0.1:'
  $caddyfile = "$Domain {`n`treverse_proxy $upstream`n}`n"
  [IO.File]::WriteAllText((Join-Path $caddyDir 'Caddyfile'), $caddyfile, (New-Object Text.UTF8Encoding $false))
  $cAction = New-ScheduledTaskAction -Execute (Join-Path $caddyDir 'caddy.exe') `
               -Argument "run --config `"$(Join-Path $caddyDir 'Caddyfile')`" --adapter caddyfile" -WorkingDirectory $caddyDir
  Stop-ScheduledTask -TaskName $CaddyTask -ErrorAction SilentlyContinue
  Get-Process caddy -ErrorAction SilentlyContinue | Stop-Process -Force
  Register-ScheduledTask -TaskName $CaddyTask -Action $cAction -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $system `
    -Settings $settings -Description 'HTTPS front door for Remote+.' -Force | Out-Null
  Get-NetFirewallRule -DisplayName 'Remote+ HTTPS' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  New-NetFirewallRule -DisplayName 'Remote+ HTTPS' -Direction Inbound -Protocol TCP -LocalPort 80,443 -Action Allow | Out-Null
  Start-ScheduledTask -TaskName $CaddyTask
  Write-Host "Caddy serves https://$Domain -> $upstream" -ForegroundColor Green
}

Start-Sleep -Seconds 2
Write-Host ""
Write-Host "Server installed and running (starts at boot)." -ForegroundColor Green
Write-Host "Logs: $(Join-Path $InstallDir 'server.log'), audit trail: $(Join-Path $InstallDir 'audit.log')"
Write-Host "Agent token (for install-agent.ps1): $($cfg.agentToken)"
if (-not $Domain) {
  Write-Host "Next: give it a public HTTPS address (see README: Caddy or Cloudflare Tunnel)."
}
Write-Host "Keep this PC awake: Settings > System > Power > Sleep = Never (on AC)."
