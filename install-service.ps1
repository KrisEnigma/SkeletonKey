<#
.SYNOPSIS
  Installs the SkeletonKey SYSTEM service on Windows so SkeletonKey can click
  UAC prompts (consent.exe), drive elevated admin windows, and type on the
  Windows lock/logon screen (LogonUI.exe).

  Run from an elevated PowerShell:
    powershell -ExecutionPolicy Bypass -File install-service.ps1
#>
[CmdletBinding()]
param(
    [int]$Port = 12653,
    [string]$InstallDir = "C:\ProgramData\SkeletonKey",
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this from an elevated PowerShell (as Administrator)."
}

$serviceTaskName = "SkeletonKeyService"
$trayTaskName = "SkeletonKeyTray"
$firewallRuleName = "SkeletonKey (TCP)"

if ($Uninstall) {
    Stop-ScheduledTask -TaskName $serviceTaskName -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Unregister-ScheduledTask -TaskName $serviceTaskName -Confirm:$false -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $trayTaskName -Confirm:$false -ErrorAction SilentlyContinue
    Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    Write-Host "SkeletonKey UAC service uninstalled."
    exit 0
}

$publishedExe = Join-Path $PSScriptRoot "windows-injector\publish\SkeletonKey.exe"
if (-not (Test-Path $publishedExe)) {
    Write-Host "SkeletonKey.exe not found at $publishedExe — building it first..."
    & (Join-Path $PSScriptRoot "build-windows-app.ps1")
}

if (-not (Test-Path $publishedExe)) {
    throw "Build did not produce $publishedExe"
}

Stop-ScheduledTask -TaskName $serviceTaskName -ErrorAction SilentlyContinue
Stop-Process -Name SkeletonKey -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$destExe = Join-Path $InstallDir "SkeletonKey.exe"
Copy-Item $publishedExe $destExe -Force

# Lock ACLs: SYSTEM and Administrators have Full Control; Users can read/execute.
& icacls.exe $InstallDir /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "Users:(OI)(CI)RX" /inheritance:r | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed ($LASTEXITCODE)" }

# Persist shared port setting.
$settingsPath = Join-Path $InstallDir "settings.json"
"{`"port`":$Port}" | Set-Content -Path $settingsPath -NoNewline -Encoding utf8

# Allow inbound TCP on Private networks.
Get-NetFirewallRule -DisplayName $firewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName $firewallRuleName -Direction Inbound -Action Allow `
    -Protocol TCP -LocalPort $Port -Profile Private -Enabled True | Out-Null

# Register SYSTEM boot service task (Session 0 -> spawns SYSTEM worker in active console session).
$svcAction = New-ScheduledTaskAction -Execute $destExe -Argument "--service" -WorkingDirectory $InstallDir
$svcTrigger = New-ScheduledTaskTrigger -AtStartup
$svcPrincipal = New-ScheduledTaskPrincipal -UserId "S-1-5-18" -LogonType ServiceAccount -RunLevel Highest
$svcSettings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0) `
    -RestartInterval (New-TimeSpan -Minutes 1) -RestartCount 999
Register-ScheduledTask -TaskName $serviceTaskName -Action $svcAction -Trigger $svcTrigger `
    -Principal $svcPrincipal -Settings $svcSettings -Force `
    -Description "SkeletonKey SYSTEM input service (supports elevated windows, UAC prompts, and lock/logon screen)." | Out-Null

# Remove stale Startup-folder shortcuts that would launch a second tray instance.
$startupDirs = @(
    [Environment]::GetFolderPath('Startup'),
    [Environment]::GetFolderPath('CommonStartup')
)
foreach ($dir in $startupDirs) {
    if (-not $dir) { continue }
    Get-ChildItem -LiteralPath $dir -Filter 'SkeletonKey*.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
        Write-Host "Removed stale startup shortcut: $($_.FullName)"
    }
}
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
if (Get-ItemProperty -Path $runKey -Name "SkeletonKey" -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $runKey -Name "SkeletonKey" -ErrorAction SilentlyContinue
    Write-Host "Removed stale HKCU Run entry: SkeletonKey"
}

# Register user-session tray task (for status icon & bidirectional clipboard sync).
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$trayAction = New-ScheduledTaskAction -Execute $destExe -Argument "--minimized" -WorkingDirectory $InstallDir
$trayTrigger = New-ScheduledTaskTrigger -AtLogOn -User $sid
$trayPrincipal = New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited
$traySettings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
Register-ScheduledTask -TaskName $trayTaskName -Action $trayAction -Trigger $trayTrigger `
    -Principal $trayPrincipal -Settings $traySettings -Force `
    -Description "SkeletonKey tray icon and clipboard bridge." | Out-Null

Start-ScheduledTask -TaskName $serviceTaskName
Start-Sleep -Seconds 1
Start-ScheduledTask -TaskName $trayTaskName

Write-Host ""
Write-Host "SkeletonKey UAC service installed and started on port $Port."
Write-Host "  Service task : $serviceTaskName (AtStartup, SYSTEM)"
Write-Host "  Tray task    : $trayTaskName (AtLogOn, clipboard + status)"
Write-Host "  Binary       : $destExe"
