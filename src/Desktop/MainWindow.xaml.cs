using System.Text;
using System.Runtime.InteropServices;
using LanBridge.Protocol;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Microsoft.Windows.Storage.Pickers;
using WinRT.Interop;

namespace LanBridge.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Tray tray;
    private readonly IntPtr handle;
    private Site[] sites = [];
    private string? selectedId;
    private Snapshot snapshot = new("starting", null, "正在读取本机服务。", MessageEn: "Connecting to the local service.");
    private readonly SemaphoreSlim requestGate = new(1);
    private bool renderingList;
    private bool exiting;
    private string? account;
    private string? savedDiagnosticsPath;
    private bool diagnosticsSaveFailed;
    private string? error;

    public MainWindow(ElementTheme theme)
    {
        InitializeComponent();
        ApplyLanguage();
        Root.RequestedTheme = theme;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        Root.ActualThemeChanged += (_, _) => UpdateTitleBar();
        UpdateTitleBar();
        var searchShortcut = new Microsoft.UI.Xaml.Input.KeyboardAccelerator()
        {
            Key = Windows.System.VirtualKey.F,
            Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        searchShortcut.Invoked += (_, args) =>
        {
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.SelectAll();
            args.Handled = true;
        };
        Root.KeyboardAccelerators.Add(searchShortcut);
        handle = WindowNative.GetWindowHandle(this);
        FitInitialWindow();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "LanBridge.ico"));
        tray = new Tray(handle, ShowWindow, async () => await Call("disconnect"), Quit, L);
        AppWindow.Closing += (_, args) =>
        {
            if (exiting || !tray.Available)
                return;
            args.Cancel = true;
            AppWindow.Hide();
        };
        Closed += (_, _) =>
        {
            poll.Stop();
            tray.Dispose();
        };
        Root.SizeChanged += (_, args) =>
        {
            SidebarColumn.Width = new GridLength(args.NewSize.Width < 850 ? 193 : 240);
            Workspace.Padding = args.NewSize.Width < 880 ? new Thickness(17, 13, 14, 18) : new Thickness(25, 14, 20, 20);
        };
        Root.Loaded += async (_, _) =>
        {
            Render();
            poll.Start();
            await Call("status");
            await RestoreAccount();
            if (Selected is not null)
                SiteList.Focus(FocusState.Programmatic);
            else if (signedIn is null)
                EmailInput.Focus(FocusState.Programmatic);
        };
        poll.Tick += async (_, _) =>
        {
            await Call("status");
            await SyncSitesAsync();
        };
    }

    private async Task Call(string operation, string? id = null)
    {
        if (exiting)
            return;
        if (operation == "status")
        {
            if (!await requestGate.WaitAsync(0))
                return;
        }
        else
        {
            await requestGate.WaitAsync();
        }
        if (operation != "status")
        {
            ConnectButton.IsEnabled = false;
            ProbeButton.IsEnabled = false;
            if (operation == "probe")
                ProbeLabel.Text = L("正在测目标设备…", "Testing the device…");
        }
        try
        {
            var reply = await BridgePipe.CallAsync(new(operation, id, operation == "field-connect" ? signedIn?.Token : null));
            snapshot = reply.Current;
            account = reply.Account;
            if (signedIn is null && !authenticating) SetSites(reply.Sites);
            if (operation != "status" || reply.Error is not null)
            {
                error = reply.Error;
                errorEn = reply.ErrorEn;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException)
        {
            snapshot = new("unavailable", null, "无法联系本机服务。请从开始菜单重新打开，或运行安装程序修复。",
                MessageEn: "Can't reach the local service. Reopen LanBridge or run Setup to repair it.");
        }
        finally
        {
            requestGate.Release();
            if (!exiting)
                Render();
        }
    }

    private Site? Selected => sites.FirstOrDefault(site => site.Id == selectedId);
    private bool Running => snapshot.Phase is "preparing" or "connecting" or "addressing" or "connected";

    private void Render()
    {
        var selected = Selected;
        var atSelectedSite = selected is not null && selected.Id == snapshot.SiteId;
        var active = atSelectedSite && Running;
        var phase = atSelectedSite || snapshot.SiteId is null ? snapshot.Phase : "idle";
        var showLogin = selected is null && signedIn is null;
        var showSetup = selected is null && signedIn is not null && firstSiteSync;
        LoginCard.Visibility = showLogin ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.IsEnabled = sites.Length > 0;
        LoginButton.IsEnabled = !authenticating;
        LoginButton.Content = authenticating ? L("正在登录…", "Signing in…") : L("登录", "Sign in");
        LoginProgress.IsActive = authenticating;
        LoginProgress.Visibility = authenticating ? Visibility.Visible : Visibility.Collapsed;
        EmailInput.IsEnabled = PasswordInput.IsEnabled = !authenticating;
        EmptySetup.Visibility = showSetup ? Visibility.Visible : Visibility.Collapsed;
        ConnectionCard.Visibility = selected is not null || phase is "unavailable" or "configuration" ? Visibility.Visible : Visibility.Collapsed;
        DeviceCard.Visibility = selected?.Target is null ? Visibility.Collapsed : Visibility.Visible;
        AddressFields.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        Diagnostics.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        StationName.Text = selected is not null ? SiteName(selected)
            : showLogin ? L("登录 Continm", "Sign in to Continm")
            : showSetup ? L("还没有授权站点", "No sites assigned") : L("正在同步站点", "Syncing sites");
        StationLocation.Text = selected?.Online is bool online
            ? (online ? L("网关在线", "Gateway online") : L("网关离线", "Gateway offline"))
            : selected is not null ? SiteLocation(selected)
            : showLogin ? L("使用 Continm 账号查看和连接已授权的站点。", "Use your Continm account to view and connect to your sites.")
            : showSetup ? L("请让站点管理员在 Continm 中授权你的邮箱。", "Ask your site administrator to grant access to your Continm email.")
            : L("正在获取你的站点访问权限。", "Checking which sites you can access.");
        AccountLabel.Text = signedIn?.User.Email ?? L("登录 Continm", "Sign in to Continm");
        var accountAction = signedIn is null ? L("登录 Continm", "Sign in to Continm") : L("账号与退出登录", "Account and sign out");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AccountButton, accountAction);
        ToolTipService.SetToolTip(AccountButton, signedIn?.User.Email ?? accountAction);
        NetworkLabel.Text = selected?.Network ?? "—";
        AddressLabel.Text = atSelectedSite ? snapshot.Address ?? "—" : "—";
        var showTunnel = atSelectedSite && snapshot.Phase == "connected" &&
            snapshot.TunnelAddress is not null && snapshot.GatewayAddress is not null;
        var gatewayOnlySite = selected?.Online is not null && string.IsNullOrWhiteSpace(selected.Network);
        var gatewayOnlyConnection = showTunnel && snapshot.Address is null;
        var showLan = showTunnel ? !gatewayOnlyConnection : !gatewayOnlySite;
        LanFields.Visibility = showLan ? Visibility.Visible : Visibility.Collapsed;
        TunnelFields.Visibility = showTunnel ? Visibility.Visible : Visibility.Collapsed;
        TunnelAddressLabel.Text = showTunnel ? snapshot.TunnelAddress : "";
        GatewayAddressLabel.Text = showTunnel ? snapshot.GatewayAddress : "";
        GatewayWebButton.Visibility = GatewayWebUri is null ? Visibility.Collapsed : Visibility.Visible;
        ConnectionTitle.Text = phase switch
        {
            "starting" => L("正在启动", "Starting"),
            "configuration" => L("站点配置异常", "Site configuration error"),
            "unavailable" => L("本机服务不可用", "Local service unavailable"),
            "busy" => L("连接正在使用", "Connection in use"),
            "preparing" => L("正在准备虚拟网卡", "Preparing the adapter"),
            "connecting" => L("正在连接中心", "Connecting to the relay"),
            "addressing" => L("正在接入现场网段", "Joining the site network"),
            "connected" when gatewayOnlyConnection => L("已连接网关", "Connected to the gateway"),
            "connected" => L("已接入现场网段", "Connected to the site"),
            "conflict" => L("本机网段冲突", "Local network conflict"),
            "failed" => L("连接失败", "Connection failed"),
            _ => L("未连接", "Disconnected")
        };
        var completedSteps = phase switch
        {
            "connecting" => 1,
            "addressing" => 2,
            "connected" => 3,
            _ => 0
        };
        var stepReady = (Style)Root.Resources["StepReady"];
        var stepPending = (Style)Root.Resources["StepPending"];
        RouteMap.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        LocalStep.Style = completedSteps >= 1 ? stepReady : stepPending;
        HubStep.Style = completedSteps >= 2 ? stepReady : stepPending;
        FieldStep.Style = completedSteps >= 3 ? stepReady : stepPending;
        StateDot.Style = (Style)Root.Resources[phase switch
        {
            "connected" => "OnlineState",
            "failed" or "conflict" or "unavailable" or "configuration" => "WarningState",
            _ => "NeutralState"
        }];
        var otherSite = Running && !atSelectedSite;
        var currentSite = sites.FirstOrDefault(site => site.Id == snapshot.SiteId);
        var otherName = currentSite is null ? L("其他站点", "another site") : SiteName(currentSite);
        ConnectionDetail.Text = otherSite
            ? L($"当前连接 {otherName}。切换前会请你确认。",
                $"Connected to {otherName}. You'll be asked to confirm before switching.")
            : atSelectedSite || snapshot.SiteId is null ? Localized(snapshot.Message, snapshot.MessageEn) : L("选择「连接现场」开始。", "Select Connect to get started.");
        ConnectingProgress.Visibility = phase is "preparing" or "connecting" or "addressing" ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Content = active ? (phase == "connected" ? L("断开现场", "Disconnect") : L("取消连接", "Cancel connection")) : otherSite ? L("切换至此站点", "Switch to this site") : phase is "failed" or "conflict" ? L("重新连接", "Reconnect") : L("连接现场", "Connect");
        ConnectButton.Style = (Style)Root.Resources[active ? "SecondaryAction" : "PrimaryAction"];
        ConnectButton.IsEnabled = selected is not null && phase is not ("unavailable" or "configuration" or "busy");
        if (gatewayOnlySite && selected?.Online == true && !Running && phase == "idle")
            ConnectionDetail.Text = L("这个站点提供三层连接，可用于远程管理网关。", "Connect over WireGuard to manage this gateway.");
        if (selected?.Online == false && !active)
            ConnectionDetail.Text = L("现场网关离线。可以等它恢复在线后重试。", "The site gateway is offline. Try again after it reconnects.");
        ProbeButton.IsEnabled = atSelectedSite && phase == "connected" && selected?.Target is not null;
        DeviceLabel.Text = selected?.Target is not null
            ? L($"目标端口  {selected.Target}:{selected.Port}", $"Device port  {selected.Target}:{selected.Port}")
            : selected is null ? L("选择站点后显示目标设备。", "Select a site to view its diagnostic device.") : L("管理员可以为该站点配置一个诊断目标。", "Your administrator can assign a test device to this site.");
        ProbeLabel.Text = (atSelectedSite ? Localized(snapshot.Probe, snapshot.ProbeEn) : null) ??
            (phase == "connected" ? L("打开工程软件扫描设备。若需要指定网络接口，请选择 LanBridge-TAP。", "Open your engineering software to find devices. Select LanBridge-TAP if it asks for an adapter.") : L("接入现场后可以检测目标端口。", "Connect to the site to check the device port."));
        EventsLabel.Text = SelectedEvents is { Length: > 0 } entries ? string.Join(Environment.NewLine, entries) : L("暂无连接记录。", "No connection activity yet.");
        EmptyList.Text = sites.Length == 0 ? phase switch
        {
            "unavailable" => L("本机服务未就绪。", "The local service is unavailable."),
            "starting" => L("正在读取站点…", "Loading sites…"),
            _ when signedIn is null => L("登录后查看站点。", "Sign in to see sites."),
            _ when !firstSiteSync => L("正在同步站点…", "Syncing sites…"),
            _ => L("当前账号还没有授权站点。", "No sites have been assigned to this account.")
        } : L("没有匹配的站点。", "No matching sites.");
        EmptyList.Visibility = SiteList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var displayedError = Localized(authError, authErrorEn) ?? Localized(error, errorEn);
        if (Problem.Message != (displayedError ?? ""))
        {
            Problem.Message = displayedError ?? "";
            Problem.IsOpen = displayedError is not null;
        }
        tray.Update(Running ? otherName : null, snapshot.Phase == "connected");
    }

    private void FillList()
    {
        renderingList = true;
        SiteList.Items.Clear();
        var query = SearchBox.Text.Trim();
        foreach (var site in sites.Where(site => $"{site.Name} {site.NameEn} {site.Location} {site.LocationEn} {site.Network}".Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            var labels = new StackPanel { Spacing = 4 };
            labels.Children.Add(new TextBlock { Text = SiteName(site), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis });
            labels.Children.Add(new TextBlock { Text = site.Online is bool online
                ? (online ? L("网关在线", "Online") : L("网关离线", "Offline")) : site.Network,
                Style = (Style)Root.Resources["SiteSubtitle"] });
            var content = new Grid { ColumnSpacing = 8 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(new FontIcon
            {
                Glyph = "\uE968", Style = (Style)Root.Resources["SiteIcon"],
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            });
            Grid.SetColumn(labels, 1);
            content.Children.Add(labels);
            var row = new ListViewItem { Content = content, Tag = site.Id };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, SiteName(site));
            SiteList.Items.Add(row);
            if (site.Id == selectedId)
                SiteList.SelectedItem = row;
        }
        renderingList = false;
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        if (SiteList is null || tray is null)
            return;
        FillList();
        Render();
    }

    private void SiteSelected(object sender, SelectionChangedEventArgs args)
    {
        if (renderingList || SiteList.SelectedItem is not ListViewItem { Tag: string id })
            return;
        selectedId = id;
        error = null;
        errorEn = null;
        Render();
    }

    private async void ConnectClicked(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } site)
            return;
        if (Running)
        {
            if (snapshot.SiteId == site.Id)
            {
                await Call("disconnect");
                return;
            }
            var result = await Dialog(L("切换现场连接", "Switch site connection"), L($"切换到「{SiteName(site)}」前会断开当前连接。正在使用的工程软件可能需要重新连接。",
                $"Switching to {SiteName(site)} will disconnect your current site. Your engineering software may need to reconnect."), L("切换现场", "Switch site"));
            if (result != ContentDialogResult.Primary)
                return;
        }
        await Call(site.Online is null ? "connect" : "field-connect", site.Id);
    }

    // gw-agent is the site with a verified gateway management endpoint.
    private Uri? GatewayWebUri => Selected?.Id == "gw-agent" &&
        snapshot is { SiteId: "gw-agent", Phase: "connected", GatewayAddress: { } gateway } &&
        System.Net.IPAddress.TryParse(gateway, out var address) &&
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? new UriBuilder(Uri.UriSchemeHttp, address.ToString(), 8080).Uri : null;

    private async void GatewayWebClicked(object sender, RoutedEventArgs args)
    {
        if (GatewayWebUri is not { } uri)
            return;
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(uri))
                return;
        }
        catch (COMException) { }
        error = "无法打开浏览器。";
        errorEn = "Couldn't open your web browser.";
        Render();
    }

    private async void ProbeClicked(object sender, RoutedEventArgs args) => await Call("probe");

    private async void ShowConfiguration(object sender, RoutedEventArgs args) =>
        await Windows.System.Launcher.LaunchUriAsync(Continm.BaseAddress);

    private async Task<ContentDialogResult> Dialog(string title, string content, string? action = null)
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = action is null ? L("关闭", "Close") : L("取消", "Cancel"), PrimaryButtonText = action ?? "",
            DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot
        };
        return await dialog.ShowAsync();
    }

    private async void ExportClicked(object sender, RoutedEventArgs args)
    {
        ExportButton.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                CommitButtonText = L("保存诊断", "Save diagnostics"),
                DefaultFileExtension = ".txt",
                SuggestedFileName = $"{L("现场互联诊断", "LanBridge-diagnostics")}-{DateTime.Now:yyyyMMdd-HHmmss}"
            };
            picker.FileTypeChoices.Add(L("文本文件", "Text file"), [".txt"]);
            var output = new StringBuilder().AppendLine($"{Title} {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}")
                .AppendLine(DateTimeOffset.Now.ToString("O"))
                .AppendLine(Selected is { } site ? SiteName(site) : null).AppendLine(Selected?.Network);
            if (Selected is { } selected && snapshot.SiteId == selected.Id)
            {
                if (snapshot.Address is { } localIp)
                    output.AppendLine($"{LocalAdapterIpLabel.Text}  {localIp}");
                if (snapshot.TunnelAddress is { } tunnelIp)
                    output.AppendLine($"{TunnelAddressTitle.Text}  {tunnelIp}");
                if (snapshot.GatewayAddress is { } gatewayIp)
                    output.AppendLine($"{GatewayAddressTitle.Text}  {gatewayIp}");
            }
            output.AppendLine(Localized(snapshot.Message, snapshot.MessageEn)).AppendLine(Localized(snapshot.Probe, snapshot.ProbeEn));
            foreach (var entry in SelectedEvents ?? [])
                output.AppendLine(entry);

            if (await picker.PickSaveFileAsync() is { } file)
            {
                await File.WriteAllTextAsync(file.Path, output.ToString());
                savedDiagnosticsPath = file.Path;
                diagnosticsSaveFailed = false;
                RenderDiagnosticsExport();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            diagnosticsSaveFailed = true;
            RenderDiagnosticsExport();
        }
        finally
        {
            ExportButton.IsEnabled = true;
        }
    }

    private void RenderDiagnosticsExport()
    {
        ExportFeedback.Text = diagnosticsSaveFailed
            ? L("诊断文件未能保存。请换一个可写的目录重试。", "Diagnostics could not be saved. Choose a writable folder and try again.")
            : savedDiagnosticsPath is { } path
                ? L($"已保存到 {path}", $"Saved to {path}")
                : "";
        ExportFeedback.Visibility = ExportFeedback.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateTitleBar()
    {
        var dark = Root.ActualTheme == ElementTheme.Dark;
        AppWindow.TitleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = dark ? Colors.LightGray : Colors.DimGray;
    }

    private void FitInitialWindow()
    {
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = Math.Max(1, GetDpiForWindow(handle) / 96.0);
        var width = Math.Min(work.Width - 32, (int)Math.Round(1070 * scale));
        var height = Math.Min(work.Height - 32, (int)Math.Round(660 * scale));
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    private void ShowWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        Activate();
    }

    private async void Quit()
    {
        ShowWindow();
        if (Running && await Dialog(L("退出现场互联", "Quit LanBridge"), L("退出前会断开当前连接。", "Your current site will disconnect when you quit."), L("断开并退出", "Disconnect and quit")) != ContentDialogResult.Primary)
            return;
        if (Running)
        {
            await Call("disconnect");
            if (Running)
                return;
        }
        exiting = true;
        Close();
    }
}






