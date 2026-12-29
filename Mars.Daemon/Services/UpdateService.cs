using System.Runtime.InteropServices;
using System.Text.Json;
using Mars.Shared.Models;
#if !MARS_LINUX
using Velopack;
#endif

namespace Mars.Daemon.Services;

internal sealed class UpdateService(MarsPaths paths, IHostApplicationLifetime lifetime, ILogger<UpdateService> logger)
{
    private static readonly UpdateStatus Idle = new("Idle");
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(20);
    private static readonly HttpClient Http = CreateHttpClient();
    private readonly object _gate = new();
    private UpdateStatus? _status;
    private Task? _update;

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler { UseCookies = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MARS-Updater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json, application/octet-stream;q=0.9");
        return http;
    }

    internal async Task<UpdateCheckResult> CheckAsync(CancellationToken token)
    {
#if !MARS_LINUX
        if (OperatingSystem.IsWindows())
        {
            var manager = WindowsUpdate.CreateManager();
            var update = manager?.IsInstalled == true ? await manager.CheckForUpdatesAsync().WaitAsync(token) : null;
            var version = update?.TargetFullRelease.Version.ToString();
            return new UpdateCheckResult(LinuxRelease.ValidVersion(version) ? version : null);
        }
#endif
        return new UpdateCheckResult(IsDebInstall() ? (await FindLinuxReleaseAsync(token))?.Version : null);
    }

    internal UpdateStatus GetStatus()
    {
        lock (_gate) return _status ?? ReadStatus(paths.Root);
    }

    internal void Start(string expectedVersion)
    {
        if (!LinuxRelease.ValidVersion(expectedVersion)) throw new ArgumentException("Specify the available stable update version.");
        lock (_gate)
        {
            if (_update is { IsCompleted: false } || IsPending(ReadStatus(paths.Root)))
                throw new InvalidOperationException("An update is already in progress.");
            _status = new UpdateStatus("Downloading", expectedVersion, 0);
            _update = Task.Run(() => ApplyAsync(expectedVersion));
        }
    }

    internal static void ReconcileWindowsStartup(string root)
    {
        var status = ReadStatus(root);
        if (!IsPending(status)) return;
        var completed = status.Version == LinuxRelease.InstalledVersion;
        WriteStatus(root, completed
            ? new UpdateStatus("Completed", status.Version, 100)
            : new UpdateStatus("Failed", status.Version, Message: "Velopack did not switch to the requested version."));
    }

    private async Task ApplyAsync(string expectedVersion)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        operation.CancelAfter(InstallTimeout);
        var token = operation.Token;
        try
        {
#if !MARS_LINUX
            if (OperatingSystem.IsWindows())
            {
                var manager = WindowsUpdate.CreateManager();
                var update = manager?.IsInstalled == true ? await manager.CheckForUpdatesAsync().WaitAsync(token) : null;
                RequireExpectedVersion(expectedVersion, update?.TargetFullRelease.Version.ToString());
                await manager!.DownloadUpdatesAsync(update!, p => SetStatus(new("Downloading", expectedVersion, p)), token);
                SetStatus(new UpdateStatus("Installing", expectedVersion, 100));
                var pending = new UpdateStatus("Restarting", expectedVersion, 100);
                SetStatus(pending);
                await WindowsUpdate.WaitForDesktopExitAsync(token);
                WriteStatus(paths.Root, pending);
                WindowsUpdate.Apply(manager, update!);
                lifetime.StopApplication();
                return;
            }
#endif
            if (!IsDebInstall()) throw new InvalidOperationException("Updates require an installed MARS application.");
            var release = await FindLinuxReleaseAsync(token);
            RequireExpectedVersion(expectedVersion, release?.Version);
            var temp = Directory.CreateTempSubdirectory("mars-update-");
            bool handedOff = false;
            try
            {
                var package = await release!.DownloadAsync(Http, temp.FullName,
                    p => SetStatus(new("Downloading", expectedVersion, p)), token);
                var installing = new UpdateStatus("Installing", expectedVersion, 100);
                SetStatus(installing);
                WriteStatus(paths.Root, installing);
                // dpkg restarts marsdaemon.service; the installer must not run in that service's cgroup.
                await UpdateProcess.RunAsync("/usr/bin/systemd-run", ["--unit=mars-update", "--collect", "--property=Type=exec",
                    "--property=RuntimeMaxSec=20min", "--setenv=DEBIAN_FRONTEND=noninteractive",
                    Path.Combine(AppContext.BaseDirectory, "Mars.Daemon"), "--install-deb", expectedVersion, package], token);
                handedOff = true;
                lock (_gate) _status = null;
            }
            finally
            {
                if (!handedOff) temp.Delete(recursive: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to install MARS {Version}", expectedVersion);
            var failed = new UpdateStatus("Failed", expectedVersion, Message: ex.Message);
            SetStatus(failed);
            try { WriteStatus(paths.Root, failed); }
            catch (IOException writeError) { logger.LogWarning(writeError, "Could not save update status"); }
        }
    }

    internal static async Task<int> InstallDebAsync(string version, string package)
    {
        string root = MarsPaths.OpenMachine().Root;
        if (!IsDebInstall() || !LinuxRelease.ValidVersion(version) || !Path.IsPathFullyQualified(package) ||
            Path.GetFileName(package) != LinuxRelease.NameFor(version) || Path.GetDirectoryName(package) is not { } temp ||
            Path.GetDirectoryName(temp) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(temp).StartsWith("mars-update-", StringComparison.Ordinal))
            return 1;

        try
        {
            using var deadline = new CancellationTokenSource(InstallTimeout);
            var info = await UpdateProcess.RunAsync("/usr/bin/dpkg-deb",
                ["--show", "--showformat=${Package}\\n${Version}\\n${Architecture}\\n", package], deadline.Token);
            if (info != $"mars\n{version}\namd64") throw new IOException("The downloaded Debian package does not match MARS, its version, or architecture.");
            WriteStatus(root, new UpdateStatus("Restarting", version, 100));
            await UpdateProcess.RunAsync("/usr/bin/apt-get",
                ["-y", "-o", "DPkg::Lock::Timeout=120", "install", package], deadline.Token);
            WriteStatus(root, new UpdateStatus("Completed", version, 100));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            WriteStatus(root, new UpdateStatus("Failed", version, Message: ex.Message));
            return 1;
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private static bool IsDebInstall() => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) == "/opt/mars" && File.Exists("/usr/bin/systemd-run");

    private static void RequireExpectedVersion(string expected, string? actual)
    {
        if (actual != expected) throw new InvalidOperationException("The available version has changed. Check for updates and try again.");
    }

    private static async Task<LinuxRelease?> FindLinuxReleaseAsync(CancellationToken token)
    {
        using var response = await Http.GetAsync(LinuxRelease.LatestReleaseUrl, token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return LinuxRelease.Select(json.RootElement, LinuxRelease.InstalledVersion);
    }

    private void SetStatus(UpdateStatus status)
    {
        lock (_gate) _status = status;
    }

    private static bool IsPending(UpdateStatus status) => status.State is "Installing" or "Restarting";

    private static UpdateStatus ReadStatus(string root)
    {
        var file = Path.Combine(root, "update-status.json");
        if (!File.Exists(file)) return Idle;
        try
        {
            var status = JsonSerializer.Deserialize<UpdateStatus>(File.ReadAllText(file)) ?? Idle;
            return IsPending(status) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > InstallTimeout
                ? new UpdateStatus("Failed", status.Version, Message: "The update was interrupted.") : status;
        }
        catch (Exception ex) when (ex is JsonException or FileNotFoundException) { return Idle; }
    }

    private static void WriteStatus(string root, UpdateStatus status)
    {
        var file = Path.Combine(root, "update-status.json");
        var staging = file + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(status));
        File.Move(staging, file, overwrite: true);
    }
}
