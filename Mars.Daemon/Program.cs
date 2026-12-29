using Mars.Daemon.Services;
using System.Text;

#if !MARS_LINUX
if (OperatingSystem.IsWindows()) WindowsUpdate.RegisterHooks();
#endif

Directory.SetCurrentDirectory(AppContext.BaseDirectory);
if (Environment.UserInteractive)
{
    try 
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;
    } 
    catch { }
}
if (!Environment.IsPrivilegedProcess)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine("[FATAL] Mars.Daemon MUST be run as Administrator (Windows) or root (Linux).");
    Console.ResetColor();
    Environment.Exit(1);
}

#if !MARS_LINUX
if (OperatingSystem.IsWindows() && WindowsUpdate.HandleRestart(args)) return;
#endif
if (OperatingSystem.IsLinux() && args is ["--install-deb", var version, var package])
{
    Environment.ExitCode = await UpdateService.InstallDebAsync(version, package);
    return;
}

var paths = MarsPaths.CreateMachine(AppContext.BaseDirectory);
if (OperatingSystem.IsWindows()) UpdateService.ReconcileWindowsStartup(paths.Root);
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddSingleton<DaemonConfigService>();
builder.Services.AddSingleton<PythonRuntimeService>();
builder.Services.AddSingleton<PythonManager>();
builder.Services.AddSingleton<ModulesService>();
builder.Services.AddSingleton<NetworkService>();
builder.Services.AddHostedService(provider => new IpcServerWorker(provider.GetRequiredService<PythonManager>(),
    provider.GetRequiredService<ModulesService>(), Mars.Shared.Ipc.DaemonPipeClient.PipeName, provider.GetRequiredService<UpdateService>()));

#if !MARS_LINUX
if (OperatingSystem.IsWindows())
{
    const string serviceName = WindowsUpdate.ServiceName;
    builder.Services.AddWindowsService(options => options.ServiceName = serviceName);
}
#endif
#if !MARS_WINDOWS
builder.Services.AddSystemd();
#endif

var host = builder.Build();
host.Run();