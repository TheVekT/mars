using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Mars.Shared.Models;
using Mars.UI.Services;
using Mars.UI.Stores;

namespace Mars.UI.ViewModels;

public sealed partial class UpdateViewModel(
    AppStore store,
    IUpdateClientService ipc,
    IUpdatePlatform platform,
    ILocalizationService localization) : ViewModelBase, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _dismissedVersions = new(StringComparer.Ordinal);
    private CancellationTokenSource? _checks;
    private bool _started;
    private bool _submitting;
    private DateTimeOffset? _queueDeadline;
    private string? _version;
    private string? _feedbackKey;
    private UpdateStatus? _status;
    private UpdateStatus? _dismissedStatus;

    private bool IsUpdating => _status?.State is "Downloading" or "Installing" or "Restarting";
    public bool IsUpdateAvailable => store.CheckForAppUpdates && _version is { } version &&
        !_dismissedVersions.Contains(version) && !IsUpdating && !_submitting && _queueDeadline is null &&
        !(_status is { State: "Completed" } && _status.Version == version);

    public string UpdateText => string.Format(localization["AppUpdate.UpdateTo"], _version);
    public string? StatusText => _feedbackKey is { } key ? localization[key] : _status switch
    {
        { State: "Downloading", Progress: { } progress } =>
            string.Format(localization["AppUpdate.DownloadingProgress"], Math.Clamp(progress, 0, 100)),
        { State: "Downloading" } => localization["AppUpdate.Downloading"],
        { State: "Installing" } => localization["AppUpdate.Installing"],
        { State: "Restarting" } => localization["AppUpdate.Restarting"],
        _ when _submitting => localization["AppUpdate.Authorizing"],
        _ when _queueDeadline.HasValue => localization["AppUpdate.Queued"],
        { State: "Completed" } when _status != _dismissedStatus => localization["AppUpdate.Completed"],
        { State: "Failed" } when _status != _dismissedStatus => localization["AppUpdate.Failed"],
        _ => null
    };
    public bool HasStatus => StatusText is not null;
    public bool CanDismissStatus => HasStatus && !IsUpdating && !_submitting && !_queueDeadline.HasValue;

    internal void Start()
    {
        if (_started || _lifetime.IsCancellationRequested) return;
        _started = true;
        store.PropertyChanged += OnSettingChanged;
        if (localization is INotifyPropertyChanged notifyingLocalization)
            notifyingLocalization.PropertyChanged += OnLocalizationChanged;
        RefreshChecks();
        // Every open desktop must observe Restarting, even when update checks are disabled.
        _ = WatchStatusAsync(_lifetime.Token);
    }

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppStore.CheckForAppUpdates)) RefreshChecks();
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e) => NotifyHeaderChanged();

    private void RefreshChecks()
    {
        _checks?.Cancel();
        _checks = null;
        _version = null;
        NotifyHeaderChanged();
        if (store.CheckForAppUpdates)
        {
            _checks = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _ = CheckPeriodicallyAsync(_checks);
        }
    }

    private async Task CheckPeriodicallyAsync(CancellationTokenSource checks)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        var ct = checks.Token;
        try
        {
            do
            {
                var result = await ipc.CheckForUpdateAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (result is null) continue;
                _version = UpdatePlatform.IsReleaseVersion(result.AvailableVersion) ? result.AvailableVersion : null;
                NotifyHeaderChanged();
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_checks, checks)) _checks = null;
            checks.Dispose();
        }
    }

    private async Task WatchStatusAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                UpdateStatus? status = null;
                try { status = await ipc.GetUpdateStatusAsync(deadline.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                ct.ThrowIfCancellationRequested();
                if (status is not null && status != _status)
                {
                    var enteringRestart = status.State == "Restarting" && _status?.State != "Restarting";
                    _status = status;
                    _dismissedStatus = null;
                    if (IsUpdating || status.State is "Completed" or "Failed")
                    {
                        _queueDeadline = null;
                        _feedbackKey = null;
                    }
                    NotifyHeaderChanged();
                    if (enteringRestart) platform.ShutdownForRestart();
                }
                if (_queueDeadline is { } pending && pending <= DateTimeOffset.UtcNow)
                {
                    _queueDeadline = null;
                    _feedbackKey = "AppUpdate.StatusUnavailable";
                    NotifyHeaderChanged();
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (!IsUpdateAvailable || _version is not { } version || _lifetime.IsCancellationRequested) return;
        var ct = _lifetime.Token;
        var previousStatus = _status;
        _submitting = true;
        _feedbackKey = null;
        NotifyHeaderChanged();
        try
        {
            var submission = await platform.SubmitAsync(version, ct);
            ct.ThrowIfCancellationRequested();
            if (submission == UpdateSubmission.Accepted)
            {
                if (!IsUpdating && !(_status != previousStatus && _status?.Version == version))
                    _queueDeadline = DateTimeOffset.UtcNow.AddSeconds(15);
            }
            else
            {
                _feedbackKey = submission switch
                {
                    UpdateSubmission.Cancelled => "AppUpdate.Cancelled",
                    UpdateSubmission.AuthorizationUnavailable => "AppUpdate.AuthorizationUnavailable",
                    UpdateSubmission.NotInstalled => "AppUpdate.NotInstalled",
                    _ => "AppUpdate.SubmitFailed"
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _submitting = false;
            if (!ct.IsCancellationRequested) NotifyHeaderChanged();
        }
    }

    [RelayCommand]
    private void DismissUpdate()
    {
        if (_version is { } version) _dismissedVersions.Add(version);
        NotifyHeaderChanged();
    }

    [RelayCommand]
    private void DismissStatus()
    {
        if (!CanDismissStatus) return;
        _feedbackKey = null;
        _dismissedStatus = _status;
        NotifyHeaderChanged();
    }

    private void NotifyHeaderChanged()
    {
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(CanDismissStatus));
    }

    public void Dispose()
    {
        store.PropertyChanged -= OnSettingChanged;
        if (localization is INotifyPropertyChanged notifyingLocalization)
            notifyingLocalization.PropertyChanged -= OnLocalizationChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
