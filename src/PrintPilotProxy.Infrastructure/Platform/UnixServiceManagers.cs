using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>Runs a tool and captures its output; a missing tool is reported, not thrown.</summary>
internal static class ProcessRunner
{
    public sealed record Result(int ExitCode, string Output, string Error, bool ToolMissing);

    public static async Task<Result> RunAsync(string fileName, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            return new Result(process.ExitCode, await output, await error, false);
        }
        catch (Win32Exception)
        {
            return new Result(-1, string.Empty, $"{fileName} was not found.", true);
        }
    }
}

/// <summary>
/// The systemd unit <c>printpilotproxy.service</c> on Linux, through <c>systemctl</c>. Status works for any user;
/// start, stop and restart need root (or a polkit rule) and report systemctl's own refusal. Installing is done by
/// <c>deploy/linux/install.sh</c>, not from here.
/// </summary>
public sealed class SystemdServiceManager : IPlatformServiceManager
{
    public const string UnitName = "printpilotproxy.service";
    private readonly ILogger<SystemdServiceManager> _logger;

    public SystemdServiceManager(ILogger<SystemdServiceManager>? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SystemdServiceManager>.Instance;
    }

    public Task<bool> InstallServiceAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Install the service with deploy/linux/install.sh (see docs/LINUX.md).");

    public Task<bool> UninstallServiceAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Remove the service with /opt/printpilotproxy/uninstall.sh (see docs/LINUX.md).");

    public async Task<ServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => (await GetInfoAsync(cancellationToken)).Status;

    public async Task<PlatformServiceInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync("systemctl",
            new[] { "show", UnitName, "--property=LoadState,ActiveState,SubState,UnitFileState" }, cancellationToken);
        if (result.ToolMissing)
        {
            return new PlatformServiceInfo
            {
                Status = ServiceStatus.Unknown,
                ErrorMessage = "systemctl was not found: this system does not use systemd, or the service runs outside it."
            };
        }

        var info = ParseShowOutput(result.Output);
        if (result.ExitCode != 0 && info.Status == ServiceStatus.Unknown)
        {
            info.ErrorMessage = string.IsNullOrWhiteSpace(result.Error) ? $"systemctl exited with {result.ExitCode}." : result.Error.Trim();
        }

        return info;
    }

    /// <summary>Parses <c>systemctl show --property=...</c> output (KEY=value lines).</summary>
    public static PlatformServiceInfo ParseShowOutput(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var separator = line.IndexOf('=');
            if (separator > 0)
            {
                values[line[..separator]] = line[(separator + 1)..];
            }
        }

        values.TryGetValue("LoadState", out var load);
        values.TryGetValue("ActiveState", out var active);
        values.TryGetValue("UnitFileState", out var unitFile);

        if (load is "not-found" or "masked" && active is not "active")
        {
            return new PlatformServiceInfo
            {
                Status = load == "masked" ? ServiceStatus.Stopped : ServiceStatus.NotInstalled,
                StartupType = load == "masked" ? ServiceStartupType.Disabled : ServiceStartupType.Unknown,
                ErrorMessage = load == "masked" ? "The unit is masked." : null
            };
        }

        var status = active switch
        {
            "active" or "reloading" => ServiceStatus.Running,
            "activating" => ServiceStatus.Starting,
            "deactivating" => ServiceStatus.Stopping,
            "inactive" or "failed" => ServiceStatus.Stopped,
            _ => ServiceStatus.Unknown
        };

        var startup = unitFile switch
        {
            "enabled" or "enabled-runtime" or "static" or "alias" or "indirect" or "generated" => ServiceStartupType.Automatic,
            "disabled" => ServiceStartupType.Manual,
            "masked" or "masked-runtime" => ServiceStartupType.Disabled,
            _ => ServiceStartupType.Unknown
        };

        return new PlatformServiceInfo
        {
            Status = status,
            StartupType = startup,
            ErrorMessage = active == "failed" ? "The unit is in the failed state; see journalctl -u printpilotproxy." : null
        };
    }

    public Task<bool> StartAsync(CancellationToken cancellationToken = default) => RunVerbAsync("start", cancellationToken);
    public Task<bool> StopAsync(CancellationToken cancellationToken = default) => RunVerbAsync("stop", cancellationToken);
    public Task<bool> RestartAsync(CancellationToken cancellationToken = default) => RunVerbAsync("restart", cancellationToken);

    private async Task<bool> RunVerbAsync(string verb, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync("systemctl", new[] { verb, UnitName }, cancellationToken);
        if (result.ExitCode != 0)
        {
            _logger.LogWarning("systemctl {Verb} {Unit} failed ({ExitCode}): {Error}", verb, UnitName, result.ExitCode, result.Error.Trim());
        }

        return result.ExitCode == 0;
    }
}

/// <summary>
/// The launchd daemon <c>com.printpilotproxy.service</c> on macOS, through <c>launchctl</c>. Start, stop and restart
/// need root. Installing is done by <c>deploy/macos/install.sh</c>.
/// </summary>
public sealed class LaunchdServiceManager : IPlatformServiceManager
{
    public const string Label = "com.printpilotproxy.service";
    public const string PlistPath = "/Library/LaunchDaemons/com.printpilotproxy.service.plist";
    private const string Target = "system/" + Label;
    private readonly ILogger<LaunchdServiceManager> _logger;

    public LaunchdServiceManager(ILogger<LaunchdServiceManager>? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LaunchdServiceManager>.Instance;
    }

    public Task<bool> InstallServiceAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Install the daemon with deploy/macos/install.sh (see docs/LINUX.md, macOS section).");

    public Task<bool> UninstallServiceAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Remove the daemon with deploy/macos/install.sh --uninstall.");

    public async Task<ServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => (await GetInfoAsync(cancellationToken)).Status;

    public async Task<PlatformServiceInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync("launchctl", new[] { "print", Target }, cancellationToken);
        if (result.ToolMissing)
        {
            return new PlatformServiceInfo { Status = ServiceStatus.Unknown, ErrorMessage = "launchctl was not found." };
        }

        return ParsePrintOutput(result.ExitCode, result.Output, File.Exists(PlistPath));
    }

    /// <summary>Parses <c>launchctl print system/&lt;label&gt;</c>. Exit code 113 means the job is not loaded.</summary>
    public static PlatformServiceInfo ParsePrintOutput(int exitCode, string output, bool plistInstalled)
    {
        if (exitCode != 0)
        {
            return new PlatformServiceInfo
            {
                Status = plistInstalled ? ServiceStatus.Stopped : ServiceStatus.NotInstalled,
                StartupType = plistInstalled ? ServiceStartupType.Manual : ServiceStartupType.Unknown,
                ErrorMessage = plistInstalled ? "The daemon is installed but not loaded (launchctl bootstrap system " + PlistPath + ")." : null
            };
        }

        var status = ServiceStatus.Unknown;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("state = ", StringComparison.Ordinal))
            {
                continue;
            }

            status = line["state = ".Length..].Trim() switch
            {
                "running" => ServiceStatus.Running,
                "waiting" or "not running" or "exited" => ServiceStatus.Stopped,
                "spawn scheduled" or "spawning" or "xpcproxy" => ServiceStatus.Starting,
                _ => ServiceStatus.Unknown
            };
            break;
        }

        return new PlatformServiceInfo { Status = status, StartupType = ServiceStartupType.Automatic };
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        var info = await GetInfoAsync(cancellationToken);
        if (info.Status == ServiceStatus.Stopped && File.Exists(PlistPath))
        {
            var bootstrap = await ProcessRunner.RunAsync("launchctl", new[] { "bootstrap", "system", PlistPath }, cancellationToken);
            if (bootstrap.ExitCode != 0)
            {
                _logger.LogDebug("launchctl bootstrap returned {Code}: {Error}", bootstrap.ExitCode, bootstrap.Error.Trim());
            }
        }

        return (await ProcessRunner.RunAsync("launchctl", new[] { "kickstart", Target }, cancellationToken)).ExitCode == 0;
    }

    public async Task<bool> StopAsync(CancellationToken cancellationToken = default)
        // KeepAlive would restart a killed job; bootout unloads it until the next start or reboot.
        => (await ProcessRunner.RunAsync("launchctl", new[] { "bootout", Target }, cancellationToken)).ExitCode == 0;

    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
        => (await ProcessRunner.RunAsync("launchctl", new[] { "kickstart", "-k", Target }, cancellationToken)).ExitCode == 0;
}
