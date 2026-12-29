using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mars.Daemon.Services;

internal sealed record LinuxRelease(string Version, string PackageName, string Tag, long Size)
{
    internal const string Repository = "TheVekT/mars";
    internal const string LatestReleaseUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string Downloads = "https://github.com/" + Repository + "/releases/download/";
    private const string Checksums = "SHA256SUMS.txt";
    private const long MaxPackageSize = 2L * 1024 * 1024 * 1024;
    private static readonly Regex StableVersion = new(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);

    internal static string InstalledVersion { get; } = typeof(LinuxRelease).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static bool ValidVersion(string? version) => version is { Length: > 0 and <= 32 } &&
        StableVersion.IsMatch(version) && System.Version.TryParse(version, out _);

    internal static string NameFor(string version) => $"mars_{version}_amd64.deb";

    internal static LinuxRelease? Select(JsonElement release, string installed)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !ValidVersion(tag[1..])) return null;
        string version = tag[1..];
        string currentCore = installed.Split('-')[0];
        int comparison = System.Version.Parse(version).CompareTo(System.Version.Parse(currentCore));
        if (comparison < 0 || (comparison == 0 && installed == currentCore)) return null;

        string packageName = NameFor(version);
        var assets = release.GetProperty("assets");
        var package = FindAsset(assets, tag, packageName);
        if (package is null || FindAsset(assets, tag, Checksums) is null) return null;
        long size = package.Value.GetProperty("size").GetInt64();
        return size is > 0 and <= MaxPackageSize ? new LinuxRelease(version, packageName, tag, size) : null;
    }

    private static JsonElement? FindAsset(JsonElement assets, string tag, string name)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() == name &&
                asset.GetProperty("browser_download_url").GetString() == $"{Downloads}{tag}/{name}")
                return asset;
        }
        return null;
    }

    internal async Task<string> DownloadAsync(HttpClient http, string directory, Action<int> progress, CancellationToken token)
    {
        using var sums = await http.GetAsync($"{Downloads}{Tag}/{Checksums}", HttpCompletionOption.ResponseHeadersRead, token);
        sums.EnsureSuccessStatusCode();
        await using var checksumStream = await sums.Content.ReadAsStreamAsync(token);
        var checksumData = new byte[64 * 1024];
        int count = await checksumStream.ReadAtLeastAsync(checksumData, checksumData.Length, false, token);
        if (count == checksumData.Length) throw new IOException("The release checksum file is too large.");
        var expected = FindChecksum(System.Text.Encoding.UTF8.GetString(checksumData, 0, count), PackageName);

        using var package = await http.GetAsync($"{Downloads}{Tag}/{PackageName}", HttpCompletionOption.ResponseHeadersRead, token);
        package.EnsureSuccessStatusCode();
        await using var content = await package.Content.ReadAsStreamAsync(token);
        var path = Path.Combine(directory, PackageName);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long received = 0;
        var lastProgress = 0;
        int size;
        while ((size = await content.ReadAsync(buffer, token)) != 0)
        {
            received += size;
            if (received > Size) throw new IOException("The release package exceeds its expected size.");
            hash.AppendData(buffer, 0, size);
            await file.WriteAsync(buffer.AsMemory(0, size), token);
            var percent = (int)(received * 100 / Size);
            if (percent != lastProgress) progress(lastProgress = percent);
        }

        if (received != Size || !expected.AsSpan().SequenceEqual(hash.GetHashAndReset()))
            throw new IOException("The release package failed SHA-256 or size verification.");
        return path;
    }

    internal static byte[] FindChecksum(string sums, string packageName)
    {
        byte[]? checksum = null;
        foreach (var line in sums.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[1].TrimStart('*') != packageName) continue;
            if (checksum != null || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit))
                throw new IOException("The release package checksum is invalid or ambiguous.");
            checksum = Convert.FromHexString(parts[0]);
        }
        return checksum ?? throw new IOException("No checksum is available for the release package.");
    }
}
