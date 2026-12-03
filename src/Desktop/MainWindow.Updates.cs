using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LanBridge.Desktop;

public sealed partial class MainWindow
{
    private async void CheckForUpdatesClicked(object sender, RoutedEventArgs args)
    {
        HelpButton.IsEnabled = false;
        string? installer = null;
        try
        {
            using var checkTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var release = await AppUpdates.CheckAsync(AppUpdates.InstalledVersion, checkTimeout.Token);
            if (exiting)
                return;

            if (release is null)
            {
                await Dialog(L("检查更新", "Check for updates"),
                    L($"当前版本 {AppUpdates.InstalledVersion} 已是最新版本。",
                        $"Version {AppUpdates.InstalledVersion} is up to date."));
                return;
            }

            string message = L($"发现 {release.Version}，当前版本为 {AppUpdates.InstalledVersion}。",
                $"Version {release.Version} is available. You are using {AppUpdates.InstalledVersion}.");
            if (release.Preview)
                message += L("\n\n这是预览版。", "\n\nThis is a preview release.");
            if (await Dialog(L("有可用更新", "Update available"), message,
                    L("下载更新", "Download update")) != ContentDialogResult.Primary)
                return;

            installer = await DownloadUpdateAsync(release);
            if (installer is null || exiting)
                return;

            string confirmation = Running
                ? L("安装将关闭现场互联并断开当前站点连接。", "Installation will close LanBridge and disconnect the current site.")
                : L("安装将关闭现场互联。", "Installation will close LanBridge.");
            if (await Dialog(L("安装更新", "Install update"), confirmation,
                    L("打开安装程序", "Open installer")) != ContentDialogResult.Primary)
                return;

            if (Running)
            {
                await Call("disconnect");
                if (Running || snapshot.Phase == "unavailable" || error is not null)
                {
                    await Dialog(L("无法开始安装", "Couldn't start installation"),
                        L("请先断开当前站点，然后重试。", "Disconnect the current site and try again."));
                    return;
                }
            }

            using var setup = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = "/norestart" });
            if (setup is null)
                throw new InvalidOperationException("Couldn't start the installer.");
            installer = null;
            exiting = true;
            Close();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or
            System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            if (!exiting)
            {
                var message = ex is InvalidDataException
                    ? L("安装包校验失败，请稍后重新下载。", "The installer could not be verified. Try downloading it again later.")
                    : L("未能完成更新。请检查网络或重试。", "The update couldn't be completed. Check your network or try again.");
                await Dialog(L("更新未完成", "Update incomplete"), message);
            }
        }
        finally
        {
            if (installer is not null)
                AppUpdates.Discard(installer);
            if (!exiting)
                HelpButton.IsEnabled = true;
        }
    }

    private async Task<string?> DownloadUpdateAsync(AppUpdates.Release release)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var progress = new ContentDialog
        {
            Title = L("正在下载并校验更新", "Downloading and verifying update"),
            Content = new ProgressBar { IsIndeterminate = true, MinWidth = 240 },
            CloseButtonText = L("取消", "Cancel"),
            XamlRoot = Root.XamlRoot
        };
        bool completed = false;
        bool cancelled = false;
        progress.Closing += (_, _) =>
        {
            if (!completed)
            {
                cancelled = true;
                cancellation.Cancel();
            }
        };

        var presentation = progress.ShowAsync();
        try
        {
            var installer = await AppUpdates.DownloadAsync(release, cancellation.Token);
            if (!cancelled)
                return installer;
            AppUpdates.Discard(installer);
            return null;
        }
        catch (OperationCanceledException) when (cancelled)
        {
            return null;
        }
        finally
        {
            completed = true;
            if (!cancelled)
                progress.Hide();
            await presentation;
        }
    }
}
