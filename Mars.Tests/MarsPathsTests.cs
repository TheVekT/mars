using Mars.Daemon.Services;
using Mars.Shared.Models;
using Xunit;

namespace Mars.Tests;

public sealed class MarsPathsTests : IDisposable
{
    private readonly string _workspace = Path.Combine(AppContext.BaseDirectory, $"mars-paths-test-{Guid.NewGuid():N}");

    [Fact]
    public void FirstStartCopiesLegacyDataWithoutReplacingOrResurrectingModules()
    {
        var paths = MarsPaths.CreateLocal(Path.Combine(_workspace, "app"), Path.Combine(_workspace, "state"));
        var oldConfig = Path.Combine(_workspace, "server.conf");
        File.WriteAllText(oldConfig, "legacy config");
        File.WriteAllText(paths.Config, "current config");
        var legacyModules = Path.Combine(paths.ServerDirectory, "modules");
        WritePackage(legacyModules, "imported", "legacy");
        WritePackage(legacyModules, "existing", "legacy");
        WritePackage(paths.Modules, "existing", "current");
        File.WriteAllText(Path.Combine(paths.ServerDirectory, "server.log"), "legacy log");

        paths.MigrateLegacy(oldConfig);

        Assert.Equal("current config", File.ReadAllText(paths.Config));
        Assert.Equal("legacy log", File.ReadAllText(paths.Log));
        Assert.Equal("{\"name\":\"current\"}", File.ReadAllText(Path.Combine(paths.Modules, "existing", "manifest.json")));
        var imported = Path.Combine(paths.Modules, "imported");
        Assert.True(File.Exists(Path.Combine(imported, "__init__.py")));
        Directory.Delete(imported, recursive: true);
        paths.MigrateLegacy(oldConfig);
        Assert.False(Directory.Exists(imported));
    }

    [Fact]
    public void BuiltInsTakePrecedenceAndCanBeDisabledButNotDeleted()
    {
        var paths = MarsPaths.CreateLocal(Path.Combine(_workspace, "app"), Path.Combine(_workspace, "state"));
        var service = new ModulesService(new DaemonConfigService(paths));
        WritePackage(paths.BuiltInModules, "demo", "built-in");
        WritePackage(paths.Modules, "Demo", "user shadow");
        WritePackage(paths.Modules, "other", "user module");

        var modules = service.GetModules();
        Assert.Equal(new[] { "built-in", "user module" }, modules.Select(module => module.Name));
        Assert.True(service.SetModuleState(new ModuleInfo { PackageName = "DEMO", IsDisabled = true }));
        Assert.True(service.GetModules()[0].IsDisabled);
        Assert.False(service.DeleteModule("demo"));
        Assert.True(service.DeleteModule("other"));
        Assert.Single(service.GetModules());
    }

    private static void WritePackage(string root, string packageName, string displayName)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, packageName)).FullName;
        File.WriteAllText(Path.Combine(directory, "__init__.py"), "");
        File.WriteAllText(Path.Combine(directory, "manifest.json"), $$"""{"name":"{{displayName}}"}""");
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
