using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Launcher.Core.Models;
using Mars.UI.Services;

namespace Launcher.Core.Services.IO;

public interface ISettingsService
{
    void Initialize(INotifyPropertyChanged store);
}

public class SettingsService : ISettingsService, IDisposable
{
    private readonly string _settingsFilePath;
    
    private readonly IPathsService _pathsService;
    
    private readonly HashSet<INotifyPropertyChanged> _registeredStores = new HashSet<INotifyPropertyChanged>();
    
    private Dictionary<string, Dictionary<string, JsonElement>> _cachedJsonData = new();
    
    private bool _disposed;
    private CancellationTokenSource? _debounceCts;

    public SettingsService(IPathsService pathsService)
    {
        _pathsService = pathsService;
        
        _settingsFilePath = Path.Combine(_pathsService.ConfigDirectory, "settings.json");
        
        LoadRawJson();
    }

    private void LoadRawJson()
    {
        if (!File.Exists(_settingsFilePath))
        {
            _cachedJsonData = new Dictionary<string, Dictionary<string, JsonElement>>();
            return;
        }

        try
        {
            string json = File.ReadAllText(_settingsFilePath);
            _cachedJsonData = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(json) 
                              ?? new Dictionary<string, Dictionary<string, JsonElement>>();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SettingsService] Could not read settings: {ex.Message}");
            _cachedJsonData = new Dictionary<string, Dictionary<string, JsonElement>>();
        }
    }

    public void Initialize(INotifyPropertyChanged store)
    {
        if (_disposed || !_registeredStores.Add(store)) return;
        
        InjectStoreData(store);
        
        store.PropertyChanged += OnStorePropertyChanged;
    }

    private void InjectStoreData(INotifyPropertyChanged store)
    {
        string storeName = store.GetType().Name;
        
        if (!_cachedJsonData.TryGetValue(storeName, out var storeData)) return;

        try
        {
            var properties = store.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (var prop in properties)
            {
                if (Attribute.IsDefined(prop, typeof(SettingPropertyAttribute)) && storeData.TryGetValue(prop.Name, out var jsonElement))
                {
                    object? value = JsonSerializer.Deserialize(jsonElement.GetRawText(), prop.PropertyType);
                    if (value != null)
                    {
                        prop.SetValue(store, value);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SettingsService] Could not load settings for {storeName}: {ex.Message}");
        }
    }

    private void OnStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is INotifyPropertyChanged store && e.PropertyName is { Length: > 0 })
        {
            var prop = store.GetType().GetProperty(e.PropertyName);
            if (prop != null && Attribute.IsDefined(prop, typeof(SettingPropertyAttribute)))
            {
                TriggerSave();
            }
        }
    }

    private void TriggerSave()
    {
        if (_disposed) return;
        _debounceCts?.Cancel();
        _debounceCts = new CancellationTokenSource();
        _ = SaveAfterDelayAsync(_debounceCts);
    }

    private async Task SaveAfterDelayAsync(CancellationTokenSource debounce)
    {
        var ct = debounce.Token;
        try
        {
            await Task.Delay(500, ct);
            if (!ct.IsCancellationRequested) PerformSave();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_debounceCts, debounce)) _debounceCts = null;
            debounce.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_debounceCts is { } pending)
        {
            pending.Cancel();
            PerformSave();
        }
        foreach (var store in _registeredStores)
            store.PropertyChanged -= OnStorePropertyChanged;
        _registeredStores.Clear();
    }

    private void PerformSave()
    {
        try
        {
            var masterDict = new Dictionary<string, Dictionary<string, object?>>();
            
            foreach (var store in _registeredStores)
            {
                string storeName = store.GetType().Name;
                var storeSettings = new Dictionary<string, object?>();
                var properties = store.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);

                foreach (var prop in properties)
                {
                    if (Attribute.IsDefined(prop, typeof(SettingPropertyAttribute)))
                    {
                        storeSettings[prop.Name] = prop.GetValue(store);
                    }
                }
                
                if (storeSettings.Count > 0)
                {
                    masterDict[storeName] = storeSettings;
                }
            }

            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(masterDict, options);
            File.WriteAllText(_settingsFilePath, json);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SettingsService] Could not save settings: {ex.Message}");
        }
    }
}
