using System;
using System.IO;

namespace Mars.UI.Services;

internal static class InstalledTools
{
    internal static bool IsWindowsInstall(string appDirectory)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return programFiles.Length != 0 && string.Equals(
            Path.TrimEndingDirectorySeparator(appDirectory), Path.Combine(programFiles, "MARS", "current"),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static string MediaExecutable(string name) =>
        OperatingSystem.IsWindows() && IsWindowsInstall(AppContext.BaseDirectory)
            ? Path.Combine(AppContext.BaseDirectory, name + ".exe")
            : name;
}
