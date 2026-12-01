using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using LanBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Security.Credentials;

namespace LanBridge.Desktop;

public sealed partial class MainWindow
{
    private const string CredResource = "LanBridge.Continm.Field.v1";
    private FieldLogin? signedIn;
    private bool authenticating;
    private bool syncing;
    private bool firstSiteSync;
    private DateTimeOffset nextSiteSync;
    private string? authError;
    private string? authErrorEn;

    private async Task RestoreAccount()
    {
        try
        {
            var saved = new PasswordVault().FindAllByResource(CredResource).FirstOrDefault();
            if (saved is null) return;
            saved.RetrievePassword();
            signedIn = new(saved.Password, new(saved.UserName));
        }
        catch (COMException) { }
        if (signedIn is not null)
        {
            Render();
            await SyncSitesAsync(true);
        }
    }

    private static void ForgetAccount()
    {
        try
        {
            var vault = new PasswordVault();
            foreach (var credential in vault.FindAllByResource(CredResource))
                vault.Remove(credential);
        }
        catch (COMException) { }
    }

    private async void Login_Click(object sender, RoutedEventArgs args) => await SignInAsync();

    private async void Login_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        if (ReferenceEquals(sender, EmailInput)) PasswordInput.Focus(FocusState.Keyboard);
        else await SignInAsync();
    }

    private async Task SignInAsync()
    {
        if (authenticating || signedIn is not null) return;
        var email = EmailInput.Text.Trim().ToLowerInvariant();
        var password = PasswordInput.Password;
        if (email.Length == 0 || password.Length == 0)
        {
            AuthError("请输入邮箱和密码。", "Enter your email address and password.");
            return;
        }
        authenticating = true;
        AuthError(null, null);
        try
        {
            var login = await Continm.LoginAsync(email, password, CancellationToken.None);
            if (login.Token is not { Length: > 20 } || string.IsNullOrWhiteSpace(login.User?.Email))
                throw new JsonException("Invalid login response.");
            ForgetAccount();
            try { new PasswordVault().Add(new PasswordCredential(CredResource, login.User.Email, login.Token)); }
            catch (COMException) { }
            signedIn = login;
            PasswordInput.Password = "";
            SetSites([]);
            await SyncSitesAsync(true);
            if (Selected is not null) SiteList.Focus(FocusState.Programmatic);
        }
        catch (FieldRequestException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            AuthError("邮箱或密码不正确。", "That email or password is incorrect.");
            PasswordInput.Focus(FocusState.Keyboard);
            PasswordInput.SelectAll();
        }
        catch (Exception ex) when (ex is FieldRequestException or HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            AuthError("暂时无法登录 Continm，请检查网络后重试。", "Can't sign in to Continm right now. Check your connection and try again.");
        }
        finally
        {
            authenticating = false;
            if (!exiting) Render();
        }
    }

    private async Task SyncSitesAsync(bool force = false)
    {
        if (exiting || syncing || signedIn is not { } login || (!force && DateTimeOffset.UtcNow < nextSiteSync)) return;
        syncing = true;
        nextSiteSync = DateTimeOffset.UtcNow.AddSeconds(15);
        try
        {
            var list = await Continm.SitesAsync(login.Token, CancellationToken.None);
            if (!ReferenceEquals(login, signedIn)) return;
            SetSites(list.Sites.Select(site => site.ToSite()).ToArray());
            firstSiteSync = true;
            AuthError(null, null);
        }
        catch (FieldRequestException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (ReferenceEquals(login, signedIn)) await EndSessionAsync(true);
        }
        catch (Exception ex) when (ex is FieldRequestException or HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            if (ReferenceEquals(login, signedIn))
                AuthError("暂时无法同步站点。应用会自动重试。", "Can't sync sites right now. The app will retry.");
        }
        finally
        {
            syncing = false;
            if (!exiting) Render();
        }
    }

    private async Task EndSessionAsync(bool expired)
    {
        var email = signedIn?.User.Email;
        signedIn = null;
        ForgetAccount();
        await Call("field-sign-out");
        firstSiteSync = false;
        EmailInput.Text = email ?? "";
        SetSites([]);
        AuthError(expired ? "登录已过期，请重新登录。" : null,
            expired ? "Your sign-in expired. Sign in again." : null);
    }

    private void SetSites(Site[] next)
    {
        if (sites.SequenceEqual(next)) return;
        sites = next;
        if (!sites.Any(site => site.Id == selectedId))
            selectedId = sites.FirstOrDefault()?.Id;
        FillList();
    }

    private async void Account_Click(object sender, RoutedEventArgs args)
    {
        if (signedIn is null)
        {
            LoginCard.Visibility = Visibility.Visible;
            EmailInput.Focus(FocusState.Programmatic);
            return;
        }
        var result = await Dialog(L("退出 Continm", "Sign out of Continm"),
            Running ? L("退出后将断开当前现场连接。", "Signing out will disconnect the current site.") :
                L("退出后可以登录其他 Continm 账号。", "You can sign in again with another Continm account."),
            L("退出登录", "Sign out"));
        if (result == ContentDialogResult.Primary) await EndSessionAsync(false);
    }

    private void AuthError(string? chinese, string? english)
    {
        authError = chinese;
        authErrorEn = english;
        if (!exiting) Render();
    }
}
