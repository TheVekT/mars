using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;

namespace Mars.UI.Services;

public enum UpdateSubmission
{
    Accepted,
    Cancelled,
    AuthorizationUnavailable,
    NotInstalled,
    Failed
}

public interface IUpdatePlatform
{
    Task<UpdateSubmission> SubmitAsync(string version, CancellationToken cancellationToken);
    void ShutdownForRestart();
}

internal sealed class UpdatePlatform(
    IClassicDesktopStyleApplicationLifetime desktop,
    IPathsService paths,
    IUpdateClientService ipc) : IUpdatePlatform
{
    private const string Pkexec = "/usr/bin/pkexec";
    private const int WindowsCancelled = 1223;

    internal static bool IsReleaseVersion(string? version) => version is { Length: > 0 and <= 32 } &&
        Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0 && version == parsed.ToString(3);

    public async Task<UpdateSubmission> SubmitAsync(string version, CancellationToken cancellationToken)
    {
        if (!IsReleaseVersion(version)) return UpdateSubmission.Failed;

        var appDirectory = paths.AppDirectory;
        var isWindows = OperatingSystem.IsWindows();
        string executable;
        if (isWindows && InstalledTools.IsWindowsInstall(appDirectory))
            executable = Path.Combine(appDirectory, "mars.exe");
        else if (OperatingSystem.IsLinux() && Path.TrimEndingDirectorySeparator(appDirectory) == "/opt/mars")
            executable = Path.Combine(appDirectory, "mars");
        else
            return UpdateSubmission.NotInstalled;

        if (!File.Exists(executable)) return UpdateSubmission.NotInstalled;

        if (!isWindows && Environment.IsPrivilegedProcess)
            return await ipc.ApplyUpdateAsync(version, cancellationToken)
                ? UpdateSubmission.Accepted : UpdateSubmission.Failed;

        if (!isWindows && !File.Exists(Pkexec)) return UpdateSubmission.AuthorizationUnavailable;

        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? executable : Pkexec,
            WorkingDirectory = appDirectory,
            UseShellExecute = isWindows
        };
        if (isWindows)
        {
            startInfo.Verb = "runas";
        }
        else
        {
            startInfo.ArgumentList.Add("--disable-internal-agent");
            startInfo.ArgumentList.Add(executable);
        }
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add(version);

        try
        {
            using var process = await Task.Run(() => Process.Start(startInfo), cancellationToken);
            if (process is null) return UpdateSubmission.Failed;
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode switch
            {
                0 => UpdateSubmission.Accepted,
                126 when !isWindows => UpdateSubmission.Cancelled,
                127 when !isWindows => UpdateSubmission.AuthorizationUnavailable,
                _ => UpdateSubmission.Failed
            };
        }
        catch (Win32Exception ex) when (isWindows && ex.NativeErrorCode == WindowsCancelled)
        {
            return UpdateSubmission.Cancelled;
        }
        catch (Win32Exception)
        {
            return isWindows ? UpdateSubmission.Failed : UpdateSubmission.AuthorizationUnavailable;
        }
    }

    public void ShutdownForRestart()
    {
        if (OperatingSystem.IsWindows()) desktop.TryShutdown();
    }
}
