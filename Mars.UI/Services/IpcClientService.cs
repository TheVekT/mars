using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mars.Shared.Ipc;
using Mars.Shared.Models;

namespace Mars.UI.Services;

public interface IIpcClientService : IUpdateClientService
{
    Task<DaemonStatus?> GetStatusAsync();
    Task<DaemonStatus?> StartServerAsync();
    Task<DaemonStatus?> StopServerAsync();
    Task<string> DumpSchemaAsync();
    
    Task<List<ModuleInfo>> GetModulesAsync();
    Task<bool> SetModuleStateAsync(ModuleInfo module);
    Task<bool> DeleteModuleAsync(string packageName);
    Task<bool> InstallModuleAsync(IEnumerable<string> packageNames);

    Task<string> GetHostAsync();
    Task<string> GetPortAsync();
    Task<string> GetLogPathAsync();
    Task<bool> GetAutostartAsync();
    Task<bool> SetAutostartAsync(bool enabled);
    Task<bool> SetPasswordAsync(string password);
    Task<bool> SetHostAsync(string host);
    Task<bool> SetPortAsync(string port);
}

public interface IUpdateClientService
{
    Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken cancellationToken);
    Task<UpdateStatus?> GetUpdateStatusAsync(CancellationToken cancellationToken);
    Task<bool> ApplyUpdateAsync(string version, CancellationToken cancellationToken);
}

public class IpcClientService : IIpcClientService
{
    private readonly DaemonPipeClient _pipe = new();

    private async Task<IpcResponse?> SendCommandAsync(string command, string payload = "", CancellationToken cancellationToken = default)
    {
        try
        {
            return await _pipe.SendAsync(new IpcRequest { Command = command, Payload = payload }, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task<DaemonStatus?> GetStatusAsync() => ReadDataAsync<DaemonStatus>("STATUS");

    public Task<DaemonStatus?> StartServerAsync() => ReadDataAsync<DaemonStatus>("START");

    public Task<DaemonStatus?> StopServerAsync() => ReadDataAsync<DaemonStatus>("STOP");

    public Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken cancellationToken) =>
        ReadDataAsync<UpdateCheckResult>(UpdateCommands.Check, cancellationToken);

    public Task<UpdateStatus?> GetUpdateStatusAsync(CancellationToken cancellationToken) =>
        ReadDataAsync<UpdateStatus>(UpdateCommands.Status, cancellationToken);

    public async Task<bool> ApplyUpdateAsync(string version, CancellationToken cancellationToken) =>
        (await SendCommandAsync(UpdateCommands.Apply, version, cancellationToken))?.IsSuccess == true;

    private async Task<T?> ReadDataAsync<T>(string command, CancellationToken cancellationToken = default) where T : class
    {
        var response = await SendCommandAsync(command, cancellationToken: cancellationToken);
        if (response?.IsSuccess != true || string.IsNullOrWhiteSpace(response.Data))
            return null;

        try { return JsonSerializer.Deserialize<T>(response.Data); }
        catch (JsonException) { return null; }
    }

    private async Task<string> ReadStringAsync(string command) =>
        await SendCommandAsync(command) is { IsSuccess: true } response ? response.Data : string.Empty;

    private async Task<bool> WriteAsync(string command, string payload) =>
        (await SendCommandAsync(command, payload))?.IsSuccess == true;

    public Task<string> DumpSchemaAsync() => ReadStringAsync("DUMP-SCHEMA");

    public async Task<List<ModuleInfo>> GetModulesAsync() =>
        await ReadDataAsync<List<ModuleInfo>>("GET-MODULES") ?? [];

    public Task<bool> SetModuleStateAsync(ModuleInfo module) => WriteAsync("SET-MODULE-STATE", JsonSerializer.Serialize(module));
    public Task<bool> DeleteModuleAsync(string packageName) => WriteAsync("DELETE-MODULE", packageName);
    public Task<bool> InstallModuleAsync(IEnumerable<string> packageNames) => WriteAsync("INSTALL-MODULE", JsonSerializer.Serialize(packageNames));

    public Task<string> GetHostAsync() => ReadStringAsync("GET-HOST");
    public Task<string> GetPortAsync() => ReadStringAsync("GET-PORT");
    public Task<string> GetLogPathAsync() => ReadStringAsync("GET-LOG-PATH");

    public async Task<bool> GetAutostartAsync() =>
        string.Equals(await ReadStringAsync("GET-AUTOSTART"), "true", StringComparison.OrdinalIgnoreCase);

    public Task<bool> SetAutostartAsync(bool enabled) => WriteAsync("SET-AUTOSTART", enabled ? "true" : "false");
    public Task<bool> SetPasswordAsync(string password) => WriteAsync("SET-PASSWORD", password);
    public Task<bool> SetHostAsync(string host) => WriteAsync("SET-HOST", host);
    public Task<bool> SetPortAsync(string port) => WriteAsync("SET-PORT", port);
}
