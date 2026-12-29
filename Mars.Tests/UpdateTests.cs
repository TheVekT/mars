using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Mars.Daemon.Services;
using Xunit;

namespace Mars.Tests;

public sealed class UpdateTests
{
    [Theory]
    [InlineData("v1.2.0", false, false, "1.0.0", "TheVekT/mars", "1.2.0")]
    [InlineData("v1.2.0", false, false, "1.2.0-rc.1", "TheVekT/mars", "1.2.0")]
    [InlineData("v1.2.0", false, false, "1.2.0", "TheVekT/mars", null)]
    [InlineData("v1.2.0", false, false, "2.0.0", "TheVekT/mars", null)]
    [InlineData("v1.2.0", true, false, "1.0.0", "TheVekT/mars", null)]
    [InlineData("v1.2.0-alpha", false, false, "1.0.0", "TheVekT/mars", null)]
    [InlineData("v1.2.0", false, true, "1.0.0", "TheVekT/mars", null)]
    [InlineData("v1.2.0", false, false, "1.0.0", "another/mars", null)]
    public void SelectsOnlyNewStablePackagesFromTheReleaseRepository(
        string tag, bool prerelease, bool draft, string installed, string owner, string? available)
    {
        var root = $"https://github.com/{owner}/releases/download/{tag}";
        using var json = JsonDocument.Parse($$"""
            {"tag_name":"{{tag}}", "draft":{{JsonSerializer.Serialize(draft)}}, "prerelease":{{JsonSerializer.Serialize(prerelease)}}, "assets":[
                {"name":"mars_1.2.0_amd64.deb", "size":42, "browser_download_url":"{{root}}/mars_1.2.0_amd64.deb"},
                {"name":"SHA256SUMS.txt", "size":100, "browser_download_url":"{{root}}/SHA256SUMS.txt"}
            ]}
            """);
        Assert.Equal(available, LinuxRelease.Select(json.RootElement, installed)?.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadVerifiesTheSelectedAssetBeforeItCanBeInstalled(bool corrupt)
    {
        const string name = "mars_1.2.0_amd64.deb";
        var correctBytes = "deb"u8.ToArray();
        var checksum = Convert.ToHexString(SHA256.HashData(correctBytes));
        using var handler = new PackageResponse(corrupt ? "bad"u8.ToArray() : correctBytes, $"{checksum}  {name}\n");
        using var http = new HttpClient(handler);
        var temp = Directory.CreateTempSubdirectory("mars-update-test-");
        try
        {
            var release = new LinuxRelease("1.2.0", name, "v1.2.0", correctBytes.Length);
            var download = release.DownloadAsync(http, temp.FullName, _ => { }, CancellationToken.None);
            if (corrupt) await Assert.ThrowsAsync<IOException>(() => download);
            else Assert.Equal(correctBytes, await File.ReadAllBytesAsync(await download));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task UpdateAuthorizationUsesTheConnectedProcessIdentity()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var pipeName = $"mars-peer-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await Task.WhenAll(client.ConnectAsync(timeout.Token), server.WaitForConnectionAsync(timeout.Token));
        var write = client.WriteAsync(new byte[] { 1 }, timeout.Token);
        Assert.Equal(1, await server.ReadAsync(new byte[1], timeout.Token));
        await write;
        Assert.Equal(Environment.IsPrivilegedProcess, UpdatePeer.CanApply(server));
    }

    private sealed class PackageResponse(byte[] payload, string checksum) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                    ? new StringContent(checksum)
                    : new ByteArrayContent(payload)
            });
    }
}
