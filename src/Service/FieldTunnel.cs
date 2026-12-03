using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using LanBridge.Protocol;

namespace LanBridge.Service;

internal static class FieldTunnel
{
    private const string Tunnel = "LanBridgeField";
    private const int TapMtu = 1370;
    private const string TapAddressComment = "# LanBridge TAP address: ";
    private static readonly string WgDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard");
    private static readonly string WireGuard = Path.Combine(WgDirectory, "wireguard.exe");
    private static readonly string Wg = Path.Combine(WgDirectory, "wg.exe");
    private static readonly string Netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
    private static readonly string Ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
    private static readonly string SessionFile = Path.Combine(AppContext.BaseDirectory, "active", Tunnel + ".conf");

    public static async Task RecoverAsync()
    {
        var hasConfig = File.Exists(SessionFile);
        if (!hasConfig && !TunnelServiceExists()) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        try
        {
            if (TunnelServiceExists())
            {
                await RunCommand(WireGuard, ["/uninstalltunnelservice", Tunnel], budget.Token);
                while (TunnelServiceExists())
                    await Task.Delay(150, budget.Token);
            }
            if (!hasConfig) return;
            var marker = File.ReadLines(SessionFile).FirstOrDefault(line => line.StartsWith(TapAddressComment, StringComparison.Ordinal));
            if (marker is not null && IPAddress.TryParse(marker[TapAddressComment.Length..], out var address) &&
                address.AddressFamily == AddressFamily.InterNetwork)
                await TryCommand(Netsh, ["interface", "ipv4", "delete", "address", BridgePipe.Adapter, address.ToString()], budget.Token);
        }
        finally
        {
            if (hasConfig) File.Delete(SessionFile);
        }
    }

    public static async Task RunAsync(string siteId, string bearer, Action<Snapshot> update, Func<bool> clientPresent, CancellationToken token)
    {
        if (!File.Exists(Wg) || !File.Exists(WireGuard))
            throw new OpenVpnException("缺少 WireGuard。请运行安装程序修复。", "WireGuard is missing. Run Setup to repair it.");
        var privateKey = (await Checked(Wg, ["genkey"], token)).Trim();
        var publicKey = (await Checked(Wg, ["pubkey"], token, privateKey + "\n")).Trim();
        if (!KeyValid(privateKey) || !KeyValid(publicKey))
            throw new InvalidDataException("Invalid WireGuard keys.");

        var authorized = false;
        var tunnelStarted = false;
        string? configuredAddress = null;
        try
        {
            update(new("preparing", siteId, "正在领取站点连接授权。", MessageEn: "Getting permission to connect to the site."));
            var lease = await Continm.AuthorizeAsync(siteId, bearer, publicKey, renew: false, tapIp: null, token);
            authorized = true;
            var profile = lease.Profile ?? throw new InvalidDataException("Missing connection profile.");
            var (site, address, gatewayAddress) = Validate(siteId, profile);
            var overlap = site is null ? null : SiteStore.Overlap(site);
            if (overlap is not null && site is not null)
            {
                update(new("conflict", siteId, $"本机网卡 {overlap} 与现场 {site.Network} 重叠。请切换本地网络后重试。",
                    MessageEn: $"The local adapter {overlap} overlaps {site.Network}. Switch local networks and try again."));
                return;
            }

            if (site is not null)
                await OpenVpn.EnsureTapAsync(token);
            await RecoverAsync();
            var tapComment = site is null ? "" : TapAddressComment + site.Address;
            // Some cellular paths drop larger WireGuard packets. Keep gateway-only TCP segments smaller.
            var tunnelMtu = site is null ? 1280 : 1420;
            var config = $"""
                {tapComment}
                [Interface]
                PrivateKey = {privateKey}
                Address = {address}/32
                MTU = {tunnelMtu}
                [Peer]
                PublicKey = {profile.HubPublicKey}
                Endpoint = {profile.HubEndpoint}
                AllowedIPs = {profile.HubInnerIp}/32, {gatewayAddress}/32
                PersistentKeepalive = {profile.Keepalive}
                """;
            DirectoryInfo folder = new(Path.GetDirectoryName(SessionFile)!);
            if (!folder.Exists)
            {
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                foreach (var identity in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                    acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(identity, null),
                        FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                folder.Create(acl);
            }
            await File.WriteAllTextAsync(SessionFile, config, token);
            tunnelStarted = true;
            await Checked(WireGuard, ["/installtunnelservice", SessionFile], token);
            update(new("connecting", siteId, "正在连接中心。", MessageEn: "Connecting to the relay."));

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(27));
            try
            {
                while (!NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.Name == Tunnel &&
                    adapter.GetIPProperties().UnicastAddresses.Any(ip => ip.Address.ToString() == address)))
                    await Task.Delay(200, startup.Token);

                while (!await HasHandshake(startup.Token))
                {
                    await RunCommand(Ping, ["-n", "1", "-w", "450", profile.HubInnerIp], startup.Token);
                    await Task.Delay(300, startup.Token);
                }

                if (site is null)
                {
                    update(new("connected", siteId, "已建立三层连接，可以访问网关。",
                        ConnectedAt: DateTimeOffset.Now,
                        MessageEn: "The WireGuard connection is ready for gateway access.",
                        TunnelAddress: address, GatewayAddress: gatewayAddress));
                    await WatchAsync(siteId, bearer, publicKey, null, lease.Expires, null, clientPresent, token);
                    return;
                }

                using var job = new ProcessJob();
                using var vxlan = Start(Path.Combine(AppContext.BaseDirectory, "lanbridge-vxlan.exe"),
                    ["--tap", BridgePipe.Adapter, "--vni", profile.SiteId.ToString(CultureInfo.InvariantCulture),
                     "--local", address, "--remote", profile.HubInnerIp, "--stats=false"]);
                try { job.Add(vxlan); }
                catch { if (!vxlan.HasExited) vxlan.Kill(); throw; }
                var output = vxlan.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                var log = vxlan.StandardError.BaseStream.CopyToAsync(Stream.Null);

                while (SiteStore.Tap()?.OperationalStatus != OperationalStatus.Up)
                {
                    if (vxlan.HasExited) throw new IOException("VXLAN process exited.");
                    await Task.Delay(300, startup.Token);
                }

                update(new("addressing", siteId, "正在配置现场网段地址。", MessageEn: "Configuring the site network address."));
                await Checked(Netsh, ["interface", "ipv4", "set", "subinterface", BridgePipe.Adapter, $"mtu={TapMtu}", "store=active"], startup.Token);
                configuredAddress = site.Address;
                await Checked(Netsh, ["interface", "ipv4", "add", "address", BridgePipe.Adapter, site.Address,
                    Ipv4Network.Parse(site.Network).Mask, "store=active"], startup.Token);
                while (true)
                {
                    var adapterIp = SiteStore.Tap()?.GetIPProperties().UnicastAddresses
                        .FirstOrDefault(ip => ip.Address.ToString() == site.Address);
                    if (adapterIp?.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred) break;
                    if (adapterIp?.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Duplicate)
                        throw new OpenVpnException("现场地址冲突。请联系管理员检查站点的地址分配。", "This address is already in use. Ask your administrator to check site address allocation.");
                    await Task.Delay(200, startup.Token);
                }

                var connectedAt = DateTimeOffset.Now;
                update(new("connected", siteId, "可以打开工程软件搜索和访问设备。", site.Address, connectedAt,
                    MessageEn: "Open your engineering software to find and access devices.",
                    TunnelAddress: address, GatewayAddress: gatewayAddress));
                await WatchAsync(siteId, bearer, publicKey, profile.TapIp, lease.Expires, vxlan, clientPresent, token);
                await Task.WhenAll(output, log);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new OpenVpnException("接入现场超时。请检查中心与网关状态后重试。", "Joining the site timed out. Check the relay and gateway, then try again.");
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            if (configuredAddress is not null)
                await TryCommand(Netsh, ["interface", "ipv4", "delete", "address", BridgePipe.Adapter, configuredAddress], cleanup.Token);
            if (tunnelStarted)
                await TryCommand(WireGuard, ["/uninstalltunnelservice", Tunnel], cleanup.Token);
            try
            {
                if (File.Exists(SessionFile)) File.Delete(SessionFile);
            }
            finally
            {
                if (authorized)
                {
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await Continm.ReleaseAsync(siteId, bearer, publicKey, release.Token); }
                    catch (Exception ex) when (ex is HttpRequestException or FieldRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
                }
            }
        }
    }

    private static async Task WatchAsync(string siteId, string bearer, string publicKey, string? tapIp, long expires,
        Process? vxlan, Func<bool> clientPresent, CancellationToken token)
    {
        var renewAt = DateTimeOffset.UtcNow.AddSeconds(45);
        while (true)
        {
            await Task.Delay(1500, token);
            if (!clientPresent()) throw new OpenVpnException("应用已退出，现场连接已断开。", "The app closed and the site was disconnected.");
            if (vxlan is { HasExited: true }) throw new IOException("VXLAN process exited.");
            var now = DateTimeOffset.UtcNow;
            if (now.ToUnixTimeSeconds() >= expires)
                throw new OpenVpnException("站点授权已过期。请重新连接。", "Site permission expired. Reconnect to the site.");
            if (now < renewAt) continue;
            try
            {
                if (!await HasHandshake(token))
                    throw new OpenVpnException("中心连接已中断。请检查网络后重新连接。", "The relay stopped responding. Check your network and reconnect.");
                var refreshed = await Continm.AuthorizeAsync(siteId, bearer, publicKey, renew: true, tapIp, token);
                expires = refreshed.Expires;
                renewAt = now.AddSeconds(45);
            }
            catch (FieldRequestException ex) when ((int)ex.Status >= 500)
            { renewAt = now.AddSeconds(8); }
            catch (HttpRequestException)
            { renewAt = now.AddSeconds(8); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { renewAt = now.AddSeconds(8); }
        }
    }

    private static (Site? Site, string TunnelAddress, string GatewayAddress) Validate(string id, FieldProfile p)
    {
        static bool Private(uint address) => (address >> 24) == 10 || (address >> 20) == 0xac1 || (address >> 16) == 0xc0a8;
        var local = p.Address.Split('/')[0];
        var localNumber = Ipv4Network.Number(local);
        // The hub assigns one /24 per site, with the gateway at .2 and desktop peers from .3.
        var tunnelSubnet = Ipv4Network.Number("100.64.0.0") + ((uint)p.SiteId << 8);
        if (p.SiteId is < 1 or > 16382 ||
            p.Address != local + "/24" || localNumber < tunnelSubnet + 3 || localNumber > tunnelSubnet + 254 ||
            p.HubInnerIp != "100.64.0.1" || p.Keepalive is < 5 or > 120 || !KeyValid(p.HubPublicKey) ||
            !IPEndPoint.TryParse(p.HubEndpoint, out var endpoint) || endpoint.AddressFamily != AddressFamily.InterNetwork ||
            endpoint.Port == 0 || endpoint.ToString() != p.HubEndpoint)
            throw new InvalidDataException("Invalid site profile.");
        Span<byte> networkBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(networkBytes, tunnelSubnet + 2);
        var gatewayAddress = new IPAddress(networkBytes).ToString();
        if (p.TapIp is null)
            return (null, local, gatewayAddress);

        var tapAddress = p.TapIp.Split('/')[0];
        var tap = Ipv4Network.Parse(p.TapIp);
        if (!Private(tap.Start) || !Private(tap.End) || !tap.ContainsHost(tapAddress))
            throw new InvalidDataException("Invalid site LAN profile.");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(networkBytes, tap.Start);
        var network = $"{new IPAddress(networkBytes)}/{tap.Prefix}";
        return (new Site(id, id, "", network, tapAddress, null, 0), local, gatewayAddress);
    }

    private static bool KeyValid(string key) => key.Length == 44 && Convert.TryFromBase64String(key, new byte[32], out var size) && size == 32;

    private static async Task<bool> HasHandshake(CancellationToken token)
    {
        var result = await RunCommand(Wg, ["show", Tunnel, "latest-handshakes"], token);
        var value = result.Output.Split('\t').Last().Trim();
        return result.Exit == 0 && long.TryParse(value, out var timestamp) && timestamp > 0 &&
             DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp < 165;
    }

    private static bool TunnelServiceExists()
    {
        using var service = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WireGuardTunnel$" + Tunnel);
        return service is not null;
    }

    private static Process Start(string exe, string[] args, bool input = false)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("Could not start the network component.");
    }

    private static async Task<(int Exit, string Output)> RunCommand(string exe, string[] args, CancellationToken token, string? input = null)
    {
        using var process = Start(exe, args, input is not null);
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(token);
            await errors;
            return (process.ExitCode, await output);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
    }

    private static async Task<string> Checked(string exe, string[] args, CancellationToken token, string? input = null)
    {
        var result = await RunCommand(exe, args, token, input);
        if (result.Exit != 0) throw new IOException("The Windows networking operation failed.");
        return result.Output;
    }

    private static async Task TryCommand(string exe, string[] args, CancellationToken token)
    {
        try { await RunCommand(exe, args, token); }
        catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException) { }
    }
}
