param(
    [ValidateSet('a','b')][string]$Site = 'a',
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference = 'Stop'
$subnet = if ($Site -eq 'a') { '10.207.50' } else { '10.207.51' }
$other = if ($Site -eq 'a') { 'b' } else { 'a' }
$local = [Net.IPAddress]::Parse("$subnet.101")
$address = Get-NetIPAddress -InterfaceAlias 'LanBridge-TAP' -AddressFamily IPv4
if ($address.IPAddress -notcontains $local.ToString()) { throw 'TAP site address is missing' }
$token = 'LANBRIDGE-TEST-' + [Guid]::NewGuid().ToString('N')
$udp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new($local,0))
try {
    $udp.EnableBroadcast = $true
    $bytes = [Text.Encoding]::ASCII.GetBytes($token)
    $broadcast = [Net.IPEndPoint]::new([Net.IPAddress]::Parse("$subnet.255"),15021)
    $null = $udp.Send($bytes,$bytes.Length,$broadcast)
    $response = $udp.ReceiveAsync().WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    $answer = [Text.Encoding]::ASCII.GetString($response.Buffer)
    if ($answer -ne "${Site}:$token" -or $response.RemoteEndPoint.Address.ToString() -ne "$subnet.19") {
        throw "Unexpected broadcast response $answer"
    }
    Start-Sleep -Milliseconds 300
    $right = Join-Path $Evidence "broadcast-$Site.log"
    $wrong = Join-Path $Evidence "broadcast-$other.log"
    if (!(Select-String -LiteralPath $right -SimpleMatch $token -Quiet)) { throw 'Site did not capture an Ethernet broadcast' }
    if ((Test-Path -LiteralPath $wrong) -and (Select-String -LiteralPath $wrong -SimpleMatch $token -Quiet)) {
        throw 'Broadcast crossed the site boundary'
    }
    "PASS Ethernet broadcast reached site $Site and stayed isolated from $other"
} finally { $udp.Dispose() }
$tcp = [Net.Sockets.TcpClient]::new([Net.IPEndPoint]::new($local,0))
try {
    $null = $tcp.ConnectAsync("$subnet.19",15020).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    $reader = [System.IO.StreamReader]::new($tcp.GetStream())
    $data = $reader.ReadToEndAsync().WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($data -ne "transport-ready:$Site") { throw "Unexpected target reply $data" }
    $neighbor = Get-NetNeighbor -InterfaceAlias 'LanBridge-TAP' -IPAddress "$subnet.19"
    if ($neighbor.LinkLayerAddress -match '^(00[:-])+00$') { throw 'ARP has no resolved MAC' }
    "PASS TCP device endpoint $subnet.19 replied and ARP resolved over TAP"
} finally { $tcp.Dispose() }


