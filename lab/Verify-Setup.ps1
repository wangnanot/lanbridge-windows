param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$Evidence,
    [version]$ExpectedVersion = '0.1.3.0'
)
$ErrorActionPreference='Stop'
$uiScript=Join-Path $PSScriptRoot 'UI-Automation.ps1'
$cache=Join-Path $env:LOCALAPPDATA ("LanBridgeBuild\release-" + $ExpectedVersion.ToString(3))
New-Item -ItemType Directory -Path $cache,$Evidence -Force | Out-Null
$setup=Join-Path $cache 'LanBridge-Setup-x64.exe'
Copy-Item -LiteralPath $SetupPath -Destination $setup -Force
function Launch-Setup([string]$Language,[string]$Log) {
    $known=@((Get-Process -Name 'wixstdba' -ErrorAction SilentlyContinue).Id)
    $argsList=@('/norestart','/log',('"' + $Log + '"'))
    if($Language){$argsList=@('-lang',$Language)+$argsList}
    $engine=Start-Process -FilePath $setup -ArgumentList $argsList -PassThru
    for($i=0;$i -lt 80;$i++){
        $ba=Get-Process -Name 'wixstdba' -ErrorAction SilentlyContinue | Where-Object { $_.Id -notin $known } | Select-Object -First 1
        if($ba){return [pscustomobject]@{ Engine=$engine; Window=$ba }}
        if($engine.HasExited){throw "Setup exited $($engine.ExitCode)"}
        Start-Sleep -Milliseconds 200
    }
    throw 'Setup window did not start'
}
function UI($App,[string]$Action,[string]$Name,[string]$Value,[int]$Timeout=15) {
    $params=@('-NoProfile','-ExecutionPolicy','Bypass','-File',$uiScript,'-ProcessId',$App.Window.Id,'-Action',$Action,'-TimeoutSeconds',$Timeout)
    if($Name) {$params+=@('-Name',$Name)}
    if($Value) {$params+=@('-Value',$Value)}
    powershell.exe @params
    if($LASTEXITCODE -ne 0){throw "Setup UI failed $Action $Name"}
}
$englishLog=Join-Path $cache 'english.log'
$preview=Launch-Setup '1033' $englishLog
UI $preview 'assert' 'Install'
UI $preview 'capture' '' (Join-Path $Evidence 'setup-en.png')
if(Select-String -LiteralPath $englishLog -SimpleMatch 'Apply begin' -Quiet){throw 'Unexpected install in preview'}
$preview.Window,$preview.Engine | Stop-Process -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 700
$chineseLog=Join-Path $cache 'default.log'
$installation=Launch-Setup '' $chineseLog
UI $installation 'assert' '安装'
UI $installation 'capture' '' (Join-Path $Evidence 'setup-zh.png')
UI $installation 'invoke' '安装'
UI $installation 'assert' '打开现场互联' '' 85
UI $installation 'invoke' '打开现场互联'
if(!$installation.Engine.WaitForExit(10000)){throw 'Installer did not exit on launch'}
if($installation.Engine.ExitCode -ne 0){throw "Setup exit $($installation.Engine.ExitCode)"}
$exe=Join-Path $env:ProgramFiles 'LanBridge\desktop\LanBridge.Desktop.exe'
if ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -ne $ExpectedVersion.ToString()){throw 'Unexpected installed version'}
if ((Get-Service LanBridgeFieldAccess).Status -ne 'Running'){throw 'Service did not start'}
for($i=0;$i -lt 25;$i++){
    if(Get-Process -Name 'LanBridge.Desktop' -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0){ break }
    Start-Sleep -Milliseconds 300
}
if(!(Get-Process -Name 'LanBridge.Desktop' -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0)){throw 'Launch button did not open the installed app'}
'PASS reviewed both installer languages and completed installation and first launch through the Chinese wizard'
Select-String -LiteralPath $chineseLog -Pattern 'WixStdBALanguageId =','Exit code:' | Select-Object -Last 2 | ForEach-Object Line

