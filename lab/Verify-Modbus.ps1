$ErrorActionPreference = 'Stop'
$snapshot = (& (Join-Path $PSScriptRoot 'Invoke-Bridge.ps1')).Current
if ($snapshot.Phase -ne 'connected' -or $snapshot.SiteId -ne 'pilot-a' -or $snapshot.Address -ne '10.207.50.101') {
    throw 'Connect to the isolated site A fixture before this check.'
}
$source = [Net.IPEndPoint]::new([Net.IPAddress]::Parse($snapshot.Address), 0)
$client = [Net.Sockets.TcpClient]::new($source)
$budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
try {
    $null = $client.ConnectAsync('10.207.50.19',15022,$budget.Token).AsTask().GetAwaiter().GetResult()
    $stream = $client.GetStream()
    $request = [Convert]::FromHexString('002A00000006010300000002')
    $null = $stream.WriteAsync($request,$budget.Token).AsTask().GetAwaiter().GetResult()
    $reply = [byte[]]::new(13)
    $null = $stream.ReadExactlyAsync($reply,$budget.Token).AsTask().GetAwaiter().GetResult()
    $bytes = [Convert]::ToHexString($reply)
    if ($bytes -ne '002A000000070103041234ABCD') { throw "Unexpected Modbus response $bytes" }
    'PASS Modbus TCP FC03 through LanBridge-TAP to isolated site A. Two holding registers returned 0x1234 and 0xABCD.'
} finally {
    $budget.Dispose()
    $client.Dispose()
}

