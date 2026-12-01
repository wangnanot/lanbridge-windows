param(
    [string]$DotNet = 'dotnet',
    [string]$Go = 'go',
    [string]$WireGuardMsi = (Join-Path $env:LOCALAPPDATA 'LanBridgeBuild\wireguard-amd64-1.1.1.msi'),
    [string]$OpenVpnMsi = (Join-Path $env:LOCALAPPDATA 'LanBridgeBuild\OpenVPN-2.7.9-I002-amd64.msi'),
    [string]$TapArchive = (Join-Path $env:LOCALAPPDATA 'LanBridgeBuild\tap-windows6-9.27.0-win10.zip'),
    [switch]$Release,
    [ValidatePattern('^[a-fA-F0-9]{40}$')][string]$SigningCertificateThumbprint,
    [string]$SignTool = 'signtool.exe',
    [uri]$TimestampUrl = 'http://timestamp.digicert.com'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

function Assert-Publisher([string]$Path, [string]$Publisher) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne $Publisher) {
        throw "无法验证文件签名 $Path"
    }
}

function Invoke-Build([string[]]$Arguments) {
    & $DotNet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "构建失败，退出代码 $LASTEXITCODE" }
}

function Invoke-Wix([string[]]$Arguments) {
    & $wixTool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "WiX 执行失败，退出代码 $LASTEXITCODE" }
}

function Sign-Artifact([string]$Path) {
    & $signToolPath sign @certificateStore /sha1 $SigningCertificateThumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $Path
    if ($LASTEXITCODE -ne 0) { throw "签名失败 $Path" }
    & $signToolPath verify /pa /tw /v $Path
    if ($LASTEXITCODE -ne 0) { throw "签名或时间戳验证失败 $Path" }
}

if ($Release -and !$SigningCertificateThumbprint) {
    throw '正式发布需要通过 -SigningCertificateThumbprint 指定代码签名证书。'
}
if ($SigningCertificateThumbprint) {
    if (!$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -notin 'https','http') {
        throw '请输入有效的代码签名时间戳服务地址。'
    }
    $certificate = Get-ChildItem Cert:\CurrentUser\My,Cert:\LocalMachine\My -CodeSigningCert |
        Where-Object { $_.Thumbprint -eq $SigningCertificateThumbprint -and $_.HasPrivateKey -and
            $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date) } | Select-Object -First 1
    if (!$certificate) { throw '找不到当前可用且带私钥的代码签名证书。' }
    $certificateStore = @(if ($certificate.PSParentPath -like '*\LocalMachine\My') { '/sm' })
    $signToolPath = (Get-Command $SignTool -CommandType Application).Source
}

$downloads = @(
    @{ Path=$OpenVpnMsi; Url='https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.9-I002-amd64.msi' }
    @{ Path=$WireGuardMsi; Url='https://download.wireguard.com/windows-client/wireguard-amd64-1.1.1.msi' }
    @{ Path=$TapArchive; Url='https://github.com/OpenVPN/tap-windows6/releases/download/9.27.0/dist.win10.zip' }
)
foreach ($download in $downloads) {
    if (!(Test-Path -LiteralPath $download.Path -PathType Leaf)) {
        $parent = Split-Path ([IO.Path]::GetFullPath($download.Path)) -Parent
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        Invoke-WebRequest -Uri $download.Url -OutFile $download.Path
    }
}
Assert-Publisher $OpenVpnMsi 'OpenVPN Inc.'
Assert-Publisher $WireGuardMsi 'WireGuard LLC'
$tapHash = '36E2609B7CEEFEDCB978CE5C48CAF9E0E5AF83423717C4E2E3C1D7EBCA8F62A5'
if ((Get-FileHash -LiteralPath $TapArchive).Hash -ne $tapHash) {
    throw 'TAP 驱动压缩包的 SHA-256 校验失败。'
}

$openVpnInput = (Resolve-Path -LiteralPath $OpenVpnMsi).Path
$wireGuardInput = (Resolve-Path -LiteralPath $WireGuardMsi).Path
$tapInput = (Resolve-Path -LiteralPath $TapArchive).Path

Push-Location -LiteralPath $root
try {
    $staging = Join-Path $root 'out\installer'
    $tapPayload = Join-Path $root 'out\tap'
    $buildInputs = Join-Path $root 'out\installer-inputs'
    New-Item -ItemType Directory -Path $staging,$tapPayload,$buildInputs -Force | Out-Null

    # Use the CLI from the same WiX SDK as the installer projects.
    $wixBin = & $DotNet msbuild setup/LanBridge.Setup.wixproj -nologo -getProperty:WixBinDir
    if ($LASTEXITCODE -ne 0) { throw '无法定位 WiX SDK。' }
    $wixTool = Join-Path $wixBin '..\net472\x64\wix.exe'
    $extracted = Join-Path $buildInputs 'openvpn'
    Invoke-Wix @('msi','decompile','-sui','-x',$extracted,'-o',(Join-Path $buildInputs 'openvpn.wxs'),$openVpnInput)
    $openVpnFiles = Join-Path $extracted 'File'
    Assert-Publisher (Join-Path $openVpnFiles 'tapctl.exe') 'OpenVPN Inc.'
    Assert-Publisher (Join-Path $openVpnFiles 'vcruntime140.dll') 'Microsoft Corporation'
    foreach ($name in 'tapctl.exe','vcruntime140.dll','license.txt') {
        Copy-Item -LiteralPath (Join-Path $openVpnFiles $name) -Destination $tapPayload -Force
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($tapInput)
    try {
        foreach ($name in 'OemVista.inf','tap0901.cat','tap0901.sys') {
            $entry = $archive.GetEntry("dist.win10/amd64/$name")
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $tapPayload $name), $true)
        }
    } finally { $archive.Dispose() }
    Assert-Publisher (Join-Path $tapPayload 'tap0901.cat') 'Microsoft Windows Hardware Compatibility Publisher'

    Invoke-Build @('publish','src/Desktop/LanBridge.Desktop.csproj','-c','Release','-p:Platform=x64','-o','out/desktop')
    Invoke-Build @('publish','src/Service/LanBridge.Service.csproj','-c','Release','-o','out/service')
    $vxlan = Join-Path $root 'src\Vxlan'
    Push-Location -LiteralPath $vxlan
    try {
        & $Go build -trimpath -o (Join-Path $root 'out/service/lanbridge-vxlan.exe') .
        if ($LASTEXITCODE -ne 0) { throw "VXLAN 构建失败，退出代码 $LASTEXITCODE" }

        $notices = foreach ($module in 'github.com/songgao/water','golang.org/x/sys') {
            $moduleDir = & $Go list -m -f '{{.Dir}}' $module
            if ($LASTEXITCODE -ne 0 -or !$moduleDir) { throw "无法定位依赖的许可证 $module" }
            $module
            Get-Content -LiteralPath (Join-Path $moduleDir 'LICENSE') -Raw
        }
        $notices | Set-Content -LiteralPath (Join-Path $root 'out/service/VXLAN-DEPENDENCY-LICENSES.txt') -Encoding utf8
    } finally { Pop-Location }

    Invoke-Build @('build','setup/LanBridge.Setup.wixproj','-c','Release',"-p:OutputPath=$staging","-p:BaseIntermediateOutputPath=obj/Product/")
    if ($SigningCertificateThumbprint) { Sign-Artifact (Join-Path $staging 'LanBridge.msi') }

    $bundleOutput = Join-Path $buildInputs 'bundle'
    Invoke-Build @('build','setup/LanBridge.Bundle.wixproj','-c','Release',"-p:OutputPath=$bundleOutput","-p:WireGuardMsi=$wireGuardInput","-p:BaseIntermediateOutputPath=obj/Bundle/")
    $bundle = Join-Path $bundleOutput 'LanBridge-Setup-x64.exe'
    $output = Join-Path $staging 'LanBridge-Setup-x64.exe'
    if ($SigningCertificateThumbprint) {
        $engine = Join-Path $buildInputs 'BurnEngine.exe'
        $signedBundle = Join-Path $buildInputs 'LanBridge-Setup-x64.signed.exe'
        Invoke-Wix @('burn','detach',$bundle,'-engine',$engine)
        Sign-Artifact $engine
        Invoke-Wix @('burn','reattach',$bundle,'-engine',$engine,'-o',$signedBundle)
        Sign-Artifact $signedBundle
        $bundle = $signedBundle
        $releaseOutput = Join-Path $staging 'release'
        New-Item -ItemType Directory -Path $releaseOutput -Force | Out-Null
        $output = Join-Path $releaseOutput 'LanBridge-Setup-x64.exe'
    }
    Copy-Item -LiteralPath $bundle -Destination $output -Force
    Get-Item -LiteralPath $output
} finally { Pop-Location }
