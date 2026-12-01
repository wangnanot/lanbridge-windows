using System.Net.NetworkInformation;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LanBridge.Protocol;

namespace LanBridge.Service;

internal sealed class ConnectionManager : IAsyncDisposable
{
    private readonly object stateLock = new();
    private readonly Queue<(string Chinese, string English)> events = new();
    private Snapshot current = new("idle", null, "请选择一个现场。", MessageEn: "Choose a site to connect.");
    private string? owner;
    private CancellationTokenSource? connection;
    private Task? tunnel;
    private long lastDesktopContact;


    public async Task<Reply> HandleAsync(Request request, string sid, string account, CancellationToken budget)
    {
        if (request.Operation == "status" && owner == sid)
            Interlocked.Exchange(ref lastDesktopContact, Environment.TickCount64);
        Site[] sites;
        try { sites = SiteStore.ForUser(sid); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or JsonException or ArgumentException or NullReferenceException)
        {
            return new([], new("configuration", null, "站点配置无法读取，请联系管理员。", MessageEn: "Site configuration couldn't be read. Contact your administrator."), account);
        }

        try
        {
            if (request.Operation != "status")
            {
                if (owner is not null && owner != sid && tunnel is { IsCompleted: false })
                    return View(sites, sid, account, "另一 Windows 用户正在使用现场连接。", "Another Windows user is using the site connection.");
                switch (request.Operation)
                {
                    case "field-connect":
                        if (request.Token is not { Length: > 20 and < 4096 } token ||
                            request.SiteId is not { } id ||
                            !System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,40}\z"))
                            return View(sites, sid, account, "请登录 Continm 后选择站点。", "Sign in to Continm and select a site.");
                        if (owner == sid && tunnel is { IsCompleted: false } && Current().SiteId == id)
                            break;
                        await StopAsync();
                        owner = sid;
                        Interlocked.Exchange(ref lastDesktopContact, Environment.TickCount64);
                        lock (stateLock) events.Clear();
                        Set(new("preparing", id, "正在领取站点连接授权。", MessageEn: "Getting permission to connect to the site."));
                        connection = new CancellationTokenSource();
                        var fieldToken = connection.Token;
                        tunnel = Task.Run(() => StartFieldAsync(id, token, fieldToken));
                        break;
                    case "connect":
                        var site = sites.FirstOrDefault(site => site.Id == request.SiteId);
                        if (site is null)
                            return View(sites, sid, account, "该站点尚未授权。", "Your account isn't authorized to use this site.");
                        if (await StartAsync(site, sid) is { } conflict)
                            return View(sites, sid, account, conflict.Chinese, conflict.English);
                        break;
                    case "field-sign-out":
                        await StopAsync();
                        owner = null;
                        lock (stateLock) events.Clear();
                        Set(new("idle", null, "请选择一个现场。", MessageEn: "Choose a site to connect."));
                        break;
                    case "disconnect":
                        await StopAsync();
                        Set(new("idle", null, "已断开现场连接。", MessageEn: "Disconnected from the site."));
                        break;
                    case "probe":
                        await ProbeAsync(sites, sid, budget);
                        break;
                    default:
                        return View(sites, sid, account, "此操作无效。", "This action is unavailable.");
                }
            }
            return View(sites, sid, account);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or SocketException or OperationCanceledException)
        {
            return View(sites, sid, account, "操作未完成。请重试或查看诊断。", "Couldn't complete the action. Try again or view diagnostics.");
        }
    }

    private Reply View(Site[] sites, string sid, string account, string? error = null, string? errorEn = null)
    {
        lock (stateLock)
        {
            if (owner != sid)
            {
                var busy = tunnel is { IsCompleted: false };
                return new(sites, new(busy ? "busy" : "idle", null, busy ? "另一 Windows 用户正在使用现场连接。" : "请选择一个现场。",
                    MessageEn: busy ? "Another Windows user is using the site connection." : "Choose a site to connect."), account, error, errorEn);
            }
            return new(sites, current with
            {
                Events = events.Select(entry => entry.Chinese).ToArray(),
                EventsEn = events.Select(entry => entry.English).ToArray()
            }, account, error, errorEn);
        }
    }

    private async Task<(string Chinese, string English)?> StartAsync(Site site, string sid)
    {
        if (owner == sid && tunnel is { IsCompleted: false } && Current().SiteId == site.Id)
            return null;
        var conflict = SiteStore.Overlap(site);
        if (conflict is not null)
        {
            var message = $"本机网卡 {conflict} 与现场 {site.Network} 重叠。请切换到其他本地网络后重试。";
            var messageEn = $"The local adapter {conflict} overlaps the site network {site.Network}. Switch local networks and try again.";
            if (tunnel is { IsCompleted: false })
                return (message, messageEn);
            owner = sid;
            lock (stateLock) events.Clear();
            Set(new("conflict", site.Id, message, MessageEn: messageEn));
            return null;
        }
        await StopAsync();
        owner = sid;
        lock (stateLock) events.Clear();
        Set(new("preparing", site.Id, "正在准备现场虚拟网卡。", MessageEn: "Preparing the virtual network adapter."));
        connection = new CancellationTokenSource();
        var token = connection.Token;
        tunnel = Task.Run(() => RunAsync(site, token));
        return null;
    }

    private async Task StartFieldAsync(string site, string bearer, CancellationToken token)
    {
        try
        {
            await FieldTunnel.RunAsync(site, bearer, SetField,
                () => Environment.TickCount64 - Interlocked.Read(ref lastDesktopContact) < 40_000, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OpenVpnException ex) { SetField(new("failed", site, ex.Message, MessageEn: ex.English)); }
        catch (FieldRequestException ex)
        {
            var description = ex.Code switch
            {
                "GATEWAY_OFFLINE" => ("现场网关离线。在线后可以重试。", "The site gateway is offline. Try again when it comes online."),
                "LAN_REQUIRED" => ("请让站点管理员在 Continm 中设置现场网段。", "Ask your site administrator to set the LAN subnet in Continm."),
                "SITE_FULL" => ("现场连接地址已用完。请联系站点管理员。", "The site ran out of connection addresses. Contact your administrator."),
                "FORBIDDEN" or "LEASE_EXPIRED" => ("站点连接权限已结束。请联系站点管理员。", "Site access has ended. Contact your site administrator."),
                _ when ex.Status == HttpStatusCode.Unauthorized => ("登录已过期。请重新登录。", "Your sign-in expired. Sign in again."),
                _ => ("暂时无法领取站点配置。请稍后重试。", "Site configuration is temporarily unavailable. Try again shortly.")
            };
            SetField(new("failed", site, description.Item1, MessageEn: description.Item2));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or
            NetworkInformationException or FormatException or ArgumentException or HttpRequestException or JsonException or OperationCanceledException)
        {
            SetField(new("failed", site, "无法建立现场连接。请检查网络，或运行安装程序修复。",
                MessageEn: "Couldn't reach the site. Check your network or run Setup to repair."));
        }
        void SetField(Snapshot next)
        {
            if (!token.IsCancellationRequested) Set(next);
        }
    }

    private async Task RunAsync(Site site, CancellationToken token)
    {
        try
        {
            await OpenVpn.EnsureTapAsync(token);
            Set(new("connecting", site.Id, "正在连接中心节点。", MessageEn: "Connecting to the relay."));
            await OpenVpn.RunAsync(site, phase =>
            {
                if (token.IsCancellationRequested)
                    return;
                Set(phase switch
                {
                    "addressing" => new("addressing", site.Id, "隧道已建立，正在为虚拟网卡配置地址。", MessageEn: "Tunnel established. Configuring the virtual adapter."),
                    "connected" => new("connected", site.Id, "可以打开工程软件搜索和访问设备。",
                        site.Address, DateTimeOffset.Now, MessageEn: "Open your engineering software to find and access devices."),
                    "reconnecting" => new("connecting", site.Id, "正在尝试重新接入现场。", MessageEn: "Reconnecting to the site."),
                    _ => new("connecting", site.Id, "正在连接中心节点。", MessageEn: "Connecting to the relay.")
                });
            }, token);
            if (!token.IsCancellationRequested)
                Set(new("failed", site.Id, "隧道已结束。请检查中心节点或网络，再重新连接。", MessageEn: "The tunnel ended. Check the relay and your network, then reconnect."));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OpenVpnException ex)
        {
            Set(new("failed", site.Id, ex.Message, MessageEn: ex.English));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or NetworkInformationException)
        {
            Set(new("failed", site.Id, "虚拟网卡或隧道启动失败。请联系管理员检查安装。", MessageEn: "The adapter or tunnel couldn't start. Ask your administrator to check the installation."));
        }
    }

    private async Task ProbeAsync(Site[] sites, string sid, CancellationToken budget)
    {
        var snapshot = Current();
        var site = sites.FirstOrDefault(site => site.Id == snapshot.SiteId);
        if (owner != sid || snapshot.Phase != "connected" || site?.Target is null)
            return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var message = $"目标 {site.Target}:{site.Port} 可访问。";
        var messageEn = $"Device {site.Target}:{site.Port} is reachable.";
        try
        {
            using var client = new TcpClient(new IPEndPoint(IPAddress.Parse(site.Address), 0));
            await client.ConnectAsync(IPAddress.Parse(site.Target), site.Port, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            message = $"目标 {site.Target}:{site.Port} 未响应。请检查设备电源、地址和端口。";
            messageEn = $"Device {site.Target}:{site.Port} didn't respond. Check its power, address, and port.";
        }
        lock (stateLock)
        {
            if (current == snapshot)
                Set(snapshot with { Probe = message, ProbeEn = messageEn }, message, messageEn);
        }
    }

    private async Task StopAsync()
    {
        if (connection is not null)
        {
            connection.Cancel();
            if (tunnel is not null)
                await tunnel;
            connection.Dispose();
        }
        connection = null;
        tunnel = null;
    }

    private Snapshot Current()
    {
        lock (stateLock) return current;
    }

    private void Set(Snapshot next, string? message = null, string? messageEn = null)
    {
        lock (stateLock)
        {
            if (current.Phase != next.Phase || message is not null)
            {
                var time = DateTime.Now.ToString("HH:mm:ss");
                events.Enqueue(($"{time}  {message ?? next.Message}", $"{time}  {messageEn ?? next.MessageEn ?? next.Message}"));
                if (events.Count > 32)
                    events.Dequeue();
            }
            current = next;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}



