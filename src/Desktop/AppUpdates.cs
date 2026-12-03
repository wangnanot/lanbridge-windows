using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace LanBridge.Desktop;

internal static class AppUpdates
{
    private const string Repository = "wangnanot/lanbridge-windows";
    private const string InstallerName = "LanBridge-Setup-x64.exe";
    private const long MaxInstallerSize = 512L * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static Version InstalledVersion { get; } =
        Version.Parse(typeof(AppUpdates).Assembly.GetName().Version!.ToString(3));

    internal sealed record Release(Version Version, bool Preview, string Hash, long Size);

    static AppUpdates() => Http.DefaultRequestHeaders.UserAgent.ParseAdd($"LanBridge/{InstalledVersion}");

    public static async Task<Release?> CheckAsync(Version installed, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases?per_page=30",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return SelectRelease(document.RootElement, installed);
    }

    internal static Release? SelectRelease(JsonElement releases, Version installed)
    {
        Release? latest = null;
        foreach (var item in releases.EnumerateArray())
        {
            var tag = item.GetProperty("tag_name").GetString();
            if (item.GetProperty("draft").GetBoolean() || tag is null || !tag.StartsWith('v') ||
                !Version.TryParse(tag[1..], out var version) || version.Build < 0 || version.Revision >= 0 ||
                tag != $"v{version}" || version <= (latest?.Version ?? installed))
                continue;

            foreach (var asset in item.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != InstallerName ||
                    asset.GetProperty("state").GetString() != "uploaded" ||
                    !asset.GetProperty("size").TryGetInt64(out var size) || size is <= 0 or > MaxInstallerSize ||
                    !asset.TryGetProperty("digest", out var value) || value.GetString() is not { Length: 71 } digest ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit))
                    continue;

                latest = new Release(version, item.GetProperty("prerelease").GetBoolean(), digest[7..], size);
                break;
            }
        }

        return latest;
    }

    public static async Task<string> DownloadAsync(Release release, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("LanBridge-Update-");
        var installer = Path.Combine(directory.FullName, InstallerName);
        try
        {
            using var response = await Http.GetAsync(
                $"https://github.com/{Repository}/releases/download/v{release.Version}/{InstallerName}",
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("The installer size does not match the release.");

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                long total = 0;
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    total += read;
                    if (total > release.Size)
                        throw new InvalidDataException("The installer size does not match the release.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                if (total != release.Size ||
                    !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), release.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The installer checksum does not match the release.");
            }

            var fileVersion = FileVersionInfo.GetVersionInfo(installer);
            if (new Version(fileVersion.FileMajorPart, fileVersion.FileMinorPart, fileVersion.FileBuildPart) != release.Version ||
                fileVersion.FilePrivatePart != 0)
                throw new InvalidDataException("The installer version does not match the release.");

            await File.WriteAllTextAsync(installer + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", cancellationToken);
            return installer;
        }
        catch
        {
            Discard(installer);
            throw;
        }
    }

    public static void Discard(string installer)
    {
        try
        {
            File.Delete(installer);
            Directory.Delete(Path.GetDirectoryName(installer)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
