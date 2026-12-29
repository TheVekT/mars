using System.IO.Compression;
using System.Net;
using Mars.Daemon.Services;
using Mars.Shared.Ipc;
using Mars.Shared.Models;
using Xunit;

namespace Mars.Tests;

public sealed class DaemonWorkerTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mars-daemon-test-");

    private DaemonConfigService Config => new(_directory.FullName, Path.Combine(_directory.FullName, "server.conf"));

    [Fact]
    public async Task StatusAndStopRemainAvailableDuringModuleInstall()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var download = new PendingDownload();
        using var http = new HttpClient(download);
        var config = Config;
        var modules = new ModulesService(config, http);
        using var manager = new PythonManager(config, new PythonRuntimeService(_directory.FullName), modules);
        string pipe = $"mars-test-{Guid.NewGuid():N}";
        using var worker = new IpcServerWorker(manager, modules, pipe);
        var client = new DaemonPipeClient(pipe);
        Task<IpcResponse> Send(string command, string payload = "") =>
            client.SendAsync(new IpcRequest { Command = command, Payload = payload }, deadline.Token);

        await worker.StartAsync(deadline.Token);
        var install = Send("INSTALL-MODULE", "[\"demo\"]");
        try
        {
            await download.Started.Task.WaitAsync(deadline.Token);
            Assert.True((await Send("STATUS")).IsSuccess);
            Assert.True((await Send("STOP")).IsSuccess);
            var delete = await Send("DELETE-MODULE", "demo");
            Assert.False(delete.IsSuccess);
            Assert.Contains("busy", delete.Message, StringComparison.OrdinalIgnoreCase);

            download.Release.TrySetResult();
            Assert.True((await install).IsSuccess);
            Assert.True(File.Exists(Path.Combine(config.ModulesDirectory, "demo", "manifest.json")));
        }
        finally
        {
            download.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SchemaLaunchFailureIsAnIpcErrorNotSchemaData()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var config = Config;
        Directory.CreateDirectory(config.ServerDirectory);
        var modules = new ModulesService(config);
        using var manager = new PythonManager(config, new PythonRuntimeService(_directory.FullName), modules);
        string pipe = $"mars-test-{Guid.NewGuid():N}";
        using var worker = new IpcServerWorker(manager, modules, pipe);
        await worker.StartAsync(deadline.Token);
        try
        {
            var response = await new DaemonPipeClient(pipe).SendAsync(new IpcRequest { Command = "DUMP-SCHEMA" }, deadline.Token);
            Assert.False(response.IsSuccess);
            Assert.True(string.IsNullOrEmpty(response.Data));
            Assert.Contains("python", response.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await worker.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public void UpdatingLegacyConfigPreservesOtherArgumentsAndRoundTripsPassword()
    {
        var config = Config;
        File.WriteAllText(config.ConfigPath, "[Server.Params]\n--host \"127.0.0.1\" --port=8123 --password two words --disabled-modules first second\n[Daemon.Config]\nautostart = true\n");
        Assert.Contains("--password=two words", config.GetPythonArgs());

        const string password = "--two words \"quoted\" % \\ unicode \u017c";
        Assert.True(config.SetPythonArg("--password", password));
        var reloaded = Config;
        var args = reloaded.GetPythonArgs();
        Assert.Contains("--password=" + password, args);
        Assert.Equal(password, reloaded.GetPythonArg("--password", ""));
        Assert.Equal("127.0.0.1", reloaded.GetPythonArg("--host", ""));
        Assert.Equal("8123", reloaded.GetPythonArg("--port", ""));
        Assert.Equal(new[] { "first", "second" }, DaemonConfigService.ReadPythonArgValues(args, "--disabled-modules"));
        Assert.Equal("true", reloaded.GetDaemonSetting("autostart", "false"));
        Assert.True(reloaded.RemovePythonArg("--password"));
        Assert.DoesNotContain(reloaded.GetPythonArgs(), arg => arg.StartsWith("--password", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedModuleStagingLeavesInstalledVersionIntact()
    {
        var config = Config;
        var target = Directory.CreateDirectory(Path.Combine(config.ModulesDirectory, "demo")).FullName;
        var installed = Path.Combine(target, "version.txt");
        File.WriteAllText(installed, "old");

        var source = Path.Combine(_directory.FullName, "incoming");
        Assert.ThrowsAny<IOException>(() => ModulesService.ReplaceModule(source, target, CancellationToken.None));
        Assert.Equal("old", File.ReadAllText(installed));
        Assert.Equal(new[] { target }, Directory.GetDirectories(config.ModulesDirectory));

        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "version.txt"), "new");
        ModulesService.ReplaceModule(source, target, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(installed));
        Assert.Equal(new[] { target }, Directory.GetDirectories(config.ModulesDirectory));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class PendingDownload : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
                zip.CreateEntry("mars-hub-main/modules/demo/manifest.json");
            data.Position = 0;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(data) };
        }
    }
}
