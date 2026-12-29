using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Mars.Daemon.Services;

public class PythonManager : IDisposable
{
    private const string TaskName = "MarsServerTask";
    private const string WindowsBootstrap = """
        import os
        import runpy
        import sys

        marker, pid_file, script = sys.argv[1:4]
        with open(pid_file, "w") as file:
            file.write(f"{os.getpid()}\n")
        if os.path.isfile(marker):
            sys.argv = sys.argv[3:]
            sys.path.insert(0, os.path.dirname(script))
            runpy.run_path(script, run_name="__main__")
        """;

    private readonly DaemonConfigService _config;
    private readonly PythonRuntimeService _runtime;
    private readonly object _gate = new();
    private ServerRun? _run;
    private bool _disposed;
    private string _state = "Stopped";
    private string _lastError = string.Empty;

    private sealed class ServerRun(string arguments, string host, int port)
    {
        public string Arguments { get; } = arguments;
        public string Host { get; } = host;
        public int Port { get; } = port;
        public string Directory { get; } = Path.Combine(AppContext.BaseDirectory, "temp", Guid.NewGuid().ToString("N"));
        public string ServerPidFile => Path.Combine(Directory, "server.pid");
        public string LauncherPidFile => Path.Combine(Directory, "launcher.pid");
        public string LaunchMarker => Path.Combine(Directory, "launch");
        public CancellationTokenSource Stop { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
        public bool TaskCreated { get; set; }
        public DateTime LaunchTimeUtc { get; set; }
    }

    internal sealed record ServerStatus(bool IsRunning, string State, string LastError);

    public PythonManager(DaemonConfigService config, PythonRuntimeService runtime, ModulesService modulesService)
    {
        _config = config;
        _runtime = runtime;

        if (_config.GetDisableIncompatibleModules())
            modulesService.DisableIncompatibleModules();
    }

    internal ServerStatus GetStatus()
    {
        lock (_gate)
            return new ServerStatus(_state is "Starting..." or "Running" or "Stopping...", _state, _lastError);
    }

    public string GetLogPath() => _config.LogPath;
    public bool GetAutostart() => _config.GetAutostart();
    public bool SetAutostart(bool enabled) => _config.SetAutostart(enabled);
    public string GetServerConfig(string key, string def) => _config.GetPythonArg(key, def);
    public bool UpdateServerConfig(string key, string value) => _config.SetPythonArg(key, value);
    public bool RemoveServerConfig(string key) => _config.RemovePythonArg(key);

    public void StartServer()
    {
        lock (_gate)
        {
            if (_disposed || _run != null) return;

            try
            {
                var arguments = _config.GetPythonArgs();
                var host = DaemonConfigService.ReadPythonArg(arguments, "--host", "0.0.0.0").Trim('"');
                var portValue = DaemonConfigService.ReadPythonArg(arguments, "--port", "8000").Trim('"');
                if (!int.TryParse(portValue, out var port) || port is < 1 or > 65535)
                    throw new InvalidOperationException("The server port must be between 1 and 65535.");

                var probeHost = host switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", _ => host };
                var run = new ServerRun(arguments, probeHost, port);
                _run = run;
                _state = "Starting...";
                _lastError = string.Empty;
                run.Completion = Task.Run(() => SuperviseAsync(run));
            }
            catch (Exception ex)
            {
                _state = "Error";
                _lastError = ex.Message;
                Console.Error.WriteLine($"[Daemon] Server startup failed: {ex.Message}");
            }
        }
    }

    public void StopServer()
    {
        lock (_gate)
            RequestStop();
    }

    internal Task ShutdownAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return RequestStop();
        }
    }

    private Task RequestStop()
    {
        if (_run == null)
        {
            _state = "Stopped";
            return Task.CompletedTask;
        }

        _state = "Stopping...";
        _run.Stop.Cancel();
        return _run.Completion;
    }

    private async Task SuperviseAsync(ServerRun run)
    {
        var stopping = run.Stop.Token;
        Process? process = null;
        bool ready = false;
        string? error = null;

        try
        {
            stopping.ThrowIfCancellationRequested();
            Directory.CreateDirectory(run.Directory);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            if (OperatingSystem.IsWindows())
            {
                await LaunchWindowsAsync(run, stopping);
                while ((process = FindWindowsProcess(run, starting: true)) == null)
                    await Task.Delay(200, startup.Token);
                await DeleteScheduledTaskAsync(run);
            }
            else
            {
                process = await LaunchLinuxAsync(run, startup.Token);
            }

            await WaitUntilReadyAsync(process, run, startup.Token);
            if (OperatingSystem.IsWindows()) File.Delete(run.LaunchMarker);
            lock (_gate)
            {
                stopping.ThrowIfCancellationRequested();
                _state = "Running";
                ready = true;
            }

            await process.WaitForExitAsync(stopping);
            stopping.ThrowIfCancellationRequested();
            error = $"The server exited unexpectedly (exit code {process.ExitCode}).";
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            error = "Server startup timed out.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            try
            {
                if (OperatingSystem.IsWindows() && run.TaskCreated)
                {
                    // The launcher publishes its PID before checking this marker. It cannot proceed untracked after removal.
                    File.Delete(run.LaunchMarker);
                    process ??= FindWindowsProcess(run);
                }

                if (process != null && !process.HasExited)
                {
                    try
                    {
                        if (ready && stopping.IsCancellationRequested)
                            await TryGracefulStopAsync(process, run);
                    }
                    finally
                    {
                        await ChildProcess.KillAsync(process);
                    }
                }
            }
            catch (Exception ex)
            {
                error = $"Failed to stop the server: {ex.Message}";
            }
            finally
            {
                process?.Dispose();
                if (run.TaskCreated)
                    await DeleteScheduledTaskAsync(run);

                try
                {
                    if (Directory.Exists(run.Directory)) Directory.Delete(run.Directory, recursive: true);
                }
                catch (IOException ex)
                {
                    Console.Error.WriteLine($"[Daemon] Could not clean up server launcher files: {ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    Console.Error.WriteLine($"[Daemon] Could not clean up server launcher files: {ex.Message}");
                }

                if (error != null)
                    Console.Error.WriteLine($"[Daemon] {error}");

                lock (_gate)
                {
                    _state = error == null ? "Stopped" : "Error";
                    _lastError = error ?? string.Empty;
                    run.Stop.Dispose();
                    _run = null;
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task LaunchWindowsAsync(ServerRun run, CancellationToken stopping)
    {
        var batchPath = Path.Combine(run.Directory, "run_server.bat");
        var vbsPath = Path.Combine(run.Directory, "run_hidden.vbs");
        var bootstrapPath = Path.Combine(run.Directory, "launch.py");
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows";
        var systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        var pythonDir = Path.GetDirectoryName(_runtime.PythonExePath)!;
        var workingDir = Path.GetDirectoryName(_runtime.ServerScriptPath)!;

        File.WriteAllText(batchPath,
            "@echo off\r\n" +
            $"set \"SYSTEMROOT={systemRoot}\"\r\n" +
            $"set \"SYSTEMDRIVE={systemDrive}\"\r\n" +
            "set \"TEMP=%USERPROFILE%\\AppData\\Local\\Temp\"\r\n" +
            "set \"TMP=%USERPROFILE%\\AppData\\Local\\Temp\"\r\n" +
            $"set \"PATH={pythonDir};{systemRoot}\\system32;{systemRoot};{systemRoot}\\System32\\Wbem;%PATH%\"\r\n" +
            $"cd /d \"{workingDir}\"\r\n" +
            $"\"{_runtime.PythonExePath}\" \"{bootstrapPath}\" \"{run.LaunchMarker}\" \"{run.LauncherPidFile}\" " +
            $"\"{_runtime.ServerScriptPath}\" {run.Arguments} --pid-file \"{run.ServerPidFile}\"");
        File.WriteAllText(vbsPath,
            "Set WshShell = CreateObject(\"WScript.Shell\")\r\n" +
            $"WshShell.Run \"cmd.exe /c \" & Chr(34) & \"{batchPath}\" & Chr(34), 0, False\r\n");
        File.WriteAllText(bootstrapPath, WindowsBootstrap);
        File.WriteAllText(run.LaunchMarker, string.Empty);
        File.WriteAllText(run.LauncherPidFile, string.Empty);
        File.WriteAllText(run.ServerPidFile, string.Empty);

        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var directory = new DirectoryInfo(run.Directory);
        var accessControl = directory.GetAccessControl();
        accessControl.AddAccessRule(new FileSystemAccessRule(interactive, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        directory.SetAccessControl(accessControl);

        foreach (var path in new[] { batchPath, vbsPath, bootstrapPath, run.LaunchMarker, run.LauncherPidFile, run.ServerPidFile })
        {
            var file = new FileInfo(path);
            var fileAccess = file.GetAccessControl();
            var rights = path == run.ServerPidFile || path == run.LauncherPidFile
                ? FileSystemRights.Modify
                : FileSystemRights.ReadAndExecute;
            fileAccess.AddAccessRule(new FileSystemAccessRule(interactive, rights, AccessControlType.Allow));
            file.SetAccessControl(fileAccess);
        }

        var interactiveName = interactive.Translate(typeof(NTAccount)).Value;
        stopping.ThrowIfCancellationRequested();
        // Even a timed-out scheduler command may have created the task.
        run.TaskCreated = true;
        run.LaunchTimeUtc = DateTime.UtcNow;
        await RunScheduledTaskCommandAsync("/create", "/tn", TaskName, "/tr", $"wscript.exe \"{vbsPath}\"",
            "/sc", "once", "/st", "00:00", "/ru", interactiveName, "/rl", "HIGHEST", "/f");
        stopping.ThrowIfCancellationRequested();
        await RunScheduledTaskCommandAsync("/run", "/tn", TaskName);
    }

    private Process? FindWindowsProcess(ServerRun run, bool starting = false)
    {
        if (!File.Exists(run.LauncherPidFile)) return null;
        string data;
        try
        {
            data = File.ReadAllText(run.LauncherPidFile);
        }
        catch (IOException)
        {
            return null;
        }
        if (!data.EndsWith('\n') || !int.TryParse(data, out var pid) || pid <= 0) return null;

        Process? candidate = null;
        try
        {
            candidate = Process.GetProcessById(pid);
            _ = candidate.SafeHandle;
            if (!candidate.HasExited && candidate.StartTime.ToUniversalTime() >= run.LaunchTimeUtc &&
                string.Equals(candidate.MainModule?.FileName, _runtime.PythonExePath, StringComparison.OrdinalIgnoreCase))
            {
                var process = candidate;
                candidate = null;
                return process;
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) when (candidate?.HasExited == true) { }
        catch (System.ComponentModel.Win32Exception) when (candidate?.HasExited == true) { }
        finally
        {
            candidate?.Dispose();
        }
        if (starting)
            throw new InvalidOperationException("The Python launcher exited before the server became ready or could not be identified.");
        return null;
    }

    private async Task<Process> LaunchLinuxAsync(ServerRun run, CancellationToken cancellationToken)
    {
        string display = ":0";
        string uid = "1000";
        string user = "user";

        try
        {
            var timeout = TimeSpan.FromSeconds(3);
            var (_, sessions) = await ChildProcess.RunAsync(new ProcessStartInfo("loginctl", "list-sessions --no-legend"), timeout, cancellationToken);
            var firstSession = sessions.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var sessionId = firstSession?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (sessionId != null)
            {
                var sessionInfo = new ProcessStartInfo("loginctl");
                foreach (var argument in new[] { "show-session", sessionId, "-p", "Name", "-p", "User", "-p", "Display" })
                    sessionInfo.ArgumentList.Add(argument);
                var (_, output) = await ChildProcess.RunAsync(sessionInfo, timeout, cancellationToken);
                foreach (var line in output.Split('\n'))
                {
                    var values = line.Trim().Split('=', 2);
                    if (values.Length != 2 || values[1].Length == 0) continue;
                    if (values[0] == "User") uid = values[1];
                    else if (values[0] == "Name") user = values[1];
                    else if (values[0] == "Display") display = values[1];
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            // Servers without a systemd session use the default display settings.
        }

        var xauth = new[] { $"/run/user/{uid}/xauth", $"/run/user/{uid}/gdm/Xauthority", $"/home/{user}/.Xauthority", "/root/.Xauthority" }
            .FirstOrDefault(File.Exists);
        var info = new ProcessStartInfo(_runtime.PythonExePath)
        {
            Arguments = $"\"{_runtime.ServerScriptPath}\" {run.Arguments} --pid-file \"{run.ServerPidFile}\"",
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_runtime.ServerScriptPath)!
        };
        info.Environment["DISPLAY"] = display;
        if (xauth != null) info.Environment["XAUTHORITY"] = xauth;
        info.Environment["XDG_RUNTIME_DIR"] = $"/run/user/{uid}";
        info.Environment["MARS_SESSION_USER"] = user;

        cancellationToken.ThrowIfCancellationRequested();
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the Python server.");
    }

    private static async Task WaitUntilReadyAsync(Process process, ServerRun run, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException($"The server exited during startup (exit code {process.ExitCode}).");

            if (HasServerPid(run.ServerPidFile, process.Id))
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probe.CancelAfter(TimeSpan.FromSeconds(1));
                using var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await client.ConnectAsync(run.Host, run.Port, probe.Token);
                    return;
                }
                catch (SocketException) { }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            await Task.Delay(250, cancellationToken);
        }
    }

    private static bool HasServerPid(string pidFile, int expectedPid)
    {
        try
        {
            return int.TryParse(File.ReadAllText(pidFile), out var pid) && pid == expectedPid;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task TryGracefulStopAsync(Process process, ServerRun run)
    {
        if (!run.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !(IPAddress.TryParse(run.Host, out var address) && IPAddress.IsLoopback(address))) return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler);
            var uri = new UriBuilder("http", run.Host, run.Port, "/admin/shutdown").Uri;
            using var response = await client.PostAsync(uri, null, deadline.Token);
            if (response.IsSuccessStatusCode)
                await process.WaitForExitAsync(deadline.Token);
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) { }
    }

    internal async Task<string> DumpSchemaAsync(CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo(_runtime.PythonExePath)
            {
                WorkingDirectory = Path.GetDirectoryName(_runtime.ServerScriptPath)!
            };
            startInfo.ArgumentList.Add(_runtime.ServerScriptPath);
            startInfo.ArgumentList.Add("--dump-schema");
            var (exitCode, output) = await ChildProcess.RunAsync(startInfo, TimeSpan.FromSeconds(30), cancellationToken);
            return exitCode == 0 ? output : JsonSerializer.Serialize(new { error = $"Schema export failed (exit code {exitCode})." });
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return JsonSerializer.Serialize(new { error = ex.Message });
        }
    }

    private static async Task RunScheduledTaskCommandAsync(params string[] arguments)
    {
        var info = new ProcessStartInfo("schtasks.exe");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var (exitCode, _) = await ChildProcess.RunAsync(info, TimeSpan.FromSeconds(5));
        if (exitCode != 0)
            throw new InvalidOperationException($"Task Scheduler {arguments[0]} failed (exit code {exitCode}).");
    }

    private static async Task DeleteScheduledTaskAsync(ServerRun run)
    {
        try
        {
            await RunScheduledTaskCommandAsync("/delete", "/tn", TaskName, "/f");
            run.TaskCreated = false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Daemon] Could not remove the server's scheduled task: {ex.Message}");
        }
    }

    public void Dispose() => ShutdownAsync().GetAwaiter().GetResult();
}
