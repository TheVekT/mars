using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Launcher.Core.Services.IO;
using Mars.UI.Services;
using Mars.UI.Stores;
using Mars.UI.ViewModels;
using Mars.UI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.UI;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        
        services.AddSingleton<IPathsService, PathsService>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IIpcClientService, IpcClientService>();
        services.AddSingleton<ILogReaderService, LogReaderService>();
        services.AddSingleton<IMarketplaceService, MarketplaceService>();
        services.AddSingleton<ISessionsService, SessionsService>();
        services.AddSingleton<IMarsApiClient, MarsApiClient>();
        services.AddTransient<IRemoteControlService, RemoteControlService>();
        
        services.AddSingleton<AppStore>();
        
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<ConnectionViewModel>();
        services.AddSingleton<ServerViewModel>();
        services.AddSingleton<UpdateViewModel>();
        services.AddSingleton<IUpdateClientService>(provider => provider.GetRequiredService<IIpcClientService>());
        services.AddSingleton<IUpdatePlatform, UpdatePlatform>();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopLifetime)
            services.AddSingleton(desktopLifetime);

        var provider = services.BuildServiceProvider();
        Services = provider;
        
        LocalizationService.Instance = (LocalizationService)Services.GetRequiredService<ILocalizationService>();
        
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (_, _) =>
            {
                provider.Dispose();
                Services = null!;
            };
            var mainWindow = Services.GetRequiredService<MainWindowViewModel>();
            desktop.MainWindow = new MainWindow { DataContext = mainWindow };
            Dispatcher.UIThread.Post(mainWindow.Updates.Start);
        }

        base.OnFrameworkInitializationCompleted();
    }
}