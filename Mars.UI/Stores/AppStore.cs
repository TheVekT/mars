using System.Collections.ObjectModel;
using System.Linq;
using Avalonia;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Core.Models;
using Launcher.Core.Services.IO;
using Mars.UI.Models;
using Mars.UI.Services;
using Mars.UI.ViewModels;

namespace Mars.UI.Stores;

public partial class AppStore: ViewModelBase
{
    private readonly ILocalizationService _localization;
    
    public ObservableCollection<LanguageModel> AvailableLanguages { get; } = new();

    
    private LanguageModel _selectedLanguage;
    [ObservableProperty]
    private object? _currentView;
    [ObservableProperty]
    [property: SettingProperty]
    private int _selectedThemeIndex;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _autoUpdateModules;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _checkForAppUpdates = true;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _useOsCredentials;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _useLastPassword;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _showDeviceCursor = true;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _deviceAudioSource = true;
    [ObservableProperty]
    [property: SettingProperty]
    private bool _clipboardSync = true;
    [ObservableProperty]
    [property: SettingProperty]
    private string _selectedQuality = "optimal";

    public AppStore(ISettingsService settingsService, ILocalizationService localization)
    {
        _localization = localization;

        _localization.GetAvailableLanguages().ForEach(AvailableLanguages.Add);
        _selectedLanguage = AvailableLanguages[0];
        _localization.LoadLanguage(_selectedLanguage.Code);

        SelectedThemeIndex = 0;
        AutoUpdateModules = true;
        settingsService.Initialize(this);
    }
    

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = value switch
            {
                1 => ThemeVariant.Light,
                2 => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
        }
    }

    [SettingProperty]
    public LanguageModel SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (value == null) return;
            
            var actualLanguage = AvailableLanguages.FirstOrDefault(l => l.Code == value.Code);

            if (actualLanguage is not null && _selectedLanguage != actualLanguage)
            {
                _selectedLanguage = actualLanguage;
                OnPropertyChanged(nameof(SelectedLanguage));
                _localization.LoadLanguage(actualLanguage.Code);
            }
        }
    }

}