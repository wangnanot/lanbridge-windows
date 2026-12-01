using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using LanBridge.Protocol;

namespace LanBridge.Service;

internal sealed class FieldAccessService : ServiceBase
{
    private CancellationTokenSource? stopped;
    private Task? listener;

    public FieldAccessService()
    {
        ServiceName = BridgePipe.ServiceName;
    }

    public static void Main() => Run(new FieldAccessService());

    protected override void OnStart(string[] args)
    {
        stopped = new CancellationTokenSource();
        listener = Task.Run(() => ListenAsync(stopped.Token));
    }

    protected override void OnStop()
    {
        stopped?.Cancel();
        listener?.GetAwaiter().GetResult();
        stopped?.Dispose();
    }

    private static async Task ListenAsync(CancellationToken stop)
    {
        await using var bridge = new ConnectionManager();
        try { await FieldTunnel.RecoverAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();
        security.SetOwner(system);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(system,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            BridgePipe.OperatorRights, AccessControlType.Allow));
        while (!stop.IsCancellationRequested)
        {
            using var pipe = NamedPipeServerStreamAcl.Create(BridgePipe.Name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
            try
            {
                await pipe.WaitForConnectionAsync(stop);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                var request = await BridgePipe.ReadAsync<Request>(pipe, budget.Token);
                var account = pipe.GetImpersonationUserName();
                if (string.IsNullOrWhiteSpace(account))
                    throw new UnauthorizedAccessException();
                var sid = ((SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier))).Value;
                await BridgePipe.WriteAsync(pipe, await bridge.HandleAsync(request, sid, account, budget.Token), budget.Token);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (IdentityNotMappedException) { }
            catch (InvalidDataException) { }
            catch (System.Text.Json.JsonException) { }
        }
    }
}


