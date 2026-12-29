using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Mars.Shared.Ipc;
using Mars.Shared.Models;

namespace Mars.Daemon.Services;

public class IpcServerWorker : BackgroundService
{
    private readonly PythonManager _pythonManager;
    private readonly ModulesService _modulesService;
    private readonly UpdateService? _updates;
    private readonly string _pipeName;
    private int _commandInProgress;
    private const int MaxConnections = 8;
    private static readonly TimeSpan PipeIoTimeout = TimeSpan.FromSeconds(10);

    public IpcServerWorker(PythonManager pythonManager, ModulesService modulesService)
        : this(pythonManager, modulesService, DaemonPipeClient.PipeName) { }

    internal IpcServerWorker(PythonManager pythonManager, ModulesService modulesService, string pipeName, UpdateService? updates = null)
    {
        _pythonManager = pythonManager;
        _modulesService = modulesService;
        _pipeName = pipeName;
        _updates = updates;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_pythonManager.GetAutostart())
            _pythonManager.StartServer();

        return Parallel.ForEachAsync(Enumerable.Range(0, MaxConnections), new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxConnections,
            CancellationToken = stoppingToken
        }, (_, token) => ServeConnectionsAsync(token));
    }

    private async ValueTask ServeConnectionsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var pipeServer = CreateNamedPipeServer();

            try
            {
                await pipeServer.WaitForConnectionAsync(stoppingToken);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                using var reader = new StreamReader(pipeServer, leaveOpen: true);
                deadline.CancelAfter(PipeIoTimeout);
                var command = await reader.ReadLineAsync(deadline.Token);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                var response = await ProcessCommandAsync(command, pipeServer, stoppingToken);
                deadline.CancelAfter(PipeIoTimeout);
                await pipeServer.WriteAsync(Encoding.UTF8.GetBytes(response + Environment.NewLine), deadline.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex) { Console.Error.WriteLine($"[IPC] {ex.Message}"); }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await base.StopAsync(cancellationToken);
        }
        finally
        {
            await _pythonManager.ShutdownAsync();
        }
    }

    private NamedPipeServerStream CreateNamedPipeServer()
    {
        if (OperatingSystem.IsWindows())
        {
            var pipeSecurity = new PipeSecurity();
            var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            pipeSecurity.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is { } owner)
                pipeSecurity.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(
                _pipeName, PipeDirection.InOut, MaxConnections, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, pipeSecurity);
        }
        else
        {
            var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, MaxConnections, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            try
            {
                var unixSocketPath = Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{_pipeName}");
                if (File.Exists(unixSocketPath))
                {
                    File.SetUnixFileMode(unixSocketPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                        UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
                }
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
    }

    private async Task<string> ProcessCommandAsync(string? rawRequest, NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawRequest))
            return JsonSerializer.Serialize(new IpcResponse { IsSuccess = false, Message = "Empty request" });

        IpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<IpcRequest>(rawRequest);
        }
        catch (JsonException ex)
        {
            return JsonSerializer.Serialize(new IpcResponse { IsSuccess = false, Message = $"Invalid JSON request: {ex.Message}" });
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Command))
            return JsonSerializer.Serialize(new IpcResponse { IsSuccess = false, Message = "Invalid request or missing command" });

        var command = request.Command.ToUpperInvariant();
        // Keep status and stop responsive without overlapping commands that touch module or configuration state.
        bool serialized = command is not ("STATUS" or "STOP" or UpdateCommands.Status or UpdateCommands.Check or UpdateCommands.Apply);
        if (serialized && Interlocked.Exchange(ref _commandInProgress, 1) != 0)
            return JsonSerializer.Serialize(new IpcResponse { IsSuccess = false, Message = "The daemon is busy. Retry the command shortly." });

        IpcResponse response;
        try
        {
            switch (command)
            {
                case "START":
                    response = new IpcResponse { IsSuccess = true, Data = ExecuteStart() };
                    break;
                case "STOP":
                    response = new IpcResponse { IsSuccess = true, Data = ExecuteStop() };
                    break;
                case "STATUS":
                    response = new IpcResponse { IsSuccess = true, Data = GetStatus() };
                    break;
                case UpdateCommands.Check when _updates != null:
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(20));
                        response = new IpcResponse { IsSuccess = true, Data = JsonSerializer.Serialize(await _updates.CheckAsync(deadline.Token)) };
                    }
                    break;
                case UpdateCommands.Status when _updates != null:
                    response = new IpcResponse { IsSuccess = true, Data = JsonSerializer.Serialize(_updates.GetStatus()) };
                    break;
                case UpdateCommands.Apply when _updates != null:
                    if (!UpdatePeer.CanApply(pipe))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Applying updates requires Administrator or root rights." };
                        break;
                    }
                    _updates.Start(request.Payload);
                    response = new IpcResponse { IsSuccess = true, Message = "Update queued." };
                    break;
                case "DUMP-SCHEMA":
                    response = new IpcResponse { IsSuccess = true, Data = await _pythonManager.DumpSchemaAsync(cancellationToken) };
                    break;
                case "GET-MODULES":
                    response = new IpcResponse { IsSuccess = true, Data = JsonSerializer.Serialize(_modulesService.GetModules()) };
                    break;
                case "DELETE-MODULE":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (package name) for deletion" };
                    }
                    else
                    {
                        var success = _modulesService.DeleteModule(request.Payload);
                        response = new IpcResponse { IsSuccess = success, Message = success ? "Module deleted" : "Failed to delete module" };
                    }
                    break;
                case "INSTALL-MODULE":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (JSON array of package names) for installation" };
                    }
                    else
                    {
                        var packageNames = JsonSerializer.Deserialize<List<string>>(request.Payload);
                        if (packageNames == null || packageNames.Count == 0)
                        {
                            response = new IpcResponse { IsSuccess = false, Message = "Invalid or empty package names list" };
                        }
                        else
                        {
                            var success = await _modulesService.InstallModulesAsync(packageNames, cancellationToken);
                            response = new IpcResponse { IsSuccess = success, Message = success ? "Modules installation process finished" : "Failed to install one or more modules" };
                        }
                    }
                    break;
                case "SET-MODULE-STATE":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (ModuleInfo JSON)" };
                    }
                    else
                    {
                        var moduleObj = JsonSerializer.Deserialize<ModuleInfo>(request.Payload);
                        if (moduleObj == null)
                        {
                            response = new IpcResponse { IsSuccess = false, Message = "Invalid ModuleInfo payload" };
                        }
                        else
                        {
                            var success = _modulesService.SetModuleState(moduleObj);
                            response = new IpcResponse { IsSuccess = success, Message = success ? "Module state updated" : "Failed to update module state" };
                        }
                    }
                    break;
                case "SET-HOST":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (IP address) for host" };
                    }
                    else
                    {
                        var success = _pythonManager.UpdateServerConfig("--host", request.Payload);
                        response = new IpcResponse { IsSuccess = success, Message = success ? "Host updated" : "Failed to update host" };
                    }
                    break;
                case "SET-PORT":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (Port) for port" };
                    }
                    else
                    {
                        var success = int.TryParse(request.Payload, out var port) && port is >= 1 and <= 65535 &&
                            _pythonManager.UpdateServerConfig("--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        response = new IpcResponse { IsSuccess = success, Message = success ? "Port updated" : "Failed to update port" };
                    }
                    break;
                case "GET-HOST":
                    response = new IpcResponse { IsSuccess = true, Data = _pythonManager.GetServerConfig("--host", "0.0.0.0") };
                    break;
                case "GET-PORT":
                    response = new IpcResponse { IsSuccess = true, Data = _pythonManager.GetServerConfig("--port", "8000") };
                    break;
                case "GET-LOG-PATH":
                    response = new IpcResponse { IsSuccess = true, Data = _pythonManager.GetLogPath() };
                    break;
                case "GET-AUTOSTART":
                    response = new IpcResponse { IsSuccess = true, Data = _pythonManager.GetAutostart().ToString().ToLowerInvariant() };
                    break;
                case "SET-AUTOSTART":
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        response = new IpcResponse { IsSuccess = false, Message = "Missing payload (true/false)" };
                    }
                    else
                    {
                        var value = request.Payload.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                        var success = _pythonManager.SetAutostart(value);
                        response = new IpcResponse { IsSuccess = success, Message = success ? $"Autostart set to {value}" : "Failed to update autostart" };
                    }
                    break;
                case "SET-PASSWORD":
                    bool pwdSuccess;
                    if (string.IsNullOrWhiteSpace(request.Payload))
                    {
                        pwdSuccess = _pythonManager.RemoveServerConfig("--password");
                        response = new IpcResponse { IsSuccess = pwdSuccess, Message = pwdSuccess ? "Password removed" : "Failed to remove password" };
                    }
                    else
                    {
                        pwdSuccess = _pythonManager.UpdateServerConfig("--password", request.Payload);
                        response = new IpcResponse { IsSuccess = pwdSuccess, Message = pwdSuccess ? "Password updated" : "Failed to update password" };
                    }
                    break;
                default:
                    response = new IpcResponse { IsSuccess = false, Message = "Unknown command" };
                    break;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            response = new IpcResponse { IsSuccess = false, Message = $"Command execution failed: {ex.Message}" };
        }
        finally
        {
            if (serialized) Volatile.Write(ref _commandInProgress, 0);
        }

        return JsonSerializer.Serialize(response);
    }

    private string ExecuteStart()
    {
        _pythonManager.StartServer();
        return GetStatus();
    }

    private string ExecuteStop()
    {
        _pythonManager.StopServer();
        return GetStatus();
    }

    private string GetStatus()
    {
        return JsonSerializer.Serialize(_pythonManager.GetStatus());
    }
}
