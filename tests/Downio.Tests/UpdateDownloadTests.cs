using System.Net;
using System.Security.Cryptography;
using Downio.Services;

namespace Downio.Models
{
    public sealed class AppSettings
    {
        public string ProxyType { get; set; } = "";
        public string ProxyAddress { get; set; } = "";
        public int ProxyPort { get; set; }
        public string ProxyUsername { get; set; } = "";
        public string ProxyPassword { get; set; } = "";
    }
}

namespace Downio.Services.Aria2
{
    internal static class ProxyEnvironment
    {
        public static HttpClientHandler CreateHttpHandler(
            string? appProxyType = null,
            string? appProxyAddress = null,
            int appProxyPort = 0,
            string? appProxyUsername = null,
            string? appProxyPassword = null) => new();
    }
}

namespace Downio.Tests
{
public sealed class UpdateDownloadTests : IDisposable
{
    private const string Official = "https://github.com/pengpercy/Downio/releases/download/v1/test.zip";
    private const string First = "https://githubproxy.cc/" + Official;
    private const string Second = "https://gh-proxy.com/" + Official;
    private const string Third = "https://ghfast.top/" + Official;
    private const string Country = "https://ipinfo.io/country";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly ReleaseAsset _asset = new()
    {
        Name = "test.zip",
        BrowserDownloadUrl = Official,
        Size = 4,
        Digest = "sha256:" + Convert.ToHexString(SHA256.HashData("good"u8))
    };

    public void Dispose() => _dir.Delete(true);

    private sealed class Handler(Func<string, string> serve) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            var body = serve(url);
            return Task.FromResult(new HttpResponseMessage(body == "503" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }

    private async Task Download(Handler handler, CancellationToken token = default, string? mirror = null)
    {
        using var client = new HttpClient(handler);
        var path = Path.Combine(_dir.FullName, _asset.Name);
        await UpdateService.DownloadAsync(client, _asset, path, new Progress<(long, long)>(), token, mirror);
        Assert.Equal("good", await File.ReadAllTextAsync(path, token));
        Assert.Single(_dir.GetFiles());
    }

    [Fact]
    public async Task CustomMirrorSkipsCountryAndFallsBackOnlyToGitHub()
    {
        var handler = new Handler(url => url == Official ? "good" : "fake");
        await Download(handler, mirror: " https://mirror.example/cache ");
        Assert.Equal(["https://mirror.example/cache/" + Official, Official], handler.Requests);
    }

    [Fact]
    public async Task CustomMirrorCanServeVerifiedAsset()
    {
        var handler = new Handler(_ => "good");
        await Download(handler, mirror: "https://mirror.example/");
        Assert.Equal(["https://mirror.example/" + Official], handler.Requests);
    }

    [Theory]
    [InlineData("http://mirror.example")]
    [InlineData("https://")]
    [InlineData("https://user@mirror.example/")]
    [InlineData("https://mirror.example/?q=1")]
    [InlineData("https://mirror.example/#fragment")]
    [InlineData("  ")]
    public void InvalidOrEmptyPrefixDoesNotEnableCustomMirror(string value)
        => Assert.Null(UpdateMirror.Normalize(value));

    [Theory]
    [InlineData("CN\n", First)]
    [InlineData("US", Official)]
    [InlineData("HK", Official)]
    [InlineData("503", Official)]
    public async Task RoutesByEgressCountry(string country, string expected)
    {
        var handler = new Handler(url => url == Country ? country : "good");
        await Download(handler);
        Assert.Equal([Country, expected], handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task SkipsMirrorsWithoutOfficialDigest(string? digest)
    {
        _asset.Digest = digest;
        var handler = new Handler(_ => "good");
        await Download(handler, mirror: "https://mirror.example/");
        Assert.Equal([Official], handler.Requests);
    }

    [Fact]
    public async Task SkipsMirrorsAndRejectsMalformedDigest()
    {
        _asset.Digest = "sha256:not-a-valid-digest";
        var handler = new Handler(_ => "good");
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler));
        Assert.Equal([Official], handler.Requests);
        Assert.Empty(_dir.GetFiles());
    }

    [Fact]
    public async Task FallsBackAfterTimeoutAndCorruptMirror()
    {
        var handler = new Handler(url => url switch
        {
            Country => "CN",
            First => throw new TaskCanceledException(),
            Second => "fake",
            Third => "503",
            _ => "good"
        });
        await Download(handler);
        Assert.Equal([Country, First, Second, Third, Official], handler.Requests);
    }

    [Fact]
    public async Task FallsBackAfterLengthMismatch()
    {
        var handler = new Handler(url => url switch
        {
            Country => "CN",
            First => "short",
            _ => "good"
        });
        await Download(handler);
        Assert.Equal([Country, First, Second], handler.Requests);
    }

    [Fact]
    public async Task StopsAfterSuccessfulBackup()
    {
        var handler = new Handler(url => url switch { Country => "CN", First => "503", _ => "good" });
        await Download(handler);
        Assert.Equal([Country, First, Second], handler.Requests);
    }

    [Fact]
    public async Task RejectsAllCorruptDownloads()
    {
        var handler = new Handler(url => url == Country ? "CN" : "fake");
        await Assert.ThrowsAsync<InvalidDataException>(() => Download(handler));
        Assert.Empty(_dir.GetFiles());
    }

    [Fact]
    public async Task CancellingCustomMirrorStopsBeforeGitHub()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Download(handler, cts.Token, "https://mirror.example/"));
        Assert.Equal(["https://mirror.example/" + Official], handler.Requests);
        Assert.Empty(_dir.GetFiles());
    }

    [Fact]
    public async Task CancellationPreventsFallback()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Handler(url =>
        {
            if (url == Country) return "CN";
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(handler, cts.Token));
        Assert.Equal([Country, First], handler.Requests);
        Assert.Empty(_dir.GetFiles());
    }
}
}
