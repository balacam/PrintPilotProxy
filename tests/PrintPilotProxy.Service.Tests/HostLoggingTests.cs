using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace PrintPilotProxy.Service.Tests;

/// <summary>
/// Task 1: moving the level switch at runtime must reach the loggers the service actually uses. The host also carries
/// the Microsoft.Extensions.Logging filter from appsettings.json ("Default": "Information"); this checks that it does
/// not hold Debug back once the switch allows it (UseSerilog replaces the logger factory that would apply it).
/// </summary>
public class HostLoggingTests
{
    [Fact]
    public void LevelSwitch_ControlsTheHostsLoggers_DespiteTheAppSettingsFilter()
    {
        var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
        var previous = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.ControlledBy(levelSwitch).CreateLogger();
        try
        {
            using var host = Program.CreateHostBuilder(new[] { "--Logging:LogLevel:Default=Information" }, levelSwitch).Build();
            var logger = host.Services.GetRequiredService<ILogger<ProxyWorker>>();
            host.Services.GetRequiredService<LoggingLevelSwitch>().Should().BeSameAs(levelSwitch, "the worker gets the same switch");

            logger.IsEnabled(LogLevel.Debug).Should().BeFalse();
            logger.IsEnabled(LogLevel.Information).Should().BeTrue();

            levelSwitch.MinimumLevel = LogEventLevel.Debug;
            logger.IsEnabled(LogLevel.Debug).Should().BeTrue();

            levelSwitch.MinimumLevel = LogEventLevel.Warning;
            logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        }
        finally
        {
            Log.Logger = previous;
        }
    }
}
