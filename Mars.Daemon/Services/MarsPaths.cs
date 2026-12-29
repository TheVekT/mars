using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Mars.Daemon.Services;

public sealed class MarsPaths
{
    private const UnixFileMode MachineMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
    private const string MigrationMarker = ".legacy-imported";

    private MarsPaths(string appBase, string root, bool isMachine = false)
    {
        AppBase = Path.GetFullPath(appBase);
        Root = Path.GetFullPath(root);
        IsMachine = isMachine;
    }

    internal bool IsMachine { get; }
    public string AppBase { get; }
    public string Root { get; }
    public string ServerDirectory => Path.Combine(AppBase, "mars-server");
    public string BuiltInModules => Path.Combine(ServerDirectory, "builtin-modules");
    public string Modules => Path.Combine(Root, "modules");
    public string SitePackages => Path.Combine(Root, "site-packages");
    public string Config => Path.Combine(Root, "server.conf");
    public string Logs => Path.Combine(Root, "logs");
    public string Log => Path.Combine(Logs, "server.log");
    public string Runtime => Path.Combine(Root, "runtime");

    public static MarsPaths CreateMachine(string appBase)
    {
        var paths = new MarsPaths(appBase, GetMachineRoot(), isMachine: true);
        ValidateAncestors(paths.Root);
        paths.Initialize(machine: true);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        paths.MigrateLegacy(Path.Combine(localAppData, "MarsApp", "server.conf"), machine: true,
            OperatingSystem.IsWindows() && Path.IsPathFullyQualified(programFiles)
                ? Path.Combine(programFiles, "MARS", "mars-server") : null);
        return paths;
    }

    public static MarsPaths OpenMachine()
    {
        var paths = new MarsPaths(AppContext.BaseDirectory, GetMachineRoot(), isMachine: true);
        ValidateAncestors(paths.Root);
        ValidateEntry(paths.Root, ancestor: false);
        if (!Directory.Exists(paths.Root) || (OperatingSystem.IsLinux() &&
            (File.GetUnixFileMode(paths.Root) & ~MachineMode) != 0))
            throw new IOException($"Invalid MARS machine data directory '{paths.Root}'.");
        return paths;
    }

    private static string GetMachineRoot()
    {
        if (!Environment.IsPrivilegedProcess)
            throw new UnauthorizedAccessException("Machine data requires an elevated daemon.");
        var root = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MARS")
            : "/var/lib/mars";
        if (!Path.IsPathFullyQualified(root))
            throw new IOException("Cannot resolve the MARS machine data directory.");
        return root;
    }

    public static MarsPaths CreateLocal(string appBase, string dataRoot)
    {
        var paths = new MarsPaths(appBase, dataRoot);
        paths.Initialize(machine: false);
        return paths;
    }

    private void Initialize(bool machine)
    {
        CreateDirectory(Root, machine);
        if (machine) ValidateTree(Root);
        foreach (var path in new[] { Modules, SitePackages, Logs, Runtime })
            CreateDirectory(path, machine, allowRead: path == Logs);
        foreach (var path in new[] { Config, Log, Path.Combine(Root, MigrationMarker) })
            if (Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                throw new IOException($"Expected a regular file at '{path}'.");
    }

    private static void CreateDirectory(string path, bool machine, bool allowRead = false)
    {
        if (!machine)
            Directory.CreateDirectory(path);
        else if (OperatingSystem.IsWindows())
        {
            if (!Exists(path))
            {
                using var identity = WindowsIdentity.GetCurrent();
                var owner = identity.IsSystem ? "SY" : "BA";
                var security = new DirectorySecurity();
                var userRights = allowRead ? "(A;OICI;0x1200a9;;;BU)" : "";
                security.SetSecurityDescriptorSddlForm($"O:{owner}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA){userRights}");
                new DirectoryInfo(path).Create(security);
            }
            ValidateEntry(path, ancestor: false);
            if (!Directory.Exists(path)) throw new IOException($"Expected a directory at '{path}'.");
        }
        else if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path, MachineMode);
            ValidateEntry(path, ancestor: false);
            if (!Directory.Exists(path) || (File.GetUnixFileMode(path) & ~MachineMode) != 0)
                throw new IOException($"Machine data directory '{path}' must be mode 0750 or stricter.");
        }
        else throw new PlatformNotSupportedException();
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void ValidateAncestors(string path)
    {
        var ancestors = new Stack<DirectoryInfo>();
        for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
            ancestors.Push(parent);
        foreach (var parent in ancestors)
            ValidateEntry(parent.FullName, ancestor: true);
    }

    private static void ValidateTree(string path)
    {
        ValidateEntry(path, ancestor: false);
        if (!Directory.Exists(path)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            ValidateTree(entry);
    }

    private static void ValidateEntry(string path, bool ancestor)
    {
        if (OperatingSystem.IsWindows() && IsTrustedWindowsPath(path, ancestor)) return;
        const uint requiredStats = 0xf; // type, mode, nlink, uid
        if (OperatingSystem.IsLinux() && Statx(-100, path, 0x100, requiredStats, out var stat) == 0 &&
            (stat.Mask & requiredStats) == requiredStats && stat.Owner == 0 && (stat.Mode & 0x12) == 0 &&
            ((stat.Mode & 0xf000) == 0x4000 || (!ancestor && stat.Links == 1 && (stat.Mode & 0xf000) == 0x8000)))
            return;
        throw new IOException($"Unsafe MARS data path '{path}'. A privileged owner and non-writable, non-linked path are required.");
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedWindowsPath(string path, bool ancestor)
    {
        // Inspect the opened entry itself; never follow a reparse point when checking its ACL.
        using var handle = CreateFile(path, 0x20080, 0x3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new IOException($"Cannot validate MARS data path '{path}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        var attributes = (FileAttributes)info.Attributes;
        var isDirectory = attributes.HasFlag(FileAttributes.Directory);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || (ancestor ? !isDirectory : !isDirectory && info.Links != 1))
            return false;
        var error = GetSecurityInfo(handle, 1, 5, out _, IntPtr.Zero, out _, IntPtr.Zero, out var raw);
        if (error != 0)
            throw new IOException($"Cannot read MARS path permissions '{path}'.", new Win32Exception(error));
        RawSecurityDescriptor descriptor;
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(raw)];
            Marshal.Copy(raw, bytes, 0, bytes.Length);
            descriptor = new RawSecurityDescriptor(bytes, 0);
        }
        finally { LocalFree(raw); }
        if (descriptor.Owner == null || !IsTrustedSid(descriptor.Owner) || descriptor.DiscretionaryAcl == null)
            return false;

        // Ancestors may permit creation of siblings (the default ProgramData ACL does).
        const int replaceAncestorChild = 0x10000000 | (int)(FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
        const int readOnly = unchecked((int)0xa0000000) | (int)FileSystemRights.ReadAndExecute | (int)FileSystemRights.Synchronize;
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is not CommonAce common || common.IsCallback) return false;
            if (common.AceQualifier == AceQualifier.AccessAllowed && !IsTrustedSid(common.SecurityIdentifier) &&
                (common.AccessMask & (ancestor ? replaceAncestorChild : ~readOnly)) != 0)
                return false;
        }
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedSid(SecurityIdentifier sid) => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, int access, int sharing, IntPtr security,
        int disposition, int flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInfo info);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(0)] public uint Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("advapi32")]
    private static extern int GetSecurityInfo(SafeFileHandle handle, int objectType, int securityInfo, out IntPtr owner,
        IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStat stat);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
    }

    internal void MigrateLegacy(string legacyConfig, bool machine = false, string? legacyServer = null)
    {
        var marker = Path.Combine(Root, MigrationMarker);
        if (File.Exists(marker)) return;
        if (CanMigrate(legacyConfig, machine)) CopyFile(legacyConfig, Config);
        foreach (var server in new[] { legacyServer, ServerDirectory }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var legacyLog = Path.Combine(server, "server.log");
            if (CanMigrate(legacyLog, machine)) CopyFile(legacyLog, Log);
            CopyLegacyDirectory(Path.Combine(server, "logs"), Logs, machine, wholeDirectories: false);
            CopyLegacyDirectory(Path.Combine(server, "modules"), Modules, machine, wholeDirectories: true);
        }
        using var completed = new FileStream(marker, FileMode.CreateNew);
    }

    private static bool CanMigrate(string source, bool machine, bool tree = false)
    {
        try
        {
            if (!Exists(source)) return false;
            if (machine)
            {
                ValidateAncestors(source);
                if (tree) ValidateTree(source);
                else ValidateEntry(source, ancestor: Directory.Exists(source));
            }
            return !File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[MARS] Skipping unsafe legacy data: {ex.Message}");
            return false;
        }
    }

    private void CopyLegacyDirectory(string source, string destination, bool machine, bool wholeDirectories)
    {
        if (!Directory.Exists(source) || !CanMigrate(source, machine)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(entry));
            if (!Directory.Exists(entry))
            {
                if (!wholeDirectories && CanMigrate(entry, machine)) CopyFile(entry, target);
                continue;
            }
            if (wholeDirectories)
            {
                if (Path.GetFileName(entry).StartsWith("__") || Exists(target) || !CanMigrate(entry, machine, tree: true)) continue;
                var staged = Path.Combine(Runtime, $"migration-{Guid.NewGuid():N}");
                try
                {
                    CreateDirectory(staged, machine);
                    CopyLegacyDirectory(entry, staged, machine, wholeDirectories: false);
                    Directory.Move(staged, target);
                }
                finally
                {
                    if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
                }
            }
            else if ((!Exists(target) || Directory.Exists(target)) && CanMigrate(entry, machine))
            {
                CreateDirectory(target, machine, allowRead: destination == Logs || destination.StartsWith(Logs + Path.DirectorySeparatorChar));
                CopyLegacyDirectory(entry, target, machine, wholeDirectories: false);
            }
        }
    }

    private static void CopyFile(string source, string destination)
    {
        if (Exists(destination) || !File.Exists(source)) return;
        var staged = destination + $".migration-{Guid.NewGuid():N}";
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
                input.CopyTo(output);
            File.Move(staged, destination);
        }
        finally { File.Delete(staged); }
    }
}
