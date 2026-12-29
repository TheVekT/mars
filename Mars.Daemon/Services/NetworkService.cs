using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mars.Daemon.Services;

public class NetworkService
{
    private readonly DaemonConfigService _config;

    public NetworkService(DaemonConfigService config)
    {
        _config = config;
    }

    public void ConfigureFirewall()
    {
        var portStr = _config.GetPythonArg("--port", "8000");
        if (!int.TryParse(portStr, out int port) || port is < 1 or > 65535)
        {
            Console.WriteLine($"[Network] Invalid port configured: {portStr}");
            return;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            ConfigureWindowsFirewall(port);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            ConfigureLinuxFirewall(port);
        }
        else
        {
            Console.WriteLine($"[Network] Firewall configuration is not supported on {RuntimeInformation.OSDescription}");
        }
    }

    private void ConfigureWindowsFirewall(int port)
    {
        string ruleName = $"MARS Server Port {port}";

        if (RunCommand("netsh", $"advfirewall firewall show rule name=\"{ruleName}\"") == 0)
            return;

        string args = $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol=TCP localport={port} profile=any description=\"Allow inbound traffic for MARS Server\"";
        int exitCode = RunCommand("netsh", args);
        if (exitCode != 0)
            Console.Error.WriteLine($"[Network] Failed to add firewall rule (exit code {exitCode}).");
    }

    private void ConfigureLinuxFirewall(int port)
    {
        if (HasCommand("ufw"))
        {
            if (GetCommandOutput("ufw", "status").Contains("Status: active"))
                RunCommand("ufw", $"allow {port}/tcp");
        }
        else if (HasCommand("firewall-cmd"))
        {
            RunCommand("firewall-cmd", $"--permanent --add-port={port}/tcp");
            RunCommand("firewall-cmd", "--reload");
        }
        else
        {
            Console.WriteLine("[Network] No supported firewall manager (ufw, firewalld) found. Please open port manually.");
        }
    }

    private static int RunCommand(string command, string args) => ExecuteCommand(command, args).ExitCode;

    private static string GetCommandOutput(string command, string args) => ExecuteCommand(command, args).Output;

    private static bool HasCommand(string command) => RunCommand(OperatingSystem.IsWindows() ? "where" : "which", command) == 0;

    private static (int ExitCode, string Output) ExecuteCommand(string command, string args)
    {
        try
        {
            return ChildProcess.RunAsync(new ProcessStartInfo(command, args), TimeSpan.FromSeconds(15))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Network] Error running {command}: {ex.Message}");
            return (-1, string.Empty);
        }
    }
}
