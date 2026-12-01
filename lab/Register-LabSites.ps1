param([Parameter(Mandatory)][string]$Evidence)
$ErrorActionPreference='Stop'
$setup=Join-Path (Split-Path $PSScriptRoot -Parent) 'setup/Register-Site.ps1'
$siteA = @{ Id='pilot-a'; Name='联调站点 A'; Location='隔离验证 · 二层设备网络'; NameEn='Test site A'; LocationEn='Isolated lab · Layer 2 network'; Network='10.207.50.0/24'; Address='10.207.50.101'
    Target='10.207.50.19'; Port=15020; Profile=(Join-Path $Evidence 'site-a.ovpn') }
$siteB = @{ Id='pilot-b'; Name='联调站点 B'; Location='隔离验证 · 独立广播域'; NameEn='Test site B'; LocationEn='Isolated lab · Separate broadcast domain'; Network='10.207.51.0/24'; Address='10.207.51.101'
    Target='10.207.51.19'; Port=15020; Profile=(Join-Path $Evidence 'site-b.ovpn') }
& $setup @siteA
& $setup @siteB

