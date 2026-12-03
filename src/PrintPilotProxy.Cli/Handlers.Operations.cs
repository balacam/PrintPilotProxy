using System.Globalization;
using System.Runtime.InteropServices;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Cli;

/// <summary>Command handlers: logs, requests, checks, firewall, OS service, version.</summary>
public static partial class Handlers
{
    private const int SlowRequestTimeoutMs = 90_000;

    public static async Task<int> LogsTailAsync(CommandContext c)
    {
        var count = c.Has("lines") ? c.GetInt("lines", 1, 100_000) : 50;
        var folder = c.Env.CreatePaths().LogDirectory;
        string? file;
        try
        {
            file = NewestLog(folder);
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied reading {folder}.",
                c.Env.PlatformName == "Linux" ? "Use sudo, join the printpilotproxy group, or read the journal: journalctl -u printpilotproxy" : c.PermissionHint());
        }

        if (file is null)
        {
            throw new CliException(ExitCodes.Failed, $"No service log in {folder} yet.");
        }

        long position;
        try
        {
            var lines = ReadLastLines(file, count, out position);
            foreach (var line in lines) c.Out.WriteLine(line);
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied reading {file}.", c.PermissionHint());
        }

        if (!c.Has("follow"))
        {
            return ExitCodes.Success;
        }

        c.Out.Flush();
        while (!c.Env.Cancellation.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, c.Env.Cancellation);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // A new day or a size roll starts a new file; continue there from its beginning.
            var newest = NewestLog(folder);
            if (newest is not null && !string.Equals(newest, file, StringComparison.Ordinal))
            {
                file = newest;
                position = 0;
            }

            position = CopyNew(file, position, c.Out);
            c.Out.Flush();
        }

        return ExitCodes.Success;
    }

    private static string? NewestLog(string folder)
        => Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("service*.log").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).FirstOrDefault()?.FullName
            : null;

    private static FileStream OpenShared(string file)
        => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static List<string> ReadLastLines(string file, int count, out long endPosition)
    {
        using var stream = OpenShared(file);
        using var reader = new StreamReader(stream);
        var queue = new Queue<string>(count);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (queue.Count == count) queue.Dequeue();
            queue.Enqueue(line);
        }

        endPosition = stream.Length;
        return queue.ToList();
    }

    private static long CopyNew(string file, long position, TextWriter output)
    {
        try
        {
            using var stream = OpenShared(file);
            if (stream.Length < position) position = 0;
            stream.Seek(position, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            output.Write(reader.ReadToEnd());
            return stream.Length;
        }
        catch (IOException)
        {
            return position;
        }
    }

    public static Task<int> LogsLevelAsync(CommandContext c)
    {
        if (!Enum.TryParse<LoggingPolicy.LogLevelName>(c.Args[0], ignoreCase: true, out var level) || int.TryParse(c.Args[0], out _))
        {
            throw new CliException(ExitCodes.Usage, $"Unknown level '{c.Args[0]}'. Use one of: {string.Join(", ", Enum.GetNames<LoggingPolicy.LogLevelName>())}.");
        }

        return c.UpdateConfigurationAsync(configuration =>
        {
            configuration.Logging.MinimumLevel = level.ToString();
            return null;
        });
    }

    public static async Task<int> RequestsAsync(CommandContext c)
    {
        var count = c.Has("lines") ? c.GetInt("lines", 1, 1000) : 20;
        var requests = (await c.GetAsync<List<ProxyRequestEntry>>(IpcMessageTypes.GetRecentRequests))
            .OrderByDescending(r => r.Timestamp).Take(count).ToList();
        if (c.Json)
        {
            c.WriteJson(requests);
            return ExitCodes.Success;
        }

        Table.Write(c.Out, new[] { "TIME", "CLIENT", "METHOD", "DESTINATION", "STATUS", "OUTCOME", "REASON" },
            requests.Select(r => new[]
            {
                Time(r.Timestamp), r.ClientIp, r.Method, r.Destination, r.StatusCode.ToString(CultureInfo.InvariantCulture),
                r.Outcome.ToString().ToLowerInvariant(), r.ErrorMessage ?? string.Empty
            }));
        return ExitCodes.Success;
    }

    public static async Task<int> DiagnosticsAsync(CommandContext c)
    {
        var results = await c.GetAsync<List<DiagnosticResult>>(IpcMessageTypes.RunDiagnostics, timeoutMs: SlowRequestTimeoutMs);
        if (c.Json)
        {
            c.WriteJson(results);
        }
        else
        {
            foreach (var result in results)
            {
                var outcome = result.Outcome switch
                {
                    DiagnosticOutcome.Pass => c.Paint("PASS", ConsoleColor.Green),
                    DiagnosticOutcome.Warning => c.Paint("WARN", ConsoleColor.Yellow),
                    _ => c.Paint("FAIL", ConsoleColor.Red)
                };
                c.Out.WriteLine($"{outcome}  {result.Name}: {result.Message}");
                if (result.Outcome != DiagnosticOutcome.Pass && !string.IsNullOrWhiteSpace(result.Remediation))
                {
                    c.Out.WriteLine($"      -> {result.Remediation}");
                }
            }
        }

        return results.Any(r => r.Outcome == DiagnosticOutcome.Fail) ? ExitCodes.Failed : ExitCodes.Success;
    }

    public static async Task<int> InternetTestAsync(CommandContext c)
    {
        var response = await c.SendAsync(IpcMessageTypes.RunInternetTest, timeoutMs: SlowRequestTimeoutMs);
        c.Out.WriteLine(response.Payload ?? "No result.");
        return ExitCodes.Success;
    }

    public static async Task<int> AuditAsync(CommandContext c)
    {
        var audit = await c.GetAsync<SecurityAudit>(IpcMessageTypes.GetSecurityAudit);
        if (c.Json)
        {
            c.WriteJson(audit);
        }
        else
        {
            c.Out.WriteLine($"Overall: {audit.OverallLevel}");
            foreach (var check in audit.Checks)
            {
                var level = check.Level switch
                {
                    SecurityLevel.Secure => c.Paint("OK  ", ConsoleColor.Green),
                    SecurityLevel.Info => "INFO",
                    SecurityLevel.Critical => c.Paint("CRIT", ConsoleColor.Red),
                    _ => c.Paint("WARN", ConsoleColor.Yellow)
                };
                c.Out.WriteLine($"{level}  {check.Id} {AuditText.Name(check)}: {AuditText.Format(check.Message, check.MessageArgs)}");
                if (!string.IsNullOrWhiteSpace(check.Remediation))
                {
                    c.Out.WriteLine($"      -> {AuditText.Format(check.Remediation, Array.Empty<string>())}");
                }
            }
        }

        return audit.Checks.Any(x => x.Level == SecurityLevel.Critical) ? ExitCodes.ValidationFailed : ExitCodes.Success;
    }

    public static async Task<int> FirewallStatusAsync(CommandContext c)
    {
        var status = await c.GetAsync<FirewallStatus>(IpcMessageTypes.GetFirewallStatus);
        if (c.Json)
        {
            c.WriteJson(status);
            return ExitCodes.Success;
        }

        if (status.Managed == false)
        {
            c.Out.WriteLine("Not managed on this platform.");
            c.Out.WriteLine(status.ErrorMessage);
            return ExitCodes.Success;
        }

        Table.WritePairs(c.Out, new (string, string?)[]
        {
            ("Firewall enabled", YesNo(status.FirewallEnabled)),
            ("Managed rule present", YesNo(status.RuleExists)),
            ("Rule", status.CurrentRule is null ? "-" : $"{status.CurrentRule.Name} {status.CurrentRule.Protocol} {status.CurrentRule.Port}"),
            ("Remote addresses", status.CurrentRule is null ? "-" : string.Join(", ", status.CurrentRule.RemoteAddresses)),
            ("Error", status.ErrorMessage)
        });
        return ExitCodes.Success;
    }

    public static async Task<int> FirewallChangeAsync(CommandContext c, string type)
    {
        if (type == IpcMessageTypes.RemoveFirewallRule)
        {
            await c.ConfirmAsync("The managed Windows Firewall rules will be removed; clients may be blocked by the firewall afterwards.");
        }

        return await SimpleAsync(c, type);
    }

    public static async Task<int> ServiceStatusAsync(CommandContext c)
    {
        var info = await c.Env.CreateServiceManager().GetInfoAsync(c.Env.Cancellation);
        if (c.Json)
        {
            c.WriteJson(info);
            return ExitCodes.Success;
        }

        var name = c.Env.PlatformName switch
        {
            "Windows" => "Windows Service PrintPilotProxy",
            "macOS" => "launchd daemon com.printpilotproxy.service",
            _ => "systemd unit printpilotproxy.service"
        };
        Table.WritePairs(c.Out, new (string, string?)[]
        {
            ("Service", name),
            ("State", info.Status.ToString()),
            ("Starts at boot", info.StartupType switch
            {
                ServiceStartupType.Automatic => "yes",
                ServiceStartupType.Manual => "no",
                ServiceStartupType.Disabled => "disabled",
                _ => "unknown"
            }),
            ("Note", info.ErrorMessage)
        });
        if (info.Status == ServiceStatus.NotInstalled)
        {
            c.Out.WriteLine($"Run '{c.Env.ProgramName} service install-hint' for installation steps.");
        }

        return ExitCodes.Success;
    }

    public static Task<int> ServiceInstallHintAsync(CommandContext c)
    {
        var text = c.Env.PlatformName switch
        {
            "Windows" =>
                "Install:   run PrintPilotProxy-<version>-x64.msi (or deploy\\Install-PrintPilotProxy.ps1 from the portable ZIP).\n" +
                "Start:     Start-Service PrintPilotProxy        Stop: Stop-Service PrintPilotProxy\n" +
                "Upgrade:   run the newer MSI; settings in C:\\ProgramData\\PrintPilotProxy are kept.\n" +
                "Remove:    Apps & features > PrintPilotProxy > Uninstall.\n" +
                "Docs:      docs/DEPLOYMENT.md",
            "macOS" =>
                "Install:   tar -xzf PrintPilotProxy-<version>-osx-<arch>.tar.gz && sudo ./printpilotproxy-<version>-osx-<arch>/install.sh\n" +
                "Start:     sudo launchctl kickstart system/com.printpilotproxy.service\n" +
                "Stop:      sudo launchctl bootout system/com.printpilotproxy.service\n" +
                "Upgrade:   run the newer package's install.sh; settings in /Library/Application Support/PrintPilotProxy are kept.\n" +
                "Remove:    sudo /opt/printpilotproxy/install.sh --uninstall   (add --purge to delete settings)\n" +
                "Note:      the binaries are not signed or notarized. Docs: docs/LINUX.md (macOS section)",
            _ =>
                "Install:   tar -xzf PrintPilotProxy-<version>-linux-<arch>.tar.gz && sudo ./printpilotproxy-<version>-linux-<arch>/install.sh\n" +
                "Start:     sudo systemctl start printpilotproxy     Stop: sudo systemctl stop printpilotproxy\n" +
                "Logs:      journalctl -u printpilotproxy -f      (or: printpilotproxy logs tail -f)\n" +
                "Upgrade:   run the newer package's install.sh; /etc/printpilotproxy and /var/lib/printpilotproxy are kept.\n" +
                "Remove:    sudo /opt/printpilotproxy/uninstall.sh      (add --purge to delete settings and state)\n" +
                "Manage:    sudo usermod -aG printpilotproxy <user>  lets <user> run this tool without sudo.\n" +
                "Firewall:  open TCP 3128 and UDP 37421 yourself (ufw/firewalld/nftables); see docs/LINUX.md"
        };
        c.Out.WriteLine(text);
        return Task.FromResult(ExitCodes.Success);
    }

    public static Task<int> VersionAsync(CommandContext c)
    {
        var version = typeof(Handlers).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        var platform = $"{c.Env.PlatformName} {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        if (c.Json)
        {
            c.WriteJson(new { version, platform, runtime = RuntimeInformation.FrameworkDescription });
        }
        else
        {
            c.Out.WriteLine($"PrintPilotProxy CLI {version} ({platform}, {RuntimeInformation.FrameworkDescription})");
        }

        return Task.FromResult(ExitCodes.Success);
    }

    public static Task<int> StandaloneAsync(CommandContext c)
        => c.Env.RunStandalone is null
            ? throw new CliException(ExitCodes.Failed, "The standalone engine is not available here.")
            : c.Env.RunStandalone(c);
}

/// <summary>
/// English texts of the security audit. The service sends resource keys (the management app translates them); the
/// command-line tool is English only and keeps its own copy, worded without Windows-only advice.
/// </summary>
public static class AuditText
{
    private static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal)
    {
        ["Sec.Check.Sec001.MsgPass"] = "The proxy is bound to a specific interface.",
        ["Sec.Check.Sec001.MsgFail"] = "The proxy listens on all interfaces (0.0.0.0). Bind it to a specific IP.",
        ["Sec.Check.Sec001.Fix"] = "Use 'listener set --mode address --address <ip>' or '--mode adapter --adapter <name>'.",
        ["Sec.Check.Sec002.MsgPass"] = "{0} allowed client(s) configured.",
        ["Sec.Check.Sec002.MsgFail"] = "Client access is set to allow all: anyone on the network can use the proxy.",
        ["Sec.Check.Sec002.MsgEmpty"] = "No allowed clients are configured. The proxy will reject all connections.",
        ["Sec.Check.Sec002.Fix"] = "Add clients with 'clients add', then 'access mode allow-list'.",
        ["Sec.Check.Sec002.FixEmpty"] = "Add at least one allowed client with 'clients add <ip-or-cidr>'.",
        ["Sec.Check.Sec003.MsgPass"] = "HTTPS interception is not implemented; HTTPS traffic is forwarded through a CONNECT tunnel.",
        ["Sec.Check.Sec004.MsgPass"] = "The proxy is bound to a specific interface.",
        ["Sec.Check.Sec004.MsgFail"] = "Consider restricting firewall access to the proxy port.",
        ["Sec.Check.Sec004.Fix"] = "Allow the proxy port only from the client addresses (Windows: 'firewall apply'; Linux/macOS: docs/LINUX.md).",
        ["Sec.Check.Sec005.MsgPass"] = "Destination ports restricted to: {0}",
        ["Sec.Check.Sec005.MsgFail"] = "Destination port restrictions are disabled; any destination port is allowed.",
        ["Sec.Check.Sec005.Fix"] = "Run 'ports restrict on'.",
        ["Sec.Check.Sec006.MsgPass"] = "No overly broad subnets configured.",
        ["Sec.Check.Sec006.MsgFailAllowAll"] = "Allow-all mode is enabled.",
        ["Sec.Check.Sec006.MsgFailBroad"] = "{0} broad subnet(s) detected: {1}",
        ["Sec.Check.Sec006.FixAllowAll"] = "Switch to allow-list mode ('access mode allow-list').",
        ["Sec.Check.Sec006.FixBroad"] = "Narrow client CIDR ranges to reduce the attack surface.",
        ["Sec.Check.Sec007.MsgPass"] = "The configuration is valid.",
        ["Sec.Check.Sec007.MsgFail"] = "{0} configuration error(s): {1}",
        ["Sec.Check.Sec007.Fix"] = "Fix the configuration errors listed above.",
        ["Sec.Check.Sec008.MsgPass"] = "Destinations are limited to {0} allowed host entries.",
        ["Sec.Check.Sec008.MsgOff"] = "Destination hosts are not restricted: an allowed client can reach any host, internal ones included, on an allowed port.",
        ["Sec.Check.Sec008.FixOff"] = "Optional: add hosts with 'hosts add', then 'hosts restrict on'."
    };

    public static string Name(SecurityCheck check) => check.Name;

    /// <summary>The English text for a key, with its arguments; an unknown key is shown as it is.</summary>
    public static string Format(string key, string[] args)
    {
        if (!Texts.TryGetValue(key, out var text))
        {
            return key;
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, text, args.Cast<object>().ToArray());
        }
        catch (FormatException)
        {
            return text;
        }
    }

    public static IEnumerable<string> Keys => Texts.Keys;
}
