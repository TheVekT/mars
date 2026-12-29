namespace Mars.Daemon.Services;

public class PythonRuntimeService
{
    private readonly string _basePath;

    public PythonRuntimeService(MarsPaths paths) : this(paths.AppBase) { }

    internal PythonRuntimeService(string basePath) => _basePath = basePath;

    public string PythonExePath =>
        OperatingSystem.IsWindows()
            ? Path.Combine(_basePath, "python-runtime", "win64", "python.exe")
            : Path.Combine(_basePath, "python-runtime", "linux", "bin", "python");

    public string ServerScriptPath => Path.Combine(_basePath, "mars-server", "server.py");
}
