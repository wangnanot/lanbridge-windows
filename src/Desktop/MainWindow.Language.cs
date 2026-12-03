using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using LanBridge.Protocol;

namespace LanBridge.Desktop;

public sealed partial class MainWindow
{
    private static readonly string LanguageFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LanBridge", "language.txt");
    private string languageChoice = LoadLanguage();
    private string? errorEn;

    private bool English => languageChoice == "en" ||
        (languageChoice == "system" && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh");

    private string L(string chinese, string english) => English ? english : chinese;
    private string? Localized(string? chinese, string? english) => English ? english ?? chinese : chinese;
    private string SiteName(Site site) => Localized(site.Name, site.NameEn)!;
    private string SiteLocation(Site site) => Localized(site.Location, site.LocationEn)!;
    private string[]? SelectedEvents => English ? snapshot.EventsEn ?? snapshot.Events : snapshot.Events;

    private static string LoadLanguage()
    {
        try
        {
            var value = File.ReadAllText(LanguageFile).Trim();
            return value is "zh" or "en" ? value : "system";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "system";
        }
    }

    private void ApplyLanguage()
    {
        Root.Language = L("zh-CN", "en-US");
        Title = L("现场互联", "LanBridge");
        AppTitleLabel.Text = Title;
        SitesLabel.Text = L("我的站点", "My sites");
        SearchBox.PlaceholderText = L("搜索站点", "Search sites");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        AutomationProperties.SetName(SiteList, L("站点列表", "Site list"));
        AutomationProperties.SetName(RouteMap, L("连接路径", "Connection path"));
        AutomationProperties.SetName(LanguageButton, L("语言", "Language"));
        ToolTipService.SetToolTip(LanguageButton, L("语言", "Language"));
        AutomationProperties.SetName(HelpButton, L("帮助", "Help"));
        ToolTipService.SetToolTip(HelpButton, L("帮助", "Help"));
        OpenContinmItem.Text = L("打开 Continm", "Open Continm");
        CheckForUpdatesItem.Text = L("检查更新", "Check for updates");
        SystemLanguageItem.Text = L("跟随系统", "Use system language");
        SystemLanguageItem.IsChecked = languageChoice == "system";
        ChineseLanguageItem.IsChecked = languageChoice == "zh";
        EnglishLanguageItem.IsChecked = languageChoice == "en";

        EmailInput.Header = L("Continm 邮箱", "Continm email");
        PasswordInput.Header = L("密码", "Password");
        AutomationProperties.SetName(EmailInput, (string)EmailInput.Header);
        AutomationProperties.SetName(PasswordInput, (string)PasswordInput.Header);
        SetupTitle.Text = L("站点访问权限", "Site access");
        SetupDescription.Text = L("管理员授权后，站点会自动显示在这里。", "Sites appear here automatically after your administrator grants access.");
        SetupHelp.Content = L("打开 Continm", "Open Continm");
        Problem.Title = L("操作提示", "Connection notice");
        LocalStepLabel.Text = L("本机", "This PC");
        HubStepLabel.Text = L("中心", "Relay");
        FieldStepLabel.Text = L("现场", "Site");
        DetailsLabel.Text = L("连接详情", "Connection details");
        SiteNetworkLabel.Text = L("现场网段", "Site network");
        AdapterNameLabel.Text = L("虚拟网卡", "Virtual adapter");
        LocalAdapterIpLabel.Text = L("本机虚拟网卡 IP", "Local virtual adapter IP");
        TunnelAddressTitle.Text = L("本机三层 IP", "Local WireGuard IP");
        GatewayAddressTitle.Text = L("网关三层 IP", "Gateway WireGuard IP");
        GatewayWebButton.Content = L("打开网关 Web", "Open gateway web");
        ProbeTitle.Text = L("设备连通性", "Device connectivity");
        ProbeButton.Content = L("测目标设备", "Test device");
        Diagnostics.Header = L("连接诊断", "Connection diagnostics");
        AutomationProperties.SetName(Diagnostics, (string)Diagnostics.Header);
        AutomationProperties.SetName(EventsLabel, L("连接记录", "Connection log"));
        ExportButton.Content = L("导出诊断", "Export diagnostics");
        RenderDiagnosticsExport();
    }

    private void LanguageClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not RadioMenuFlyoutItem { Tag: string selected } || selected == languageChoice)
            return;
        languageChoice = selected;
        error = null;
        errorEn = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LanguageFile)!);
            File.WriteAllText(LanguageFile, selected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "无法保存语言偏好。本次切换仍然有效。";
            errorEn = "Couldn't save the language preference. The change applies for this session.";
        }
        ApplyLanguage();
        FillList();
        Render();
    }
}

