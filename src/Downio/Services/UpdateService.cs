using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using Downio.Models;
using Downio.Services.Aria2;

namespace Downio.Services;

public class UpdateService
{
    private const string GitHubReleasesApiUrl = "https://api.github.com/repos/pengpercy/Downio/releases";
    private const string ReleaseDownloadPrefix = "https://github.com/pengpercy/Downio/releases/download/";
    private const string CountryLookupUrl = "https://ipinfo.io/country";
    private static readonly string[] ChinaMirrorPrefixes = ["https://githubproxy.cc/", "https://gh-proxy.com/", "https://ghfast.top/"];
    private readonly AppSettings? _settings;
    private readonly HttpClient _httpClient;

    public UpdateService(AppSettings? settings = null)
    {
        _settings = settings;
        _httpClient = CreateClient(settings, TimeSpan.FromSeconds(10));
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
    }

    private static HttpClient CreateClient(AppSettings? settings, TimeSpan timeout)
    {
        var handler = settings != null
            ? ProxyEnvironment.CreateHttpHandler(
                settings.ProxyType,
                settings.ProxyAddress,
                settings.ProxyPort,
                settings.ProxyUsername,
                settings.ProxyPassword)
            : ProxyEnvironment.CreateHttpHandler();

        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.Add("User-Agent", "Downio");
        return client;
    }

    public async Task<ReleaseInfo?> CheckForUpdatesAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            var release = await GetLatestReleaseCoreAsync(cancellationToken);

            if (release != null)
            {
                var serverVersion = release.TagName.TrimStart('v');
                if (Version.TryParse(serverVersion, out var sVer) && Version.TryParse(currentVersion, out var cVer))
                {
                    if (sVer > cVer)
                    {
                        return release;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Update check failed: {ex.Message}");
            throw;
        }
        return null;
    }

    public async Task<ReleaseInfo?> GetLatestReleaseAsync()
    {
        try
        {
            return await GetLatestReleaseCoreAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Get latest release failed: {ex.Message}");
            return null;
        }
    }

    private async Task<ReleaseInfo?> GetLatestReleaseCoreAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(GitHubReleasesApiUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var releases = JsonSerializer.Deserialize(json, GitHubJsonContext.Default.ListReleaseInfo) ?? new List<ReleaseInfo>();

        return releases
            .Where(r => !r.Draft && !r.Prerelease && Version.TryParse(r.TagName.TrimStart('v'), out _))
            .OrderByDescending(r => Version.Parse(r.TagName.TrimStart('v')))
            .FirstOrDefault();
    }

    /// <summary>
    /// Streams the asset to <paramref name="destinationPath"/>, reporting (bytes so far, total bytes or -1),
    /// and checks it against the SHA-256 digest GitHub publishes for release assets when there is one.
    /// </summary>
    public async Task DownloadUpdateAsync(ReleaseAsset asset, string destinationPath, IProgress<(long Received, long Total)> progress,
        CancellationToken cancellationToken)
    {
        using var downloadClient = CreateClient(_settings, TimeSpan.FromMinutes(10));
        await DownloadAsync(downloadClient, asset, destinationPath, progress, cancellationToken, UpdateMirror.Current);
    }

    private static bool HasValidSha256Digest(string? digest)
    {
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var ch in digest.AsSpan(7))
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return true;
    }

    private static async Task<bool> IsMainlandChinaAsync(HttpClient client, CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var country = await client.GetStringAsync(CountryLookupUrl, probe.Token);
            return country.Trim().Equals("CN", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    internal static async Task DownloadAsync(HttpClient client, ReleaseAsset asset, string destinationPath,
        IProgress<(long Received, long Total)> progress, CancellationToken cancellationToken, string? customMirror = null)
    {
        var url = asset.BrowserDownloadUrl;
        var mirror = UpdateMirror.Normalize(customMirror);
        // Only proxy this repository's public release assets that carry a valid SHA-256 digest from GitHub.
        if (url.StartsWith(ReleaseDownloadPrefix, StringComparison.OrdinalIgnoreCase)
            && HasValidSha256Digest(asset.Digest)
            && (mirror != null || await IsMainlandChinaAsync(client, cancellationToken)))
        {
            foreach (var prefix in mirror == null ? ChinaMirrorPrefixes : new[] { mirror })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await DownloadFromAsync(client, prefix + url, asset, destinationPath, progress, mirror: true, cancellationToken);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress.Report((0, asset.Size));
                }
            }
        }

        await DownloadFromAsync(client, url, asset, destinationPath, progress, mirror: false, cancellationToken);
    }

    private static async Task DownloadFromAsync(HttpClient client, string url, ReleaseAsset asset, string destinationPath,
        IProgress<(long Received, long Total)> progress, bool mirror, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(mirror ? 2 : 10));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        timeout.CancelAfter(mirror ? TimeSpan.FromSeconds(6) : TimeSpan.FromMinutes(10));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (asset.Size > 0 && length.HasValue && length != asset.Size)
            throw new InvalidDataException($"Unexpected size for {asset.Name}.");

        var total = asset.Size > 0 ? asset.Size : length ?? -1L;
        var partial = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            long received = 0;
            await using (var fileStream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    // ResponseHeadersRead needs a separate timeout for stalled bodies.
                    timeout.CancelAfter(TimeSpan.FromSeconds(mirror ? 10 : 60));
                    var bytesRead = await stream.ReadAsync(buffer, timeout.Token);
                    if (bytesRead == 0) break;
                    received += bytesRead;
                    if (total > 0 && received > total)
                        throw new InvalidDataException($"Unexpected size for {asset.Name}.");
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    sha256.AppendData(buffer, 0, bytesRead);
                    progress.Report((received, total));
                }
            }

            if (total > 0 && received != total)
                throw new InvalidDataException($"Incomplete download for {asset.Name}.");
            const string digestPrefix = "sha256:";
            if (asset.Digest?.StartsWith(digestPrefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
                if (!actual.Equals(asset.Digest[digestPrefix.Length..], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Checksum mismatch for {asset.Name}.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, destinationPath, overwrite: true);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"Download timed out for {asset.Name}.", ex);
        }
        finally
        {
            File.Delete(partial);
        }
    }
}

public class ReleaseInfo
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = "";

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = "";

    [JsonPropertyName("body")]
    public string Body { get; set; } = "";

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("assets")]
    public List<ReleaseAsset> Assets { get; set; } = new();
}

public class ReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    // "sha256:<hex>", published by GitHub for release assets.
    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReleaseInfo))]
[JsonSerializable(typeof(List<ReleaseInfo>))]
public partial class GitHubJsonContext : JsonSerializerContext
{
}
