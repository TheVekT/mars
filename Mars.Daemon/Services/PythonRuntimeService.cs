using System.Diagnostics;

namespace Mars.Daemon.Services;

/// <summary>
/// Manages the bundled Python runtime: resolves paths, ensures pip is installed,
/// and sets execution permissions on Linux.
/// This service has no knowledge of the server process itself.
/// </summary>
public class PythonRuntimeService
{
    private readonly string _basePath;

    public PythonRuntimeService() : this(AppContext.BaseDirectory) { }

    internal PythonRuntimeService(string basePath) => _basePath = basePath;

    /// <summary>Returns the path to the bundled Python executable.</summary>
    public string PythonExePath =>
        OperatingSystem.IsWindows()
            ? Path.Combine(_basePath, "python-runtime", "win64", "python.exe")
            : Path.Combine(_basePath, "python-runtime", "linux", "bin", "python");

    /// <summary>Returns the path to the server entry script.</summary>
    public string ServerScriptPath => Path.Combine(_basePath, "mars-server", "server.py");

    /// <summary>Ensures the Python executable and its tools have execution permissions on Linux (chmod 755).</summary>
    public void EnsureExecutionPermissions()
    {
        if (OperatingSystem.IsWindows()) return;

        try
        {
            var binDir = Path.Combine(_basePath, "python-runtime", "linux", "bin");
            if (!Directory.Exists(binDir)) return;

            var binaries = new[] { "python", "python3.12", "pip", "pip3", "pip3.12" };

            foreach (var binaryName in binaries)
            {
                var path = Path.Combine(binDir, binaryName);
                if (File.Exists(path))
                {
                    File.SetUnixFileMode(path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Runtime] Warning: failed to set execution permissions: {ex.Message}");
        }
    }

    /// <summary>
    /// Verifies that pip is functional. If not, restores it using the bundled get-pip.py.
    /// Windows-only (Linux bundles always have pip).
    /// </summary>
    public void EnsurePipInstalled()
    {
        if (!OperatingSystem.IsWindows()) return;

        var pythonDir = Path.Combine(_basePath, "python-runtime", "win64");
        var pythonExe = Path.Combine(pythonDir, "python.exe");
        var pipExe = Path.Combine(pythonDir, "Scripts", "pip.exe");
        var getPipScript = Path.Combine(pythonDir, "get-pip.py");

        if (IsPipWorking(pipExe)) return;

        if (!File.Exists(getPipScript))
        {
            Console.WriteLine("[Runtime] Error: get-pip.py was not found — cannot restore pip.");
            return;
        }

        try
        {
            var info = new ProcessStartInfo(pythonExe) { WorkingDirectory = pythonDir };
            info.ArgumentList.Add(getPipScript);
            info.ArgumentList.Add("--no-warn-script-location");
            var (exitCode, _) = ChildProcess.RunAsync(info, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            if (exitCode != 0)
                Console.Error.WriteLine($"[Runtime] pip recovery failed (exit code {exitCode}).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Runtime] Critical pip recovery error: {ex.Message}");
        }
    }

    private static bool IsPipWorking(string pipExe)
    {
        if (!File.Exists(pipExe)) return false;
        try
        {
            var (exitCode, _) = ChildProcess.RunAsync(new ProcessStartInfo(pipExe, "--version"), TimeSpan.FromSeconds(3))
                .GetAwaiter().GetResult();
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
