param(
    [Parameter(Mandatory)][string]$DesktopPath,
    [Parameter(Mandatory)][string]$Lab,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference='Stop'
$uiScript=Join-Path $PSScriptRoot 'UI-Automation.ps1'
$invokeBridge=Join-Path $PSScriptRoot 'Invoke-Bridge.ps1'
$verifyEthernet=Join-Path $PSScriptRoot 'Verify-L2.ps1'
$principal=New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -RunLevel Limited -LogonType Interactive
$firstTask='LanBridgeDesktopQA'
$restoreTask='LanBridgeDesktopRestoreQA'
function Launch-Desktop([string]$Task,[string]$Theme) {
    $action=New-ScheduledTaskAction -Execute $DesktopPath -Argument $Theme -WorkingDirectory (Split-Path $DesktopPath)
    Register-ScheduledTask -TaskName $Task -Principal $principal -Action $action -Force | Out-Null
    Start-ScheduledTask -TaskName $Task
}
function UI([string]$Action,[string]$Name,[string]$Value) {
    $params=@('-NoProfile','-ExecutionPolicy','Bypass','-File',$uiScript,'-Action',$Action,'-TimeoutSeconds','10')
    if($Name) { $params+=@('-Name',$Name) }
    if($Value) { $params+=@('-Value',$Value) }
    powershell.exe @params
    if ($LASTEXITCODE -ne 0) { throw "UI 操作失败 $Action $Name" }
}
function Read-Status { (& $invokeBridge -Operation status).Current }
function Wait-Connection([string]$Expected,[string]$Site) {
    for($n=0;$n -lt 35;$n++){
        $s=Read-Status
        if($s.Phase -eq $Expected -and (!$Site -or $s.SiteId -eq $Site)) { return $s }
        if($s.Phase -eq 'failed' -and $Expected -eq 'connected') { throw $s.Message }
        Start-Sleep -Milliseconds 300
    }
    throw "预期连接状态 $Expected，实际 $($s.Phase)。$($s.Message)"
}
function Default-Route {
    @(Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' | Select-Object InterfaceIndex,NextHop,RouteMetric)
}

New-Item -ItemType Directory -Force -Path $Evidence | Out-Null
$initial=Read-Status
if ($initial.Phase -notin 'idle','failed','conflict') { throw '请先断开当前连接再做验证。' }
$before=Default-Route
try {
    Launch-Desktop $firstTask '--light'
    UI 'assert' '连接现场'
    UI 'text' '搜索站点' '联调站点 A'
    UI 'select' '联调站点 A'
    UI 'invoke' '连接现场'
    Wait-Connection 'connected' 'pilot-a' | Out-Null
    & $verifyEthernet -Site 'a' -Evidence $Lab
    UI 'invoke' '测目标设备'
    UI 'assert' '目标 10.207.50.19:15020 可访问。'
    UI 'capture' '' (Join-Path $Evidence 'desktop-light.png')
    UI 'close'
    Wait-Connection 'connected' 'pilot-a' | Out-Null

    $oldProcess=(Get-Process -Name 'LanBridge.Desktop').Id
    Launch-Desktop $restoreTask '--light'
    UI 'assert' '断开现场'
    if (($oldProcess -notin @(Get-Process -Name 'LanBridge.Desktop').Id)) { throw '没有恢复原窗口' }
    'PASS 托盘关闭后维持连接，重新启动恢复原窗口'
    UI 'text' '搜索站点' '联调站点'
    UI 'select' '联调站点 B'
    UI 'invoke' '切换至此站点'
    UI 'invoke' '切换现场'
    Wait-Connection 'connected' 'pilot-b' | Out-Null
    & $verifyEthernet -Site 'b' -Evidence $Lab
    UI 'invoke' '测目标设备'
    UI 'assert' '目标 10.207.51.19:15020 可访问。'
    UI 'invoke' '断开现场'
    Wait-Connection 'idle' | Out-Null
    if (Compare-Object $before (Default-Route) -Property InterfaceIndex,NextHop,RouteMetric) { throw '系统默认路由发生变化' }
    if (Get-NetRoute -InterfaceAlias 'LanBridge-TAP' -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object DestinationPrefix -Match '^10\.207'){
        throw '现场路由仍存在'
    }
    'PASS 从窗口切换站点和断开，清理现场路由'
    Get-Process -Name 'LanBridge.Desktop' | Stop-Process
    Start-Sleep -Milliseconds 500
    Launch-Desktop $firstTask '--dark'
    UI 'assert' '连接现场'
    UI 'invoke' '连接现场'
    Wait-Connection 'connected' 'pilot-a' | Out-Null
    UI 'invoke' '测目标设备'
    UI 'assert' '目标 10.207.50.19:15020 可访问。'
    UI 'capture' '' (Join-Path $Evidence 'desktop-dark.png')
    UI 'invoke' '断开现场'
    Wait-Connection 'idle' | Out-Null
    'PASS 已在浅色和深色外观下实际运行'
} finally {
    $current=Read-Status
    if ($current.SiteId -in 'pilot-a','pilot-b') { & $invokeBridge -Operation disconnect | Out-Null }
}

