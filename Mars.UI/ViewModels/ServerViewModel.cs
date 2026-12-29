using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Core.Models;
using Launcher.Core.Services.IO;
using Mars.Shared.Models;
using Mars.UI.Helpers;
using Mars.UI.Services;
using Mars.UI.Models;
using Mars.UI.Stores;

namespace Mars.UI.ViewModels;

public partial class ServerViewModel : ViewModelBase, IDisposable
{
    private readonly IIpcClientService _ipcClientService;
    private readonly ILogReaderService _logReaderService;
    private readonly IMarketplaceService _marketplaceService;
    
    public AppStore AppStore { get; }
    
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _logCts;
    private string? _logPath;
    private bool _pollingStarted;
    private bool _initializing;
    private bool _updatingNetworkFromDaemon;
    private bool _disposed;
    private const int MaxConsoleLogChars = 100_000;

    public Func<IEnumerable<MarketplaceModule>, Task<IEnumerable<string>>>? ShowMarketplaceDialogAsync { get; set; }
    public Func<string, Task<bool>>? ShowConfirmDialogAsync { get; set; }

    public ObservableRangeCollection<ModuleInfo> Modules { get; } = new();

    [ObservableProperty] 
    private string _consoleLogs = String.Empty;
    [ObservableProperty] 
    private bool _isLogsExpanded;

    [ObservableProperty] [property: SettingProperty]
    private string _serverIpAddress = String.Empty;
    [ObservableProperty] [property: SettingProperty]
    private string _serverPort = String.Empty;
    [ObservableProperty] 
    private string _serverPassword = String.Empty;
    [ObservableProperty] 
    private bool _isAutorunServer;

    [ObservableProperty] 
    private int _enabledModulesCount = 0;
    [ObservableProperty] 
    private int _disabledModulesCount = 0;
    [ObservableProperty] 
    private bool _isServerRunning;
    [ObservableProperty] 
    private bool _isDaemonConnected;
    [ObservableProperty] 
    private string _serverStatus = String.Empty;


    public ServerViewModel(ISettingsService settingsService, 
        IIpcClientService ipcClientService,
        ILogReaderService logReaderService, 
        IMarketplaceService marketplaceService, 
        AppStore appStore)
    {
        _ipcClientService = ipcClientService;
        _logReaderService = logReaderService;
        _marketplaceService = marketplaceService;
        AppStore = appStore;

        _updatingNetworkFromDaemon = true;
        settingsService.Initialize(this);
        _updatingNetworkFromDaemon = false;

        _ = InitializeAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _logCts?.Cancel();
        _logCts?.Dispose();
        _networkDebounceCts?.Cancel();
    }

    private async Task InitializeAsync()
    {
        if (_initializing || _disposed) return;
        _initializing = true;
        var ct = _lifetime.Token;
        try
        {
            var status = await _ipcClientService.GetStatusAsync();
            ct.ThrowIfCancellationRequested();
            ApplyServerStatus(status?.State);
            if (status == null) return;

            await ReloadModulesAsync();
            ct.ThrowIfCancellationRequested();
            await GetServerNetworkInfoAsync(ct);
            if (!_pollingStarted)
            {
                _pollingStarted = true;
                _ = PollStatusAsync(ct);
            }

            var logPath = await _ipcClientService.GetLogPathAsync();
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(logPath) && logPath != _logPath)
            {
                _logCts?.Cancel();
                _logCts?.Dispose();
                _logCts = new CancellationTokenSource();
                _logPath = logPath;
                ConsoleLogs = string.Empty;
                _logReaderService.StartTail(logPath, AppendConsoleLogs, _logCts.Token);
            }
            if (AppStore.AutoUpdateModules) await AutoUpdateModules();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Console.Error.WriteLine($"[ServerViewModel] Initialization error: {ex.Message}");
        }
        finally
        {
            _initializing = false;
        }
    }

    private void AppendConsoleLogs(string lines)
    {
        if (_disposed) return;
        if (lines.Length >= MaxConsoleLogChars)
        {
            ConsoleLogs = lines[^MaxConsoleLogChars..];
            return;
        }

        var keep = Math.Min(ConsoleLogs.Length, MaxConsoleLogChars - lines.Length);
        ConsoleLogs = string.Concat(ConsoleLogs.AsSpan(ConsoleLogs.Length - keep), lines.AsSpan());
    }

    private async Task ReloadModulesAsync()
    {
        try
        {
            var moduleList = await _ipcClientService.GetModulesAsync();
            if (_disposed) return;
            Modules.ReplaceRange(moduleList);
            UpdateModuleCounts();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ServerViewModel] Could not reload modules: {ex.Message}");
        }
    }

    private void UpdateModuleCounts()
    {
        EnabledModulesCount = 0;
        DisabledModulesCount = 0;

        foreach (var m in Modules)
        {
            if (!m.IsDisabled) EnabledModulesCount++;
            else DisabledModulesCount++;
        }
    }

    private async Task GetServerNetworkInfoAsync(CancellationToken ct)
    {
        var ip = await _ipcClientService.GetHostAsync();
        var port = await _ipcClientService.GetPortAsync();
        var autostart = await _ipcClientService.GetAutostartAsync();
        ct.ThrowIfCancellationRequested();
        _updatingNetworkFromDaemon = true;
        try
        {
            ServerIpAddress = ip != "0.0.0.0" ? ip : string.Empty;
            ServerPort = port != "8000" ? port : string.Empty;
            IsAutorunServer = autostart;
        }
        finally
        {
            _updatingNetworkFromDaemon = false;
        }
    }

    [RelayCommand]
    private async Task DeleteModule(ModuleInfo module)
    {
        if (ShowConfirmDialogAsync != null)
        {
            var message = string.Format(LocalizationService.Instance["Dialog.Confirm.DeleteModule"], module.Name);
            var confirmed = await ShowConfirmDialogAsync(message);
            if (!confirmed) return;
        }

        await _ipcClientService.DeleteModuleAsync(module.PackageName);
        await ReloadModulesAsync();
    }

    [RelayCommand]
    private async Task EnableModule(ModuleInfo module)
    {
        module.IsDisabled = false;
        await _ipcClientService.SetModuleStateAsync(module);
        NotifyModuleChanged(module);
        UpdateModuleCounts();
    }

    [RelayCommand]
    private async Task DisableModule(ModuleInfo module)
    {
        module.IsDisabled = true;
        await _ipcClientService.SetModuleStateAsync(module);
        NotifyModuleChanged(module);
        UpdateModuleCounts();
    }

    [RelayCommand]
    private async Task StartStopServer()
    {
        if (!IsDaemonConnected) return;
        if (!IsServerRunning)
        {
            var status = await _ipcClientService.StartServerAsync();
            IsServerRunning = status?.State == "Starting..." || status?.State == "Running" || status?.State == "Error";
            ServerStatus = IsServerRunning
                ? LocalizationService.Instance["ServerPage.Status.Starting"]
                : LocalizationService.Instance["ServerPage.Status.Stopped"];
        }
        else
        {
            var status = await _ipcClientService.StopServerAsync();
            IsServerRunning = status?.State != "Stopped";
            ServerStatus = LocalizationService.Instance["ServerPage.Status.Stopped"];
        }
    }

    [RelayCommand]
    private async Task SetPassword() =>
        await _ipcClientService.SetPasswordAsync(ServerPassword);

    [RelayCommand]
    private async Task Refresh() => 
        await InitializeAsync();

    [RelayCommand]
    private async Task OpenMarketplace()
    {
        if (ShowMarketplaceDialogAsync == null) return;

        var registeredModules = await _marketplaceService.GetRegisteredModulesAsync();

        var installedModules = new List<ModuleInfo>(Modules);

        var availableUpdates = _marketplaceService.GetAvailableUpdates(installedModules, registeredModules);

        var packagesToInstall = await ShowMarketplaceDialogAsync(availableUpdates);

        if (packagesToInstall != null && System.Linq.Enumerable.Any(packagesToInstall))
        {
            await _ipcClientService.InstallModuleAsync(packagesToInstall);
            // Installation happens in the background via daemon, we should reload modules.
            await ReloadModulesAsync();
        }
    }

    private async Task AutoUpdateModules()
    {
        var registeredModules = await _marketplaceService.GetRegisteredModulesAsync();
        var installedModules = new List<ModuleInfo>(Modules);
        var availableUpdates = _marketplaceService.GetAvailableUpdates(installedModules, registeredModules);
        if (availableUpdates.Count == 0) return;
        var packagesToInstall = new List<string>();
        foreach (var package in availableUpdates)
            if (package.Status == MarketplaceModuleStatus.Update) packagesToInstall.Add(package.Info.PackageName);
        if (!_disposed && packagesToInstall.Count > 0)
            await _ipcClientService.InstallModuleAsync(packagesToInstall);
    }

    private void NotifyModuleChanged(ModuleInfo module)
    {
        var index = Modules.IndexOf(module);
        if (index != -1)
        {
            // Resetting the item in the collection forces UI to re-bind IsVisible
            Modules[index] = module;
        }
    }
    
    private CancellationTokenSource? _networkDebounceCts;

    partial void OnServerIpAddressChanged(string value) => DebounceNetworkUpdate();
    partial void OnServerPortChanged(string value) => DebounceNetworkUpdate();
    partial void OnIsAutorunServerChanged(bool value) => DebounceNetworkUpdate();

    private void DebounceNetworkUpdate()
    {
        if (_disposed || _updatingNetworkFromDaemon) return;
        _networkDebounceCts?.Cancel();
        _networkDebounceCts = new CancellationTokenSource();
        _ = UpdateNetworkAsync(_networkDebounceCts);
    }

    private async Task UpdateNetworkAsync(CancellationTokenSource debounce)
    {
        var ct = debounce.Token;
        try
        {
            await Task.Delay(1000, ct);
            ct.ThrowIfCancellationRequested();
            var ip = string.IsNullOrWhiteSpace(ServerIpAddress) ? "0.0.0.0" : ServerIpAddress;
            var port = string.IsNullOrWhiteSpace(ServerPort) ? "8000" : ServerPort;
            var autostart = IsAutorunServer;

            await _ipcClientService.SetHostAsync(ip);
            ct.ThrowIfCancellationRequested();
            await _ipcClientService.SetPortAsync(port);
            ct.ThrowIfCancellationRequested();
            await _ipcClientService.SetAutostartAsync(autostart);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ServerViewModel] Error updating network info: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_networkDebounceCts, debounce)) _networkDebounceCts = null;
            debounce.Dispose();
        }
    }

    private async Task PollStatusAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    var status = await _ipcClientService.GetStatusAsync();
                    ct.ThrowIfCancellationRequested();
                    ApplyServerStatus(status?.State);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"[ServerViewModel] Error polling status: {ex.Message}");
                    ApplyServerStatus(null);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void ApplyServerStatus(string? state)
    {
        IsDaemonConnected = state != null;
        IsServerRunning = state is "Running" or "Starting..." or "Error" or "Stopping...";
        ServerStatus = LocalizationService.Instance[state switch
        {
            "Stopped" => "ServerPage.Status.Stopped",
            "Starting..." => "ServerPage.Status.Starting",
            "Stopping..." => "ServerPage.Status.Stopping",
            "Running" => "ServerPage.Status.Running",
            "Error" => "ServerPage.Status.Error",
            _ => "ServerPage.Status.Unknown"
        }];
    }
}
