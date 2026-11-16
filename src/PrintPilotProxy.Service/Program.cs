using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Text.Json;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace PrintPilotProxy.Service;

public class Program
{
    public static void Main(string[] args)
    {
        // The log sink honours the retention, size and level settings from config.json. Retention and size are read
        // once here; the level is a switch that ProxyWorker moves whenever a configuration is loaded or applied, so
        // Logging.MinimumLevel changes take effect without a restart.
        // Paths come from the same provider the host registers, so the log and the configuration cannot drift apart.
        var paths = new PrintPilotProxy.Infrastructure.Platform.WindowsPathProvider();
        var loggingSettings = ReadLoggingSettings(paths.ConfigurationFilePath);
        var minimumLevel = new LoggingLevelSwitch(Enum.Parse<LogEventLevel>(LoggingPolicy.NormalizeMinimumLevel(loggingSettings)));
        // Synchronous file sink on purpose: an asynchronous one can lose the last lines before a crash, which is
        // exactly when they are needed. The per-connection trace is Debug, so the default level writes little.
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(minimumLevel)
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(paths.LogDirectory, "service.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: LoggingPolicy.RetainedFileCount(loggingSettings),
                fileSizeLimitBytes: LoggingPolicy.FileSizeLimitBytes(loggingSettings),
                rollOnFileSizeLimit: true)
            .CreateLogger();

        try
        {
            Log.Information("Starting PrintPilotProxy Service...");
            CreateHostBuilder(args, minimumLevel).Build().Run();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Service terminated unexpectedly");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static LoggingSettings? ReadLoggingSettings(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("logging", out var element) && element.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<LoggingSettings>(element.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;
        }
        catch
        {
            // A missing or unreadable file keeps the built-in defaults.
            return null;
        }
    }

    public static IHostBuilder CreateHostBuilder(string[] args, LoggingLevelSwitch? minimumLevel = null) =>
        Host.CreateDefaultBuilder(args)
            .UseWindowsService(options =>
            {
                options.ServiceName = "PrintPilotProxy";
            })
            .UseSerilog()
            .ConfigureServices((hostContext, services) =>
            {
                PrintPilotProxy.Infrastructure.InfrastructureServiceExtensions.AddInfrastructureServices(services);
                PrintPilotProxy.Proxy.ProxyServiceExtensions.AddProxyServices(services);
                if (minimumLevel is not null)
                {
                    // ProxyWorker takes it (optional parameter) to apply Logging.MinimumLevel at runtime.
                    services.AddSingleton(minimumLevel);
                }

                services.AddHostedService<ProxyWorker>();
            });
}
