using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Text.Json;

namespace LanBridge.Protocol;

public sealed record Site(string Id, string Name, string Location, string Network, string Address, string? Target, int Port, string? NameEn = null, string? LocationEn = null, bool? Online = null);
public sealed record Request(string Operation, string? SiteId = null, string? Token = null);
public sealed record Snapshot(string Phase, string? SiteId, string Message, string? Address = null, DateTimeOffset? ConnectedAt = null,
    string? Probe = null, string[]? Events = null, string? MessageEn = null, string? ProbeEn = null, string[]? EventsEn = null,
    string? TunnelAddress = null, string? GatewayAddress = null);
public sealed record Reply(Site[] Sites, Snapshot Current, string Account, string? Error = null, string? ErrorEn = null);

public static class BridgePipe
{
    public const string Name = "LanBridge.FieldAccess.1";
    public const string Adapter = "LanBridge-TAP";
    public const string ServiceName = "LanBridgeFieldAccess";
    public const PipeAccessRights OperatorRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData |
        PipeAccessRights.ReadAttributes | PipeAccessRights.WriteAttributes | PipeAccessRights.ReadExtendedAttributes |
        PipeAccessRights.WriteExtendedAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;
    private const int MaximumLength = 262144;

    public static async Task<Reply> CallAsync(Request request, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var pipe = new NamedPipeClientStream(".", Name, OperatorRights, PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Impersonation, HandleInheritability.None);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await pipe.ConnectAsync(timeout.Token);
        if (pipe.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
            is not System.Security.Principal.SecurityIdentifier owner ||
            !owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid))
            throw new UnauthorizedAccessException("无法验证本机服务。");
        timeout.CancelAfter(TimeSpan.FromSeconds(17));
        await WriteAsync(pipe, request, timeout.Token);
        return await ReadAsync<Reply>(pipe, timeout.Token);
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > MaximumLength)
            throw new InvalidDataException("消息过长。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaximumLength)
            throw new InvalidDataException("消息长度无效。");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("消息内容无效。");
    }
}




