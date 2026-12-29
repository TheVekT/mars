using System.Text;
using System.Text.Json;
using Mars.Shared.Ipc;
using Mars.Shared.Models;

namespace Mars.CLI;

internal static class Program
{
    private static readonly DaemonPipeClient Pipe = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            ShowHelp();
            return 0;
        }

        try
        {
            switch (args[0].ToLowerInvariant())
            {
                case "--start":
                    await PrintStatusAsync("START");
                    break;
                case "--stop":
                    await PrintStatusAsync("STOP");
                    break;
                case "--status":
                    await PrintStatusAsync("STATUS");
                    break;
                case "--schema":
                    Console.WriteLine((await SendAsync("DUMP-SCHEMA")).Data);
                    break;
                case "--check-update":
                    var update = JsonSerializer.Deserialize<UpdateCheckResult>((await SendAsync(UpdateCommands.Check)).Data)
                        ?? throw new JsonException("The daemon returned no update check result.");
                    Console.WriteLine(update.AvailableVersion is { } version ? $"Update available: v{version}" : "No update available.");
                    break;
                case "--apply-update":
                    await PrintMessageAsync(UpdateCommands.Apply, RequireArgument(args, "available version (without v)"));
                    break;
                case "--update-status":
                    var status = JsonSerializer.Deserialize<UpdateStatus>((await SendAsync(UpdateCommands.Status)).Data)
                        ?? throw new JsonException("The daemon returned no update status.");
                    Console.WriteLine($"{status.State}{(status.Version is { } target ? $" v{target}" : "")}{(status.Progress is { } percent ? $" ({percent}%)" : "")}");
                    if (!string.IsNullOrWhiteSpace(status.Message)) Console.WriteLine(status.Message);
                    if (status.State == "Failed") return 1;
                    break;
                case "--modules":
                    await PrintModulesAsync();
                    break;
                case "--enable-module":
                    await SetModuleStateAsync(RequireArgument(args, "package name"), false);
                    break;
                case "--disable-module":
                    await SetModuleStateAsync(RequireArgument(args, "package name"), true);
                    break;
                case "--delete-module":
                    await PrintMessageAsync("DELETE-MODULE", RequireArgument(args, "package name"));
                    break;
                case "--install-module":
                    RequireArgument(args, "package name");
                    await PrintMessageAsync("INSTALL-MODULE", JsonSerializer.Serialize(args[1..]));
                    break;
                case "--get-host":
                case "--get-port":
                case "--get-autostart":
                    Console.WriteLine((await SendAsync(args[0][2..].ToUpperInvariant())).Data);
                    break;
                case "--set-host":
                    await PrintMessageAsync("SET-HOST", RequireArgument(args, "host address"));
                    break;
                case "--set-port":
                    await PrintMessageAsync("SET-PORT", RequireArgument(args, "port number"));
                    break;
                case "--set-autostart":
                    await PrintMessageAsync("SET-AUTOSTART", RequireArgument(args, "true or false"));
                    break;
                case "--set-password":
                    await PrintMessageAsync("SET-PASSWORD", args.Length > 1 ? args[1] : string.Empty);
                    break;
                default:
                    throw new ArgumentException($"Unknown command: {args[0]}. Use --help for available commands.");
            }

            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (TimeoutException ex)
        {
            Console.Error.WriteLine($"Mars.Daemon timed out. Check that the service is running. {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<IpcResponse> SendAsync(string command, string payload = "")
    {
        var response = await Pipe.SendAsync(new IpcRequest { Command = command, Payload = payload });
        return response.IsSuccess ? response : throw new InvalidOperationException(response.Message);
    }

    private static async Task PrintMessageAsync(string command, string payload) =>
        Console.WriteLine((await SendAsync(command, payload)).Message);

    private static async Task PrintStatusAsync(string command)
    {
        var response = await SendAsync(command);
        var status = JsonSerializer.Deserialize<DaemonStatus>(response.Data)
            ?? throw new JsonException("The daemon returned no status.");
        Console.WriteLine($"Process status: {(status.IsRunning ? "Running" : "Stopped")}");
        Console.WriteLine($"Current state: {status.State}");
        if (!string.IsNullOrWhiteSpace(status.LastError))
            Console.WriteLine($"Last error: {status.LastError}");
    }

    private static async Task<List<ModuleInfo>> GetModulesAsync() =>
        JsonSerializer.Deserialize<List<ModuleInfo>>((await SendAsync("GET-MODULES")).Data) ?? [];

    private static async Task PrintModulesAsync()
    {
        var modules = await GetModulesAsync();
        if (modules.Count == 0)
        {
            Console.WriteLine("No modules found.");
            return;
        }

        Console.WriteLine($"{"Module Name",-30} {"Package",-20} Status");
        foreach (var module in modules)
            Console.WriteLine($"{module.Name,-30} {module.PackageName,-20} {(module.IsDisabled ? "Disabled" : "Enabled")}");
    }

    private static async Task SetModuleStateAsync(string packageName, bool disabled)
    {
        var module = (await GetModulesAsync()).Find(m =>
            string.Equals(m.PackageName, packageName, StringComparison.OrdinalIgnoreCase));
        if (module is null)
            throw new InvalidOperationException($"Module '{packageName}' not found.");

        var state = disabled ? "disabled" : "enabled";
        if (module.IsDisabled == disabled)
        {
            Console.WriteLine($"Module '{packageName}' is already {state}.");
            return;
        }

        module.IsDisabled = disabled;
        await SendAsync("SET-MODULE-STATE", JsonSerializer.Serialize(module));
        Console.WriteLine($"Module '{packageName}' {state}.");
    }

    private static string RequireArgument(string[] args, string description) =>
        args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
            ? args[1]
            : throw new ArgumentException($"{args[0]} requires {description}.");

    private static void ShowHelp() => Console.WriteLine("""
        Usage: mars <command>

        --start                                   Start the Python server
        --stop                                    Stop the Python server
        --status                                  Show the current server state
        --schema                                  Print the server module JSON schema
        --check-update                            Check for a new release
        --apply-update <version>                  Install the specified release (Administrator/root)
        --update-status                           Show update progress
        --modules                                 List installed modules
        --enable-module <package>                 Enable a module
        --disable-module <package>                Disable a module
        --delete-module <package>                 Delete a module
        --install-module <package> [package ...]  Install modules
        --get-host / --set-host <address>          Read or set the bind address
        --get-port / --set-port <port>             Read or set the bind port
        --get-autostart / --set-autostart <bool>  Read or set server autostart
        --set-password [password]                 Set or remove the server password
        """);
}
