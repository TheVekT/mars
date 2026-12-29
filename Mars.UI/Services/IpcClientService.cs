using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Mars.Shared.Ipc;
using Mars.Shared.Models;

namespace Mars.UI.Services;

public interface IIpcClientService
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

public class IpcClientService : IIpcClientService
{
    private readonly DaemonPipeClient _pipe = new();

    private async Task<IpcResponse?> SendCommandAsync(string command, string payload = "")
    {
        try
        {
            return await _pipe.SendAsync(new IpcRequest { Command = command, Payload = payload });
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task<DaemonStatus?> GetStatusAsync() => ReadDataAsync<DaemonStatus>("STATUS");

    public Task<DaemonStatus?> StartServerAsync() => ReadDataAsync<DaemonStatus>("START");

    public Task<DaemonStatus?> StopServerAsync() => ReadDataAsync<DaemonStatus>("STOP");

    private async Task<T?> ReadDataAsync<T>(string command) where T : class
    {
        var response = await SendCommandAsync(command);
        if (response?.IsSuccess != true || string.IsNullOrWhiteSpace(response.Data))
            return null;

        try { return JsonSerializer.Deserialize<T>(response.Data); }
        catch (JsonException) { return null; }
    }

    public async Task<string> DumpSchemaAsync()
    {
        var response = await SendCommandAsync("DUMP-SCHEMA");
        return response != null && response.IsSuccess ? response.Data : string.Empty;
    }

    public async Task<List<ModuleInfo>> GetModulesAsync() =>
        await ReadDataAsync<List<ModuleInfo>>("GET-MODULES") ?? [];

    public async Task<bool> SetModuleStateAsync(ModuleInfo module)
    {
        var payload = JsonSerializer.Serialize(module);
        var response = await SendCommandAsync("SET-MODULE-STATE", payload);
        return response != null && response.IsSuccess;
    }

    public async Task<bool> DeleteModuleAsync(string packageName)
    {
        var response = await SendCommandAsync("DELETE-MODULE", packageName);
        return response != null && response.IsSuccess;
    }

    public async Task<bool> InstallModuleAsync(IEnumerable<string> packageNames)
    {
        var payload = JsonSerializer.Serialize(packageNames);
        var response = await SendCommandAsync("INSTALL-MODULE", payload);
        return response != null && response.IsSuccess;
    }

    public async Task<string> GetHostAsync()
    {
        var response = await SendCommandAsync("GET-HOST");
        return response != null && response.IsSuccess ? response.Data : string.Empty;
    }

    public async Task<string> GetPortAsync()
    {
        var response = await SendCommandAsync("GET-PORT");
        return response != null && response.IsSuccess ? response.Data : string.Empty;
    }

    public async Task<string> GetLogPathAsync()
    {
        var response = await SendCommandAsync("GET-LOG-PATH");
        return response != null && response.IsSuccess ? response.Data : string.Empty;
    }

    public async Task<bool> GetAutostartAsync()
    {
        var response = await SendCommandAsync("GET-AUTOSTART");
        return response != null && response.IsSuccess &&
               string.Equals(response.Data, "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> SetAutostartAsync(bool enabled)
    {
        var response = await SendCommandAsync("SET-AUTOSTART", enabled ? "true" : "false");
        return response != null && response.IsSuccess;
    }

    public async Task<bool> SetPasswordAsync(string password)
    {
        var response = await SendCommandAsync("SET-PASSWORD", password);
        return response != null && response.IsSuccess;
    }

    public async Task<bool> SetHostAsync(string host)
    {
        var response = await SendCommandAsync("SET-HOST", host);
        return response != null && response.IsSuccess;
    }

    public async Task<bool> SetPortAsync(string port)
    {
        var response = await SendCommandAsync("SET-PORT", port);
        return response != null && response.IsSuccess;
    }
}
