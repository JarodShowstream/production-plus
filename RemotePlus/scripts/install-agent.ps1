<#
.SYNOPSIS
  Lets Remote+ see and answer admin (UAC) prompts, the lock screen and the login screen on this PC.

.DESCRIPTION
  Production+ runs this (elevated) from Remote+ setup. It
  - copies RemotePlus.exe and ffmpeg to Program Files (only admins can change them there)
  - copies the agent key to C:\ProgramData\ShowStream\RemotePlus (admins and SYSTEM only)
  - registers the "Remote+ Agent" task: RemotePlus.exe --supervise, as SYSTEM, from boot
  Production+ then stops starting its own copy. The Shift + right-click "Turn off Remote+" switch still works.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-agent.ps1 -Server https://remote.example.com -TokenFile "$env:APPDATA\ProductionPlus\remote-token.txt"

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install-agent.ps1 -Uninstall
#>
param(
  [string]$Server = "",
  [string]$TokenFile = "",
  [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$TaskName = 'Remote+ Agent'
$Bin  = Join-Path $env:ProgramFiles 'ShowStream\RemotePlus'
$Data = Join-Path $env:ProgramData 'ShowStream\RemotePlus'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  throw "Run this from an elevated PowerShell (right-click > Run as administrator)."
}

function Stop-Agent {
  Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
  # every copy, in every session (Production+'s own copy included), and their ffmpeg
  Get-CimInstance Win32_Process -Filter "Name='RemotePlus.exe'" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  Start-Sleep -Milliseconds 500
}

if ($Uninstall) {
  Stop-Agent
  Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
  if (Test-Path $Bin)  { Remove-Item $Bin -Recurse -Force }
  if (Test-Path $Data) { Remove-Item $Data -Recurse -Force }
  Write-Host "Remote+ admin-prompt helper removed. Production+ runs Remote+ itself again." -ForegroundColor Green
  return
}

if ($Server -notmatch '^https?://[^/\s]+') { throw "-Server must look like https://remote.example.com" }
if (-not (Test-Path $TokenFile)) { throw "Agent key file not found: $TokenFile" }
$src = Join-Path $PSScriptRoot 'RemotePlus.exe'
if (-not (Test-Path $src)) { throw "RemotePlus.exe must sit next to this script." }

Stop-Agent
New-Item -ItemType Directory -Force -Path $Bin, $Data | Out-Null
Copy-Item $src (Join-Path $Bin 'RemotePlus.exe') -Force
if (Test-Path (Join-Path $PSScriptRoot 'ffmpeg')) {
  if (Test-Path (Join-Path $Bin 'ffmpeg')) { Remove-Item (Join-Path $Bin 'ffmpeg') -Recurse -Force }
  Copy-Item (Join-Path $PSScriptRoot 'ffmpeg') (Join-Path $Bin 'ffmpeg') -Recurse -Force
}
# The key and log are private to admins and SYSTEM.
icacls $Data /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" | Out-Null
$token = Join-Path $Data 'token.txt'
[IO.File]::WriteAllText($token, (Get-Content $TokenFile -Raw).Trim())
Stop-Agent   # again: Production+ may have restarted its own copy before the one in Program Files existed

$exe = Join-Path $Bin 'RemotePlus.exe'
$log = Join-Path $Data 'agent.log'
$action   = New-ScheduledTaskAction -Execute $exe -Argument "--supervise --server `"$Server`" --token-file `"$token`" --log `"$log`"" -WorkingDirectory $Bin
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
              -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
              -MultipleInstances IgnoreNew -Priority 4
$system   = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $system `
  -Settings $settings -Description 'Remote+: lets your team see and answer admin prompts and the login screen.' -Force | Out-Null
Start-ScheduledTask -TaskName $TaskName
Write-Host "Remote+ now runs as SYSTEM and follows admin prompts and the login screen." -ForegroundColor Green
