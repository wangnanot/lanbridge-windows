param(
  [ValidateSet('status','connect','disconnect','probe')][string]$Operation='status',
  [string]$SiteId
)
$ErrorActionPreference='Stop'
$rights='ReadData,WriteData,ReadAttributes,WriteAttributes,ReadExtendedAttributes,WriteExtendedAttributes,ReadPermissions,Synchronize'
$pipe=[IO.Pipes.NamedPipeClientStream]::new('.','LanBridge.FieldAccess.1',[IO.Pipes.PipeAccessRights]$rights,
    [IO.Pipes.PipeOptions]::Asynchronous,[Security.Principal.TokenImpersonationLevel]::Impersonation,[IO.HandleInheritability]::None)
$deadline=[Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
try {
    $pipe.ConnectAsync($deadline.Token).GetAwaiter().GetResult()
    $body=[Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -Compress @{Operation=$Operation;SiteId=$SiteId}))
    $length=[BitConverter]::GetBytes([int]$body.Length)
    $pipe.Write($length,0,4)
    $pipe.Write($body,0,$body.Length)
    $pipe.Flush()
    $pipe.ReadExactlyAsync($length,$deadline.Token).AsTask().GetAwaiter().GetResult()
    $size=[BitConverter]::ToInt32($length,0)
    if ($size -le 0 -or $size -gt 262144) {throw 'Invalid reply size'}
    $reply=[byte[]]::new($size)
    $pipe.ReadExactlyAsync($reply,$deadline.Token).AsTask().GetAwaiter().GetResult()
    ConvertFrom-Json -InputObject ([Text.Encoding]::UTF8.GetString($reply))
} finally {
    $deadline.Dispose()
    $pipe.Dispose()
}



