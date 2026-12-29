#if !MARS_LINUX
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Mars.Daemon.Services;

[SupportedOSPlatform("windows")]
internal static class WindowsUpdate
{
    internal const string ServiceName = "MarsDaemon";
    private const string UiExecutable = "Mars App.exe";
    private const string RestartArgument = "--mars-restart-service";
    private static readonly string Current = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static readonly string Shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "MARS.lnk");
    private static readonly HashSet<string> TrustedSids = new(StringComparer.Ordinal)
    {
        "S-1-5-18", "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" // TrustedInstaller
    };

    internal static void RegisterHooks()
    {
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => Install())
            .OnBeforeUpdateFastCallback(_ => StopService())
            .OnAfterUpdateFastCallback(_ => ConfigureAndStart())
            .OnBeforeUninstallFastCallback(_ => Uninstall())
            .Run();
    }

    internal static bool HandleRestart(string[] args)
    {
        if (args is not [RestartArgument]) return false;
        ConfigureAndStart();
        return true;
    }

    internal static UpdateManager? CreateManager()
    {
        if (!Path.GetFileName(Current).Equals("current", StringComparison.OrdinalIgnoreCase)) return null;
        var root = VerifyMachineInstall();
        var locator = VelopackLocator.Current;
        if (!string.Equals(locator.RootAppDir, root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(locator.UpdateExePath, Path.Combine(root, "Update.exe"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(locator.PackagesDir, Path.Combine(root, "packages"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Velopack updater and cache must remain inside the machine install.");
        AssertProtected(new DirectoryInfo(locator.PackagesDir!));
        return new UpdateManager(new GithubSource(LinuxRelease.Repository, null, false), locator: locator);
    }

    internal static async Task WaitForDesktopExitAsync(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        var until = Stopwatch.StartNew();
        while (true)
        {
            var windows = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(UiExecutable));
            foreach (var process in windows) process.Dispose();
            if (windows.Length == 0) return;
            if (until.Elapsed > TimeSpan.FromSeconds(20))
                throw new InvalidOperationException("Close all MARS windows and retry the update.");
            await Task.Delay(500, token);
        }
    }

    internal static void Apply(UpdateManager manager, UpdateInfo update) =>
        manager.WaitExitThenApplyUpdates(update.TargetFullRelease, silent: true, restart: true, restartArgs: [RestartArgument]);

    private static string VerifyMachineInstall()
    {
        if (!Environment.IsPrivilegedProcess) throw new UnauthorizedAccessException("Administrator rights are required.");
        var programFiles = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var root = Path.GetDirectoryName(Current)!;
        if (programFiles.Length == 0 || !root.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MARS must be installed under Program Files for everyone.");
        for (var dir = new DirectoryInfo(Current); dir != null; dir = dir.Parent)
        {
            AssertProtected(dir);
            if (dir.FullName.Equals(programFiles, StringComparison.OrdinalIgnoreCase)) break;
        }
        AssertProtected(new FileInfo(Path.Combine(root, "Update.exe")));
        return root;
    }

    private static void AssertProtected(FileSystemInfo item)
    {
        if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Missing or redirected MARS install path: {item.FullName}");
        FileSystemSecurity security = item is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        const FileSystemRights modify = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (!TrustedSids.Contains(security.GetOwner(typeof(SecurityIdentifier))!.Value) ||
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                ((rule.FileSystemRights & modify) != 0 || ((uint)rule.FileSystemRights & 0x50000000) != 0) &&
                !TrustedSids.Contains(rule.IdentityReference.Value)))
            throw new UnauthorizedAccessException($"MARS install path is not protected: {item.FullName}");
    }

    private static void Install()
    {
        VerifyMachineInstall();
        StopService();
        SetSystemPath(add: true);
        CreateUiShortcut();
        ConfigureAndStart();
    }

    private static void Uninstall()
    {
        VerifyMachineInstall();
        // An old uninstall must not remove a service whose image was moved to another install.
        using var serviceKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        if (string.Equals(serviceKey?.GetValue("ImagePath") as string, ServiceImage(), StringComparison.OrdinalIgnoreCase))
        {
            StopService();
            RunSc("delete", ServiceName);
            File.Delete(Shortcut);
        }
        SetSystemPath(add: false);
    }

    private static string ServiceImage() => $"\"{Path.Combine(Current, "Mars.Daemon.exe")}\"";

    private static void ConfigureAndStart()
    {
        VerifyMachineInstall();
        using var serviceKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        RunSc(serviceKey is null ? "create" : "config", ServiceName, "binPath=", ServiceImage(),
            "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "MARS Background Daemon");
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
    }

    private static void StopService()
    {
        VerifyMachineInstall();
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        if (key == null) return;
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
    }

    private static void RunSc(params string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        UpdateProcess.RunAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, deadline.Token).GetAwaiter().GetResult();
    }

    private static void SetSystemPath(bool add)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", writable: true)
            ?? throw new IOException("Could not open the system environment registry key.");
        string path = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var entries = path.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(entry => !string.Equals(
            Path.TrimEndingDirectorySeparator(entry.Trim().Trim('"')), Current, StringComparison.OrdinalIgnoreCase)).ToList();
        if (add) entries.Insert(0, Current);
        key.SetValue("Path", string.Join(';', entries), RegistryValueKind.ExpandString);
        _ = SendMessageTimeout(new IntPtr(0xffff), 0x001a, IntPtr.Zero, "Environment", 2, 1000, out _);
    }

    private static void CreateUiShortcut()
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Shell is unavailable.");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(Shortcut);
            try
            {
                link.TargetPath = Path.Combine(Current, UiExecutable);
                link.WorkingDirectory = Current;
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);
}
#endif
