param(
    [Parameter(Mandatory)][string]$DesktopPath,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference='Stop'
$principal=New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -RunLevel Limited -LogonType Interactive
$task='LanBridgeDesktopQA'
$bridge=Join-Path $PSScriptRoot 'Invoke-Bridge.ps1'
function Start-Desktop {
    $action=New-ScheduledTaskAction -Execute $DesktopPath -Argument '--light'
    Register-ScheduledTask -TaskName $task -Principal $principal -Action $action -Force | Out-Null
    Start-ScheduledTask -TaskName $task
}
function UI([string]$Action,[string]$Name,[string]$Value) {
    $params=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'UI-Automation.ps1'),'-Action',$Action,'-TimeoutSeconds','12')
    if($Name) { $params+=@('-Name',$Name) }
    if($Value) { $params+=@('-Value',$Value) }
    powershell.exe @params
    if ($LASTEXITCODE -ne 0) { throw "UI action failed $Action $Name" }
}
if ((& $bridge).Current.Phase -notin 'idle','conflict','failed') { throw 'Disconnect before running localization checks.' }
New-Item -ItemType Directory -Force -Path $Evidence | Out-Null
Get-Process -Name 'LanBridge.Desktop' -ErrorAction SilentlyContinue | Stop-Process
Start-Desktop
try {
    UI 'assert' '连接现场'
    UI 'key' '语言'
    UI 'key' 'English'
    UI 'assert' 'Test site A'
    UI 'select' 'Test site A'
    UI 'invoke' 'Connect'
    UI 'assert' 'Connected to the site'
    UI 'invoke' 'Test device'
    UI 'assert' 'Device 10.207.50.19:15020 is reachable.'
    UI 'capture' '' (Join-Path $Evidence 'desktop-en.png')
    $initial=(& $bridge).Current
    UI 'key' 'Language'
    UI 'key' '简体中文'
    UI 'assert' '已接入现场网段'
    UI 'assert' '目标 10.207.50.19:15020 可访问。'
    UI 'capture' '' (Join-Path $Evidence 'desktop-zh.png')
    $after=(& $bridge).Current
    if ($initial.SiteId -ne $after.SiteId -or $initial.ConnectedAt -ne $after.ConnectedAt) { throw 'Language change restarted the tunnel' }
    'PASS live language switching preserved the established session and localized its existing probe result'
    UI 'key' '语言'
    UI 'key' 'English'
    Get-Process -Name 'LanBridge.Desktop' | Stop-Process
    Start-Sleep -Milliseconds 700
    Start-Desktop
    UI 'assert' 'Connected to the site'
    UI 'assert' 'Device 10.207.50.19:15020 is reachable.'
    'PASS preferred language persisted on restart'
    UI 'invoke' 'Disconnect'
    UI 'assert' 'Disconnected'
    UI 'key' 'Language'
    UI 'key' 'Use system language'
    UI 'assert' '连接现场'
} finally {
    if ((& $bridge).Current.SiteId -eq 'pilot-a') { & $bridge -Operation disconnect | Out-Null }
}

