using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LanBridge.Protocol;
using Microsoft.Win32.SafeHandles;

namespace LanBridge.Service;

internal sealed class OpenVpnException(string message, string english) : Exception(message)
{
    public string English { get; } = english;
}

internal static class OpenVpn
{
    private static readonly string Binaries = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN", "bin");
    private static readonly string TapDirectory = Path.Combine(AppContext.BaseDirectory, "tap");

    public static async Task EnsureTapAsync(CancellationToken token)
    {
        if (SiteStore.Tap() is not null)
            return;
        var tapctl = Path.Combine(TapDirectory, "tapctl.exe");
        var driver = Path.Combine(TapDirectory, "OemVista.inf");
        if (!File.Exists(tapctl) || !File.Exists(driver))
            throw new OpenVpnException("现场互联的 TAP 驱动文件缺失。请修复安装后重试。",
                "The LanBridge TAP driver files are missing. Repair the installation and try again.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // Stage the driver without replacing it on existing OpenVPN adapters.
            var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            var staged = await RunTapSetupAsync(pnputil, ["/add-driver", driver], budget.Token);
            if (staged == 3010)
                throw new OpenVpnException("请重启电脑以完成 TAP 驱动安装，再连接现场。",
                    "Restart Windows to finish installing the TAP driver, then reconnect.");
            if (staged != 0)
                throw new OpenVpnException($"TAP 驱动安装失败（{staged}）。请修复安装后重试。",
                    $"Couldn't install the TAP driver ({staged}). Repair the installation and try again.");

            if (await RunTapSetupAsync(tapctl, ["create", "--name", BridgePipe.Adapter, "--hwid", "tap0901"], budget.Token) != 0)
                throw new OpenVpnException("创建虚拟网卡失败。请修复安装后重试。",
                    "Couldn't create the virtual adapter. Repair the installation and try again.");
            while (SiteStore.Tap() is null)
                await Task.Delay(200, budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new OpenVpnException("准备虚拟网卡超时。请重试，或运行安装程序修复。",
                "Preparing the virtual adapter timed out. Try again or run Setup to repair.");
        }
    }

    private static async Task<int> RunTapSetupAsync(string file, string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Start(file, args, TapDirectory, redirect: false);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            throw;
        }
        return process.ExitCode;
    }

    public static async Task RunAsync(Site site, Action<string> update, CancellationToken token)
    {
        var binary = Path.Combine(Binaries, "openvpn.exe");
        var profile = SiteStore.ProfilePath(site);
        if (!File.Exists(binary))
            throw new OpenVpnException("此站点需要 OpenVPN。请安装 OpenVPN Community 客户端后重试。",
                "This site requires OpenVPN. Install the OpenVPN Community client and try again.");
        if (!File.Exists(profile))
            throw new OpenVpnException("该站点的连接配置缺失，请联系管理员。", "This site's connection profile is missing. Contact your administrator.");

        var signal = "LanBridgeStop-" + Guid.NewGuid().ToString("N");
        using var exit = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
        using var job = new ProcessJob();
        var mask = Ipv4Network.Parse(site.Network).Mask;
        using var process = Start(binary,
            ["--config", profile, "--dev", "tap", "--dev-node", BridgePipe.Adapter,
             "--service", signal, "0", "--route-nopull", "--pull-filter", "ignore", "ifconfig",
             "--ifconfig", site.Address, mask, "--ip-win32", "netsh", "--script-security", "1",
             "--connect-retry", "1", "3", "--connect-retry-max", "3", "--server-poll-timeout", "5",
             "--ping", "5", "--ping-restart", "18", "--auth-nocache", "--verb", "3"],
            Path.GetDirectoryName(profile)!);
        try { job.Add(process); }
        catch
        {
            if (!process.HasExited)
                process.Kill();
            throw;
        }
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(28));
        var initialized = false;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(initialized ? token : startup.Token) is { } line)
            {
                if (line.Contains("AUTH_FAILED", StringComparison.Ordinal))
                    throw new OpenVpnException("中心拒绝了站点凭据。请联系管理员更新站点配置。", "The relay rejected the site credentials. Ask your administrator to update the site profile.");
                if (line.Contains("VERIFY ERROR", StringComparison.Ordinal))
                    throw new OpenVpnException("中心证书校验失败。请联系管理员检查站点证书。", "Couldn't verify the relay certificate. Ask your administrator to check the site certificate.");
                if (line.Contains("SIGUSR1[soft", StringComparison.Ordinal))
                    update("reconnecting");
                if (!line.Contains("Initialization Sequence Completed", StringComparison.Ordinal))
                    continue;

                update("addressing");
                var addressAssigned = false;
                for (var attempt = 0; attempt < 25; attempt++)
                {
                    var adapter = SiteStore.Tap();
                    if (adapter?.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                        adapter.GetIPProperties().UnicastAddresses.Any(address => address.Address.ToString() == site.Address &&
                            address.DuplicateAddressDetectionState == System.Net.NetworkInformation.DuplicateAddressDetectionState.Preferred))
                    {
                        initialized = true;
                        addressAssigned = true;
                        update("connected");
                        break;
                    }
                    await Task.Delay(200, token);
                }
                if (!addressAssigned)
                    throw new OpenVpnException("隧道已建立，但虚拟网卡未获得现场地址。请联系管理员。", "The tunnel started, but the adapter has no usable site address. Contact your administrator.");
            }
            if (!initialized && !token.IsCancellationRequested)
                throw new OpenVpnException("未能连接中心节点。请检查网络和现场配置。", "Couldn't connect to the relay. Check the network and site configuration.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new OpenVpnException("连接中心节点超时。请检查网络后重试。", "The relay connection timed out. Check your network and try again.");
        }
        finally
        {
            exit.Set();
            if (!process.HasExited)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await process.WaitForExitAsync(stop.Token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                        process.Kill();
                    await process.WaitForExitAsync();
                }
            }
            await stderr;
        }
    }

    private static Process Start(string file, string[] args, string directory, bool redirect = true)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            WorkingDirectory = directory
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException();
    }
}

internal sealed class ProcessJob : IDisposable
{
    private readonly SafeFileHandle handle = CreateJobObject(IntPtr.Zero, null);

    public ProcessJob()
    {
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } };
        if (!SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
        {
            var code = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(code);
        }
    }

    public void Add(Process process)
    {
        if (!AssignProcessToJobObject(handle, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits info, int length);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}



