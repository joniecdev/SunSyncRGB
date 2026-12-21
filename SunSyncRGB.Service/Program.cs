using System.ServiceProcess;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SunSyncRGB.Service;
using SunSyncRGB.Service.Ipc;
using SunSyncRGB.Service.Logging;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.OpenRgb;

var dataDirectory = AmbientPaths.GetDataDirectory();
var logPath = AmbientPaths.GetLogPath(dataDirectory);

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = AmbientPaths.ServiceName;
});

// Clear default providers (including EventLogLoggerProvider added by CreateApplicationBuilder / AddWindowsService)
// so running under the unprivileged virtual account NT SERVICE\SunSyncRGBService never attempts dynamic
// Event Log source creation in HKLM\SYSTEM\CurrentControlSet\Services\EventLog.
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddProvider(new RollingFileLoggerProvider(logPath));

if (Environment.UserInteractive)
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
}

builder.Services.AddSingleton<IOpenRgbClient>(_ => new OpenRgbClient(TimeSpan.FromSeconds(4)));
builder.Services.AddSingleton(sp =>
    new AmbientCoordinator(
        dataDirectory,
        sp.GetRequiredService<IOpenRgbClient>(),
        sp.GetRequiredService<ILogger<AmbientCoordinator>>()));

builder.Services.AddSingleton(sp =>
{
    var coordinator = sp.GetRequiredService<AmbientCoordinator>();
    return new NamedPipeIpcServer(
        coordinator.HandleIpcRequestAsync,
        coordinator.GetSnapshot,
        sp.GetRequiredService<ILogger<NamedPipeIpcServer>>());
});

builder.Services.AddHostedService<AmbientWorker>();

var host = builder.Build();

// WindowsServiceLifetime derives from ServiceBase where AutoLog defaults to true.
// Disable AutoLog so ServiceBase never touches EventLog source creation under NT SERVICE\SunSyncRGBService.
if (host.Services.GetService<IHostLifetime>() is ServiceBase serviceBase)
{
    serviceBase.AutoLog = false;
}

await host.RunAsync().ConfigureAwait(false);
