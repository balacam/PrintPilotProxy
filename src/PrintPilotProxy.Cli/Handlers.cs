using System.Globalization;
using System.Net;
using System.Text.Json;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Cli;

/// <summary>Command handlers: status, lifecycle, configuration, listener.</summary>
public static partial class Handlers
{
    private static string Time(DateTimeOffset? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-";

    private static string YesNo(bool? value) => value switch { true => "yes", false => "no", _ => "-" };

    public static async Task<int> SimpleAsync(CommandContext c, string type)
    {
        var response = await c.SendAsync(type);
        c.Out.WriteLine(response.Payload ?? "Done.");
        return ExitCodes.Success;
    }

    public static async Task<int> StatusAsync(CommandContext c)
    {
        var status = await c.GetAsync<ProxyStatus>(IpcMessageTypes.GetStatus);
        if (c.Json)
        {
            c.WriteJson(status);
            return ExitCodes.Success;
        }

        var state = status.State switch
        {
            ProxyState.Running => c.Paint("Running", ConsoleColor.Green),
            ProxyState.Faulted => c.Paint("Faulted", ConsoleColor.Red),
            _ => c.Paint(status.State.ToString(), ConsoleColor.Yellow)
        };
        var pairs = new List<(string, string?)>
        {
            ("Engine", state),
            ("Listening on", string.IsNullOrWhiteSpace(status.ListeningAddress) ? "-" : status.ListeningAddress),
            ("Started", Time(status.StartedAt)),
            ("Uptime", status.Uptime is { } uptime ? $"{(int)uptime.TotalDays}d {uptime:hh\\:mm\\:ss}" : "-"),
            ("Active connections", status.ActiveConnections.ToString(CultureInfo.InvariantCulture)),
            ("Requests / errors", $"{status.TotalRequests} / {status.TotalErrors}"),
            ("Should run", YesNo(status.DesiredRunning)),
            ("Start retry pending", status.StartRetryPending == true
                ? $"yes (attempt {status.FailedStartAttempts}, next {Time(status.NextStartAttempt)})"
                : YesNo(status.StartRetryPending)),
            ("Last start error", status.LastStartError),
            ("Configuration error", status.ConfigurationError is null ? "none" : c.Paint(status.ConfigurationError, ConsoleColor.Red)),
            ("Discovery (UDP)", status.DiscoveryRunning is null ? "-" : status.DiscoveryRunning == true ? $"listening on {status.DiscoveryPort}" : "stopped"),
            ("Engine library", $"{status.EngineName} {status.EngineVersion}".Trim()),
            ("Service platform", status.Platform)
        };
        Table.WritePairs(c.Out, pairs);
        return ExitCodes.Success;
    }

    public static async Task<int> StopAsync(CommandContext c)
    {
        await c.ConfirmAsync("The proxy engine will stop: open tunnels are closed and clients cannot connect until 'start'.");
        return await SimpleAsync(c, IpcMessageTypes.StopProxy);
    }

    public static async Task<int> ConfigShowAsync(CommandContext c)
    {
        var configuration = await c.GetConfigurationAsync();
        // The human form is the JSON too: it is what config.json holds and what 'config import' reads.
        c.WriteJson(configuration);
        return ExitCodes.Success;
    }

    /// <summary>The reader used for files given on the command line: names or numbers for enums, like the service.</summary>
    internal static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) }
    };

    /// <summary>Reads a configuration file as the service would (PX-03: no stated mode means AllowList).</summary>
    internal static (ProxyConfiguration Configuration, List<string> Notes) ReadConfigurationFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            throw new CliException(ExitCodes.Usage, $"File not found: {path}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied reading {path}.");
        }

        var notes = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new CliException(ExitCodes.ValidationFailed, $"{path} does not hold a JSON object.");
            }

            var configuration = JsonSerializer.Deserialize<ProxyConfiguration>(json, FileJson)
                                ?? throw new CliException(ExitCodes.ValidationFailed, $"{path} holds no configuration.");
            configuration.Listener ??= new ListenerSettings();
            configuration.UpstreamProxy ??= new UpstreamProxySettings();
            configuration.ClientAccess ??= new ClientAccessSettings();
            configuration.ClientAccess.AllowedClients ??= new List<AllowedClient>();
            configuration.Security ??= new SecuritySettings();
            configuration.Security.AllowedDestinationPorts ??= new List<int>();
            configuration.Security.AllowedDestinationHosts ??= new List<string>();
            configuration.Logging ??= new LoggingSettings();
            configuration.Service ??= new ServiceSettings();
            configuration.Firewall ??= new FirewallSettings();
            configuration.Language ??= new LanguageSettings();

            var root = document.RootElement;
            var hasMode = TryGetProperty(root, "clientAccess", out var access) && access.ValueKind == JsonValueKind.Object && TryGetProperty(access, "mode", out _);
            if (!hasMode)
            {
                configuration.ClientAccess.Mode = ClientAccessMode.AllowList;
                notes.Add("The file states no clientAccess.mode; it is treated as AllowList (deny by default).");
            }

            return (configuration, notes);
        }
        catch (JsonException ex)
        {
            throw new CliException(ExitCodes.ValidationFailed, $"{path} is not valid JSON: {ex.Message}");
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public static async Task<int> ConfigValidateAsync(CommandContext c)
    {
        if (c.Args.Count == 1)
        {
            var (configuration, notes) = ReadConfigurationFile(c.Args[0]);
            foreach (var note in notes) c.Out.WriteLine($"Note: {note}");
            var errors = ConfigurationValidator.Validate(configuration);
            if (errors.Count > 0)
            {
                foreach (var error in errors) c.Env.Error.WriteLine(error);
                return ExitCodes.ValidationFailed;
            }

            c.Out.WriteLine("Configuration is valid.");
            return ExitCodes.Success;
        }

        var status = await c.GetAsync<ProxyStatus>(IpcMessageTypes.GetStatus);
        if (status.ConfigurationError is not null)
        {
            c.Env.Error.WriteLine($"The service cannot read its configuration: {status.ConfigurationError}");
            return ExitCodes.ValidationFailed;
        }

        var current = await c.GetConfigurationAsync();
        var serviceErrors = ConfigurationValidator.Validate(current);
        if (serviceErrors.Count > 0)
        {
            foreach (var error in serviceErrors) c.Env.Error.WriteLine(error);
            return ExitCodes.ValidationFailed;
        }

        c.Out.WriteLine("The service's configuration is valid.");
        return ExitCodes.Success;
    }

    public static async Task<int> ConfigExportAsync(CommandContext c)
    {
        var path = c.Args[0];
        if (File.Exists(path) && !c.Has("force"))
        {
            throw new CliException(ExitCodes.Usage, $"{path} already exists. Use --force to overwrite it.");
        }

        var configuration = await c.GetConfigurationAsync();
        var json = JsonSerializer.Serialize(configuration, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
        try
        {
            await File.WriteAllTextAsync(path, json + Environment.NewLine);
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied writing {path}.");
        }

        c.Out.WriteLine($"Configuration exported to {path} (the upstream password is not included).");
        return ExitCodes.Success;
    }

    public static async Task<int> ConfigImportAsync(CommandContext c)
    {
        var (configuration, notes) = ReadConfigurationFile(c.Args[0]);
        foreach (var note in notes) c.Out.WriteLine($"Note: {note}");

        // A ciphertext from another machine cannot be decrypted here; the placeholder keeps the stored password.
        if (!string.IsNullOrEmpty(configuration.UpstreamProxy.ProtectedPassword) &&
            configuration.UpstreamProxy.ProtectedPassword != ConfigurationSecrets.UnchangedSentinel)
        {
            c.Out.WriteLine("Note: the protected password in the file is ignored; the stored password is kept (set a new one with 'upstream set --password').");
        }

        configuration.UpstreamProxy.ProtectedPassword = ConfigurationSecrets.UnchangedSentinel;
        var errors = ConfigurationValidator.Validate(configuration);
        if (errors.Count > 0)
        {
            foreach (var error in errors) c.Env.Error.WriteLine(error);
            throw new CliException(ExitCodes.ValidationFailed, "The file is not a valid configuration; nothing was changed.");
        }

        await c.ConfirmAsync($"The whole configuration will be replaced by {c.Args[0]} ({DescribeAccess(configuration)}, listener {DescribeListener(configuration.Listener)}).");
        return await c.ApplyConfigurationAsync(configuration);
    }

    public static async Task<int> ConfigBackupsAsync(CommandContext c)
    {
        var backups = await c.GetAsync<List<ConfigurationBackupInfo>>(IpcMessageTypes.GetBackups);
        if (c.Json)
        {
            c.WriteJson(backups);
            return ExitCodes.Success;
        }

        Table.Write(c.Out, new[] { "NAME", "CREATED", "SIZE" },
            backups.Select(b => new[] { b.Name, Time(b.CreatedAt), $"{b.SizeBytes} B" }));
        return ExitCodes.Success;
    }

    public static async Task<int> ConfigRestoreAsync(CommandContext c)
    {
        var name = c.Args[0];
        if (name != Path.GetFileName(name))
        {
            throw new CliException(ExitCodes.Usage, "Give the backup name as listed by 'config backups', without a folder. To apply another file use 'config import'.");
        }

        await c.ConfirmAsync($"The configuration will be replaced by the backup {name}; the proxy restarts if the listener changes.");
        return await SimpleAsync(c, IpcMessageTypes.RestoreConfiguration, name);
    }

    private static async Task<int> SimpleAsync(CommandContext c, string type, string payload)
    {
        var response = await c.SendAsync(type, payload);
        c.Out.WriteLine(response.Payload ?? "Done.");
        return ExitCodes.Success;
    }

    internal static string DescribeAccess(ProxyConfiguration configuration)
        => configuration.ClientAccess.Mode == ClientAccessMode.AllowAll
            ? "allow-all"
            : $"allow-list with {configuration.ClientAccess.AllowedClients.Count(x => x.Enabled)} enabled client(s)";

    internal static string DescribeListener(ListenerSettings listener) => listener.Mode switch
    {
        ListenerMode.Auto => $"auto:{listener.Port}",
        ListenerMode.SpecificAddress => $"{listener.ListenAddress}:{listener.Port}",
        ListenerMode.SpecificAdapter => $"adapter {listener.AdapterName}:{listener.Port}",
        ListenerMode.AllInterfaces => $"0.0.0.0:{listener.Port}",
        _ => listener.Mode.ToString()
    };

    public static async Task<int> ListenerShowAsync(CommandContext c)
    {
        var listener = (await c.GetConfigurationAsync()).Listener;
        if (c.Json)
        {
            c.WriteJson(listener);
            return ExitCodes.Success;
        }

        Table.WritePairs(c.Out, new (string, string?)[]
        {
            ("Mode", ModeName(listener.Mode)),
            ("Address", listener.Mode == ListenerMode.SpecificAddress ? listener.ListenAddress : "-"),
            ("Adapter", listener.Mode == ListenerMode.SpecificAdapter ? listener.AdapterName : "-"),
            ("Port", listener.Port.ToString(CultureInfo.InvariantCulture)),
            ("Idle timeout", $"{listener.ConnectionTimeoutSeconds} s"),
            ("Max connections", listener.MaxConnections.ToString(CultureInfo.InvariantCulture))
        });
        return ExitCodes.Success;
    }

    internal static string ModeName(ListenerMode mode) => mode switch
    {
        ListenerMode.Auto => "auto",
        ListenerMode.SpecificAddress => "address",
        ListenerMode.SpecificAdapter => "adapter",
        ListenerMode.AllInterfaces => "all",
        _ => mode.ToString()
    };

    public static Task<int> ListenerSetAsync(CommandContext c)
    {
        if (!new[] { "mode", "address", "adapter", "port", "timeout", "max-connections" }.Any(c.Has))
        {
            throw new CliException(ExitCodes.Usage, "Nothing to change: give at least one option.", $"Usage: {CliApp.Usage(c.Env, c.Spec)}");
        }

        ListenerMode? mode = null;
        if (c.Has("mode"))
        {
            mode = c.Get("mode")?.ToLowerInvariant() switch
            {
                "auto" => ListenerMode.Auto,
                "address" => ListenerMode.SpecificAddress,
                "adapter" => ListenerMode.SpecificAdapter,
                "all" => ListenerMode.AllInterfaces,
                _ => throw new CliException(ExitCodes.Usage, $"--mode must be auto, address, adapter or all (got '{c.Get("mode")}').")
            };
        }

        if (c.Has("address") && !IPAddress.TryParse(c.Get("address"), out _))
        {
            throw new CliException(ExitCodes.ValidationFailed, $"'{c.Get("address")}' is not an IP address.");
        }

        var port = c.Has("port") ? c.GetInt("port", 1, 65535) : (int?)null;
        var timeout = c.Has("timeout") ? c.GetInt("timeout", 1, 86400) : (int?)null;
        var max = c.Has("max-connections") ? c.GetInt("max-connections", 1, 1_000_000) : (int?)null;

        return c.UpdateConfigurationAsync(configuration =>
        {
            var listener = configuration.Listener;
            var before = DescribeListener(listener);
            if (mode is not null) listener.Mode = mode.Value;
            if (c.Has("address")) listener.ListenAddress = c.Get("address");
            if (c.Has("adapter")) listener.AdapterName = c.Get("adapter");
            if (port is not null) listener.Port = port.Value;
            if (timeout is not null) listener.ConnectionTimeoutSeconds = timeout.Value;
            if (max is not null) listener.MaxConnections = max.Value;

            if (listener.Mode == ListenerMode.SpecificAddress && string.IsNullOrWhiteSpace(listener.ListenAddress))
            {
                throw new CliException(ExitCodes.Usage, "Mode 'address' needs --address <ip>.");
            }

            if (listener.Mode == ListenerMode.SpecificAdapter && string.IsNullOrWhiteSpace(listener.AdapterName))
            {
                throw new CliException(ExitCodes.Usage, "Mode 'adapter' needs --adapter <name> (see 'interfaces').");
            }

            var after = DescribeListener(listener);
            return before == after && port is null && mode is null
                ? null
                : $"The listener changes from {before} to {after}: the engine restarts, open tunnels are closed and clients must reach the new address.";
        });
    }

    public static async Task<int> InterfacesAsync(CommandContext c)
    {
        var interfaces = await c.GetAsync<List<DiscoveredNetworkInterface>>(IpcMessageTypes.GetNetworkInterfaces);
        if (c.Json)
        {
            c.WriteJson(interfaces);
            return ExitCodes.Success;
        }

        Table.Write(c.Out, new[] { "NAME", "TYPE", "PRIVATE", "ADDRESSES" },
            interfaces.Select(i => new[] { i.Name, i.InterfaceType, i.IsPrivate ? "yes" : "no", string.Join(", ", i.Addresses) }));
        return ExitCodes.Success;
    }
}
