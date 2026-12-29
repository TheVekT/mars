using System.ComponentModel;
using Launcher.Core.Services.IO;
using Mars.Shared.Models;
using Mars.UI.Models;
using Mars.UI.Services;
using Mars.UI.Stores;
using Mars.UI.ViewModels;
using Xunit;

namespace Mars.Tests;

public class UpdateViewModelTests
{
    [Fact]
    public void DismissalFollowsTheVersionAcrossChecks()
    {
        var (store, updates, ipc, _) = Create();
        using (updates)
        {
            updates.Start();
            Assert.True(updates.IsUpdateAvailable);
            updates.DismissUpdateCommand.Execute(null);
            Assert.False(updates.IsUpdateAvailable);

            store.CheckForAppUpdates = false;
            store.CheckForAppUpdates = true;
            Assert.False(updates.IsUpdateAvailable);

            store.CheckForAppUpdates = false;
            ipc.Version = "2.0.1";
            store.CheckForAppUpdates = true;
            Assert.True(updates.IsUpdateAvailable);
            Assert.Contains("2.0.1", updates.UpdateText);
        }
    }

    [Fact]
    public async Task DisablingChecksCancelsTheCheckButStillObservesRestart()
    {
        var (store, updates, ipc, platform) = Create();
        using (updates)
        {
            ipc.Check = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return null;
            };
            updates.Start();
            store.CheckForAppUpdates = false;
            ipc.Status = new UpdateStatus("Restarting", "2.0.0");

            Assert.True(ipc.LastCheckToken.IsCancellationRequested);
            Assert.False(updates.IsUpdateAvailable);
            await platform.Shutdown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("AppUpdate.Restarting", updates.StatusText);
        }
    }

    [Fact]
    public async Task CancelledAuthorizationReportsAnErrorAndAllowsRetryOfTheDisplayedVersion()
    {
        var (_, updates, _, platform) = Create();
        using (updates)
        {
            updates.Start();
            await updates.ApplyCommand.ExecuteAsync(null);

            Assert.Equal("2.0.0", platform.RequestedVersion);
            Assert.Equal("AppUpdate.Cancelled", updates.StatusText);
            Assert.True(updates.IsUpdateAvailable);
        }
    }

    private static (AppStore, UpdateViewModel, UpdateIpc, Platform) Create()
    {
        var localization = new Localization();
        var store = new AppStore(new Settings(), localization);
        var ipc = new UpdateIpc();
        var platform = new Platform();
        return (store, new UpdateViewModel(store, ipc, platform, localization), ipc, platform);
    }

    private sealed class Settings : ISettingsService
    {
        public void Initialize(INotifyPropertyChanged store) { }
    }

    private sealed class Localization : ILocalizationService
    {
        public string this[string key] => key == "AppUpdate.UpdateTo" ? "Update to {0}" : key;
        public List<LanguageModel> GetAvailableLanguages() => [new() { Code = "en-US", Name = "English" }];
        public string GetCodeByName(string name) => "en-US";
        public void LoadLanguage(string langCode) { }
    }

    private sealed class Platform : IUpdatePlatform
    {
        public TaskCompletionSource Shutdown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? RequestedVersion { get; private set; }

        public Task<UpdateSubmission> SubmitAsync(string version, CancellationToken cancellationToken)
        {
            RequestedVersion = version;
            return Task.FromResult(UpdateSubmission.Cancelled);
        }

        public void ShutdownForRestart() => Shutdown.TrySetResult();
    }

    private sealed class UpdateIpc : IUpdateClientService
    {
        public string Version { get; set; } = "2.0.0";
        public UpdateStatus Status { get; set; } = new("Idle");
        public Func<CancellationToken, Task<UpdateCheckResult?>>? Check { get; set; }
        public CancellationToken LastCheckToken { get; private set; }

        public Task<UpdateCheckResult?> CheckForUpdateAsync(CancellationToken cancellationToken)
        {
            LastCheckToken = cancellationToken;
            return Check?.Invoke(cancellationToken) ?? Task.FromResult<UpdateCheckResult?>(new(Version));
        }

        public Task<UpdateStatus?> GetUpdateStatusAsync(CancellationToken cancellationToken) => Task.FromResult<UpdateStatus?>(Status);
        public Task<bool> ApplyUpdateAsync(string version, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
