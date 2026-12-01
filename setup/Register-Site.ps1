[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,47}$')][string]$Id,
    [Parameter(Mandatory)][ValidateLength(1,64)][string]$Name,
    [Parameter(Mandatory)][ValidateLength(1,96)][string]$Location,
    [Parameter(Mandatory)][string]$Network,
    [Parameter(Mandatory)][string]$Address,
    [Parameter(Mandatory)][string]$Profile,
    [string]$Target,
    [ValidateLength(1,64)][string]$NameEn,
    [ValidateLength(1,96)][string]$LocationEn,
    [ValidateRange(0,65535)][int]$Port,
    [string[]]$AllowedUsers = @([Security.Principal.WindowsIdentity]::GetCurrent().Name)
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw '此脚本用于 Windows。' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (!([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请在以管理员身份启动的 PowerShell 中运行。'
}
$prefixMatch = [regex]::Match($Network, '^(\d+\.\d+\.\d+\.\d+)/([1-9]|[12]\d|30)$')
if (!$prefixMatch.Success) { throw '请提供 1 到 30 位前缀的 IPv4 现场网段。' }
function Convert-IPv4([string]$Value) {
    $parsed = [Net.IPAddress]::Parse($Value)
    if ($parsed.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or $parsed.ToString() -ne $Value) {
        throw "无效 IPv4 地址 $Value"
    }
    $bytes = $parsed.GetAddressBytes()
    [array]::Reverse($bytes)
    [BitConverter]::ToUInt32($bytes,0)
}
$prefix = [int]$prefixMatch.Groups[2].Value
$size = [uint64]1 -shl (32 - $prefix)
$networkNumber = Convert-IPv4 $prefixMatch.Groups[1].Value
if ($networkNumber % $size -ne 0) { throw '请提供现场网段的网络地址。' }
$assigned = Convert-IPv4 $Address
if ($assigned -le $networkNumber -or $assigned -ge ($networkNumber + $size - 1)) { throw '虚拟网卡地址须属于现场网段。' }
if ($Target) {
    $device = Convert-IPv4 $Target
    if ($device -le $networkNumber -or $device -ge ($networkNumber + $size - 1) -or $assigned -eq $device -or $Port -eq 0) {
        throw '设备须使用现场网段内不同的地址，并配置有效端口。'
    }
}
$source = Get-Item -LiteralPath $Profile
if ($source.Length -gt 262144) { throw 'OpenVPN 配置文件过大。' }
$content = Get-Content -LiteralPath $source.FullName -Raw
$allowed = @('client','remote','proto','dev','remote-cert-tls','verify-x509-name','tls-version-min','data-ciphers',
    'data-ciphers-fallback','auth','auth-nocache','nobind','persist-key','persist-tun','explicit-exit-notify','resolv-retry')
$embedded = @('ca','cert','key','tls-crypt','tls-crypt-v2')
$inside = $null
$directives = [System.Collections.Generic.HashSet[string]]::new()
foreach ($line in ($content -split "\r?\n")) {
    $value = $line.Trim()
    if ($inside) {
        if ($value -eq "</$inside>") { $inside = $null }
        continue
    }
    if (!$value -or $value.StartsWith('#') -or $value.StartsWith(';')) { continue }
    if ($value -match '^<([a-z0-9-]+)>$' -and $Matches[1] -in $embedded) { $inside = $Matches[1]; $directives.Add($inside) | Out-Null; continue }
    if ($value -notmatch '^([a-z][a-z0-9-]*)(?:\s|$)' -or $Matches[1] -notin $allowed -or
        ($Matches[1] -eq 'dev' -and $value -ne 'dev tap')) { throw "不支持的 OpenVPN 配置行 $value" }
    $directives.Add($Matches[1]) | Out-Null
}
foreach ($directive in @('client','remote','remote-cert-tls','ca','cert','key')) {
    if (!$directives.Contains($directive) -or $inside) { throw "请提供完整的嵌入式 OpenVPN TLS 客户端配置。缺少 $directive" }
}
if ($content -notmatch '(?m)^[ \t]*remote-cert-tls[ \t]+server[ \t]*\r?$') { throw '请校验服务器证书的服务器用途。' }
$root = Join-Path $env:ProgramFiles 'LanBridge'
if (!(Test-Path -LiteralPath (Join-Path $root 'service\LanBridge.Service.exe'))) { throw '请先安装现场互联。' }
$folder = Join-Path $root 'profiles'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '配置目录不能是重解析点。' }
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true,$false)
foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
    $rule = [Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),
        'FullControl','ContainerInherit,ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $folder -AclObject $acl
$sids = @($AllowedUsers | ForEach-Object {
    if ($_ -match '^S-1-') { [Security.Principal.SecurityIdentifier]::new($_).Value }
    else { [Security.Principal.NTAccount]::new($_).Translate([Security.Principal.SecurityIdentifier]).Value }
})
$config = Join-Path $folder 'sites.json'
$profiles = @()
if (Test-Path -LiteralPath $config) { $profiles = @(Get-Content -LiteralPath $config -Raw | ConvertFrom-Json) }
$profiles = @($profiles | Where-Object { $_.Site.Id -ne $Id })
$profiles += [pscustomobject]@{
    Site = @{ Id = $Id; Name = $Name; Location = $Location; NameEn = $(if($NameEn) { $NameEn }); LocationEn = $(if($LocationEn) { $LocationEn }); Network = $Network; Address = $Address; Target = $(if($Target) { $Target }); Port = $Port }
    AllowedUsers = $sids
}
[IO.File]::WriteAllText((Join-Path $folder "$Id.ovpn"), $content, [Text.UTF8Encoding]::new($false))
$temp = Join-Path $folder 'sites.new'
[IO.File]::WriteAllText($temp, (ConvertTo-Json -InputObject $profiles -Depth 5), [Text.UTF8Encoding]::new($false))
[IO.File]::Move($temp,$config,$true)
Write-Output "已配置站点 $Name"

