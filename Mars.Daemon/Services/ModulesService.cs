using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mars.Shared.Models;

namespace Mars.Daemon.Services;

public class ModulesService
{
    private const string StagingPrefix = "__mars-install-";
    private static readonly HttpClient Marketplace = new();
    private readonly DaemonConfigService _config;
    private readonly HttpClient _marketplace;

    public ModulesService(DaemonConfigService config) : this(config, Marketplace) { }

    internal ModulesService(DaemonConfigService config, HttpClient marketplace)
    {
        _config = config;
        _marketplace = marketplace;
    }

    public List<ModuleInfo> GetModules()
    {
        var modules = new List<ModuleInfo>();
        var disabledModules = GetDisabledModules();
        foreach (var dir in GetModuleDirectories())
        {
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath)) continue;

            try
            {
                var manifestContent = File.ReadAllText(manifestPath);
                var moduleInfo = JsonSerializer.Deserialize<ModuleInfo>(manifestContent);
                
                if (moduleInfo != null)
                {
                    moduleInfo.PackageName = Path.GetFileName(dir);
                    moduleInfo.IsDisabled = disabledModules.Contains(moduleInfo.PackageName);
                    modules.Add(moduleInfo);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ModulesService] Failed to read manifest for {dir}: {ex.Message}");
            }
        }

        return modules;
    }

    private IEnumerable<string> GetModuleDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { _config.Paths.BuiltInModules, _config.ModulesDirectory })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(directory);
                if (!name.StartsWith("__") && File.Exists(Path.Combine(directory, "__init__.py")) && seen.Add(name))
                    yield return directory;
            }
        }
    }

    private bool IsBuiltIn(string packageName) => Directory.Exists(_config.Paths.BuiltInModules) &&
        Directory.EnumerateDirectories(_config.Paths.BuiltInModules).Any(directory =>
            packageName.Equals(Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(directory, "__init__.py")));

    public bool DeleteModule(string packageName)
    {
        if (!IsPackageName(packageName))
        {
            Console.Error.WriteLine("[ModulesService] Invalid package name for deletion.");
            return false;
        }

        if (IsBuiltIn(packageName)) return false;
        var modulePath = Path.Combine(_config.ModulesDirectory, packageName);

        if (!Directory.Exists(modulePath))
        {
            Console.WriteLine($"[ModulesService] Module {packageName} does not exist.");
            return false;
        }

        try
        {
            Directory.Delete(modulePath, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModulesService] Failed to delete module {packageName}: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> InstallModulesAsync(IEnumerable<string> packageNames, CancellationToken cancellationToken = default)
    {
        var packagesToInstall = packageNames.ToList();
        if (packagesToInstall.Count == 0)
            return true;

        const string repoZipUrl = "https://github.com/TheVekT/mars-hub/archive/refs/heads/main.zip";
        var workspace = Path.Combine(_config.Paths.Runtime, $"marketplace-{Guid.NewGuid():N}");
        var tempZipPath = Path.Combine(workspace, "modules.zip");
        var tempExtractPath = Path.Combine(workspace, "extracted");

        bool allSuccess = true;

        try
        {
            Directory.CreateDirectory(workspace);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(_marketplace.Timeout);
                await using var source = await _marketplace.GetStreamAsync(repoZipUrl, deadline.Token);
                await using var destination = File.Create(tempZipPath);
                await source.CopyToAsync(destination, deadline.Token);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ZipFile.ExtractToDirectory(tempZipPath, tempExtractPath);

            var extractedModulesDir = Path.Combine(tempExtractPath, "mars-hub-main", "modules");
            if (!Directory.Exists(extractedModulesDir))
            {
                Console.WriteLine("[ModulesService] Expected modules directory not found in the extracted archive.");
                return false;
            }

            foreach (var packageName in packagesToInstall)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsPackageName(packageName))
                {
                    Console.WriteLine($"[ModulesService] Invalid package name: {packageName}");
                    allSuccess = false;
                    continue;
                }

                if (IsBuiltIn(packageName))
                {
                    Console.Error.WriteLine($"[ModulesService] Module '{packageName}' is bundled and cannot be replaced.");
                    allSuccess = false;
                    continue;
                }

                var sourceModuleDir = Path.Combine(extractedModulesDir, packageName);
                if (!Directory.Exists(sourceModuleDir))
                {
                    Console.WriteLine($"[ModulesService] Module '{packageName}' not found in the marketplace archive.");
                    allSuccess = false;
                    continue;
                }

                var targetModuleDir = Path.Combine(_config.ModulesDirectory, packageName);

                try
                {
                    ReplaceModule(sourceModuleDir, targetModuleDir, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Console.WriteLine($"[ModulesService] Failed to install module '{packageName}': {ex.Message}");
                    allSuccess = false;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"[ModulesService] Error during module installation process: {ex.Message}");
            allSuccess = false;
        }
        finally
        {
            DeleteWorkspace(workspace);
        }

        return allSuccess;
    }

    private static bool IsPackageName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.StartsWith("__", StringComparison.Ordinal) &&
        !name.Contains("..") && !name.Contains('\\') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    internal static void ReplaceModule(string source, string target, CancellationToken cancellationToken)
    {
        var workspace = Path.Combine(Path.GetDirectoryName(target)!, StagingPrefix + Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(workspace, "new");
        var backup = Path.Combine(workspace, "previous");
        bool preserveBackup = false;
        try
        {
            CopyDirectory(source, staged, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
            {
                Directory.Move(target, backup);
                preserveBackup = true;
            }

            try
            {
                Directory.Move(staged, target);
            }
            catch when (preserveBackup)
            {
                Directory.Move(backup, target);
                preserveBackup = false;
                throw;
            }

            preserveBackup = false;
        }
        finally
        {
            if (preserveBackup)
                Console.Error.WriteLine($"[ModulesService] Could not restore the previous module. Backup retained at '{backup}'.");
            else
                DeleteWorkspace(workspace);
        }
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)), cancellationToken);
    }

    private static void DeleteWorkspace(string workspace)
    {
        try
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[ModulesService] Could not remove '{workspace}': {ex.Message}");
        }
    }

    public void DisableIncompatibleModules()
    {
        var allModules = GetModules();
        var currentPlatform = GetCurrentPlatformName();

        foreach (var module in allModules)
        {
            if (module.Compatibility == null || !module.Compatibility.Any())
                continue;

            bool isCompatible = module.Compatibility.Any(p => p.Equals(currentPlatform, StringComparison.OrdinalIgnoreCase) || p.Equals("all", StringComparison.OrdinalIgnoreCase));
            
            if (!isCompatible && !module.IsDisabled)
            {
                Console.WriteLine($"[ModulesService] Module '{module.PackageName}' is incompatible with {currentPlatform}. Automatically disabling it.");
                module.IsDisabled = true;
                SetModuleState(module);
            }
        }
    }

    private string GetCurrentPlatformName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macos";
        return "unknown";
    }

    private HashSet<string> GetDisabledModules()
    {
        try
        {
            var arguments = _config.GetPythonArgs();
            var disabled = DaemonConfigService.ReadPythonArgValues(arguments, "--disabled-modules") ?? [];
            return new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"[ModulesService] Failed to read disabled modules: {ex.GetType().Name}");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }


    public bool SetModuleState(ModuleInfo moduleInfo)
    {
        if (moduleInfo == null || !IsPackageName(moduleInfo.PackageName) || moduleInfo.PackageName.StartsWith('-'))
            return false;

        try
        {
            var disabled = GetDisabledModules();
            bool changed = moduleInfo.IsDisabled ? disabled.Add(moduleInfo.PackageName) : disabled.Remove(moduleInfo.PackageName);
            return !changed || _config.SetDisabledModules(disabled);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModulesService] Failed to update module state: {ex.Message}");
            return false;
        }
    }
}
