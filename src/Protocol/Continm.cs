using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;

namespace LanBridge.Protocol;

public sealed record FieldAccount(string Email);
public sealed record FieldLogin(string Token, FieldAccount User);
public sealed record FieldSite(string Id, string Name, string Network, bool Online)
{
    public Site ToSite() => new(Id, Name, "", Network, "", null, 0, Online: Online);
}
public sealed record FieldSites(FieldSite[] Sites);
public sealed record FieldProfile(int SiteId, string Address, string? TapIp, string HubPublicKey, string HubEndpoint, string HubInnerIp, int Keepalive);
public sealed record FieldLease(FieldProfile? Profile, long Expires);

public sealed class FieldRequestException(HttpStatusCode status, string? code) : Exception
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;
}

public static class Continm
{
    public static readonly Uri BaseAddress = GetBaseAddress();
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = BaseAddress,
        Timeout = TimeSpan.FromSeconds(9)
    };
    private static Uri GetBaseAddress()
    {
        var configured = typeof(Continm).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(item => item.Key == "ContinmOrigin")?.Value;
        if (string.IsNullOrEmpty(configured))
            return new("https://continm.com/");
        var uri = new Uri(configured, UriKind.Absolute);
        if ((!uri.IsLoopback && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.PathAndQuery != "/" || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Invalid Continm origin.");
        return uri;
    }

    public static Task<FieldLogin> LoginAsync(string email, string password, CancellationToken token) =>
        SendAsync<FieldLogin>(HttpMethod.Post, "api/auth/login", null, new { email, password }, token);

    public static Task<FieldSites> SitesAsync(string bearer, CancellationToken token) =>
        SendAsync<FieldSites>(HttpMethod.Get, "api/field/v1/sites", bearer, null, token);

    public static Task<FieldLease> AuthorizeAsync(string site, string bearer, string publicKey, bool renew, string? tapIp, CancellationToken token) =>
        SendAsync<FieldLease>(HttpMethod.Put, ConnectionUrl(site), bearer, new { publicKey, renew, tapIp, supportsL3Only = true }, token);

    public static async Task ReleaseAsync(string site, string bearer, string publicKey, CancellationToken token) =>
        _ = await SendAsync<object>(HttpMethod.Delete, ConnectionUrl(site), bearer, new { publicKey }, token);

    private static string ConnectionUrl(string site) => "api/field/v1/sites/" + Uri.EscapeDataString(site) + "/connection";

    private static async Task<T> SendAsync<T>(HttpMethod method, string path, string? bearer, object? content, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (content is not null)
            request.Content = JsonContent.Create(content);
        using var response = await Client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return default!;
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token);
                if (json is not null && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                    code = error.GetString();
            }
            throw new FieldRequestException(response.StatusCode, code);
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ??
            throw new JsonException("Empty Continm response.");
    }
}
