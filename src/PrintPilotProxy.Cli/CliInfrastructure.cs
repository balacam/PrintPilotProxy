using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;

namespace PrintPilotProxy.Cli;

/// <summary>Process exit codes. Documented in the top-level help and docs/CLI.md; scripts may rely on them.</summary>
public static class ExitCodes
{
    public const int Success = 0;
    /// <summary>The service refused or could not carry out the operation.</summary>
    public const int Failed = 1;
    /// <summary>Unknown command, bad arguments or options.</summary>
    public const int Usage = 2;
    /// <summary>The service is not running or its management channel cannot be reached.</summary>
    public const int ServiceUnavailable = 3;
    /// <summary>This account may not use the management channel or run this command.</summary>
    public const int PermissionDenied = 4;
    /// <summary>The configuration (or an input value) is invalid; nothing was changed. Also: audit found a critical issue.</summary>
    public const int ValidationFailed = 5;
    /// <summary>A command that needs confirmation was declined, or run non-interactively without --yes.</summary>
    public const int NotConfirmed = 6;

    public static readonly (int Code, string Meaning)[] All =
    {
        (Success, "success"),
        (Failed, "the operation failed or the service refused it"),
        (Usage, "usage error (unknown command, bad argument or option)"),
        (ServiceUnavailable, "the service is not running or cannot be reached"),
        (PermissionDenied, "permission denied (use sudo / an administrator prompt, or join the printpilotproxy group)"),
        (ValidationFailed, "invalid configuration or value; nothing was changed (audit: a critical finding)"),
        (NotConfirmed, "confirmation declined, or --yes missing in a non-interactive run")
    };
}

/// <summary>Ends a command with an exit code and a message for stderr.</summary>
public sealed class CliException : Exception
{
    public CliException(int exitCode, string message, string? hint = null) : base(message)
    {
        ExitCode = exitCode;
        Hint = hint;
    }

    public int ExitCode { get; }
    public string? Hint { get; }
}

/// <summary>One option of a command. A null <see cref="ValueName"/> makes it a flag.</summary>
public sealed record OptionSpec(string Name, string? ValueName, string Description, string? Short = null);

/// <summary>A command: its name (possibly two words, e.g. "clients add"), help text and handler.</summary>
public sealed class CommandSpec
{
    public required string Name { get; init; }
    public required string Summary { get; init; }
    public string? Details { get; init; }
    /// <summary>Positional syntax shown in the usage line, e.g. "&lt;ip-or-cidr&gt;".</summary>
    public string Arguments { get; init; } = string.Empty;
    public int MinArgs { get; init; }
    public int MaxArgs { get; init; }
    public OptionSpec[] Options { get; init; } = Array.Empty<OptionSpec>();
    public required string[] Examples { get; init; }
    /// <summary>Accepts --json (read commands).</summary>
    public bool SupportsJson { get; init; }
    /// <summary>Asks for confirmation (or --yes) because it can cut clients off.</summary>
    public bool NeedsConfirmation { get; init; }
    /// <summary>Old names that keep working; not listed in the command table.</summary>
    public string[] Aliases { get; init; } = Array.Empty<string>();
    public required Func<CommandContext, Task<int>> Run { get; init; }

    public string Group => Name.Contains(' ') ? Name[..Name.IndexOf(' ')] : Name;
}

/// <summary>Everything a command touches outside itself, so tests can run commands against fakes.</summary>
public sealed class CliEnvironment
{
    public required TextWriter Out { get; init; }
    public required TextWriter Error { get; init; }
    public TextReader In { get; init; } = TextReader.Null;
    /// <summary>Both stdin and stdout are a terminal: prompts are possible.</summary>
    public bool IsInteractive { get; init; }
    /// <summary>stdout is a terminal (colour allowed unless NO_COLOR or --no-color).</summary>
    public bool OutputIsTerminal { get; init; }
    public bool NoColorEnvironment { get; init; }
    public string ProgramName { get; init; } = "printpilotproxy";
    public string PlatformName { get; init; } = "Linux";
    public required Func<IIpcClient> CreateClient { get; init; }
    public required Func<IPlatformServiceManager> CreateServiceManager { get; init; }
    public required Func<IPlatformPathProvider> CreatePaths { get; init; }
    /// <summary>Reads a secret from the terminal without echo. Null when not available.</summary>
    public Func<string, string?>? ReadSecret { get; init; }
    /// <summary>Description of the management endpoint, for messages.</summary>
    public string Endpoint { get; init; } = LocalIpcEndpoint.Describe();
    public CancellationToken Cancellation { get; init; }
    /// <summary>Runs the developer-only standalone engine (the 1.0 "start" command). Null in tests.</summary>
    public Func<CommandContext, Task<int>>? RunStandalone { get; init; }
}

/// <summary>A parsed invocation of one command.</summary>
public sealed class CommandContext : IAsyncDisposable
{
    public static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static readonly JsonSerializerOptions OutputJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private IIpcClient? _client;

    public CommandContext(CliEnvironment env, CommandSpec spec, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> options,
        bool json, bool yes, bool color)
    {
        Env = env;
        Spec = spec;
        Args = args;
        Options = options;
        Json = json;
        Yes = yes;
        Color = color;
    }

    public CliEnvironment Env { get; }
    public CommandSpec Spec { get; }
    public IReadOnlyList<string> Args { get; }
    public IReadOnlyDictionary<string, string?> Options { get; }
    public bool Json { get; }
    public bool Yes { get; }
    public bool Color { get; }
    public TextWriter Out => Env.Out;

    public bool Has(string option) => Options.ContainsKey(option);
    public string? Get(string option) => Options.TryGetValue(option, out var value) ? value : null;

    public int GetInt(string option, int min, int max)
    {
        var raw = Get(option);
        if (!int.TryParse(raw, out var value) || value < min || value > max)
        {
            throw new CliException(ExitCodes.Usage, $"--{option} must be a whole number from {min} to {max} (got '{raw}').");
        }

        return value;
    }

    public IIpcClient Client => _client ??= Env.CreateClient();

    /// <summary>Sends one request. Connection and permission failures become the documented exit codes.</summary>
    public async Task<IpcMessage> SendAsync(string type, string? payload = null, int? timeoutMs = null)
    {
        if (timeoutMs is not null && Client is LocalIpcClient local)
        {
            local.RequestTimeoutMs = timeoutMs.Value;
        }

        IpcMessage response;
        try
        {
            response = await Client.SendAsync(new IpcMessage { Type = type, Payload = payload }, Env.Cancellation);
        }
        catch (IpcConnectException ex) when (ex.Failure == IpcConnectFailure.PermissionDenied)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied: cannot open the management channel ({Env.Endpoint}).", PermissionHint());
        }
        catch (IpcConnectException)
        {
            throw new CliException(ExitCodes.ServiceUnavailable, $"The PrintPilotProxy service is not reachable ({Env.Endpoint}).", StartHint());
        }
        catch (UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.PermissionDenied, $"Permission denied: cannot open the management channel ({Env.Endpoint}).", PermissionHint());
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new CliException(ExitCodes.Failed, ex.Message);
        }

        if (response.Type == IpcMessageTypes.Error)
        {
            var message = response.Payload ?? "The service reported an error.";
            if (message.StartsWith("Access denied", StringComparison.OrdinalIgnoreCase))
            {
                throw new CliException(ExitCodes.PermissionDenied, message, PermissionHint());
            }

            throw new CliException(ExitCodes.Failed, message);
        }

        return response;
    }

    public async Task<T> GetAsync<T>(string type, string? payload = null, int? timeoutMs = null)
    {
        var response = await SendAsync(type, payload, timeoutMs);
        try
        {
            return JsonSerializer.Deserialize<T>(response.Payload ?? "null", WireJson)
                   ?? throw new CliException(ExitCodes.Failed, $"The service returned an empty {response.Type}.");
        }
        catch (JsonException ex)
        {
            throw new CliException(ExitCodes.Failed, $"The service returned an unreadable {response.Type}: {ex.Message}");
        }
    }

    public Task<ProxyConfiguration> GetConfigurationAsync() => GetAsync<ProxyConfiguration>(IpcMessageTypes.GetConfiguration);

    /// <summary>
    /// Read, change, validate locally, send back. The whole configuration travels, as the management app sends it, so
    /// settings this command does not touch are kept; the stored password stays behind its "(unchanged)" placeholder.
    /// </summary>
    public async Task<int> UpdateConfigurationAsync(Func<ProxyConfiguration, string?> change)
    {
        var configuration = await GetConfigurationAsync();
        var confirmation = change(configuration);
        var errors = PrintPilotProxy.Core.Validation.ConfigurationValidator.Validate(configuration);
        if (errors.Count > 0)
        {
            throw new CliException(ExitCodes.ValidationFailed, "The change was not applied: " + string.Join(" ", errors));
        }

        if (confirmation is not null)
        {
            await ConfirmAsync(confirmation);
        }

        return await ApplyConfigurationAsync(configuration);
    }

    public async Task<int> ApplyConfigurationAsync(ProxyConfiguration configuration)
    {
        configuration.LastModified = DateTimeOffset.UtcNow;
        var response = await SendAsync(IpcMessageTypes.UpdateConfiguration, JsonSerializer.Serialize(configuration, WireJson));
        Out.WriteLine(response.Payload ?? "Configuration applied.");
        return ExitCodes.Success;
    }

    /// <summary>
    /// States what will happen and asks. --yes skips the question; a non-interactive run without --yes is refused, so
    /// a script can never cut clients off by accident.
    /// </summary>
    public Task ConfirmAsync(string whatHappens)
    {
        if (Yes)
        {
            return Task.CompletedTask;
        }

        if (!Env.IsInteractive)
        {
            throw new CliException(ExitCodes.NotConfirmed,
                $"{whatHappens} This needs confirmation: run it again with --yes (stdin is not a terminal, so I cannot ask).");
        }

        Env.Out.WriteLine(whatHappens);
        Env.Out.Write("Continue? [y/N] ");
        Env.Out.Flush();
        var answer = Env.In.ReadLine()?.Trim();
        if (answer is not null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            return Task.CompletedTask;
        }

        throw new CliException(ExitCodes.NotConfirmed, "Cancelled; nothing was changed.");
    }

    public void WriteJson<T>(T value) => Out.WriteLine(JsonSerializer.Serialize(value, OutputJson));

    public string Paint(string text, ConsoleColor color)
    {
        if (!Color)
        {
            return text;
        }

        var code = color switch
        {
            ConsoleColor.Green => "32",
            ConsoleColor.Red => "31",
            ConsoleColor.Yellow => "33",
            _ => "0"
        };
        return $"\u001b[{code}m{text}\u001b[0m";
    }

    public string StartHint() => Env.PlatformName switch
    {
        "Windows" => "Start it with 'Start-Service PrintPilotProxy' in an administrator PowerShell, or check 'service status'.",
        "macOS" => "Start it with 'sudo launchctl kickstart system/com.printpilotproxy.service', or check 'service status'.",
        _ => "Start it with 'sudo systemctl start printpilotproxy', check 'service status', or see 'journalctl -u printpilotproxy'."
    };

    public string PermissionHint() => Env.PlatformName == "Windows"
        ? "Run the command from an administrator prompt (the service may require an administrator: Ipc:RequireAdministrator)."
        : "Run it with sudo, or add your account to the 'printpilotproxy' group (Linux: sudo usermod -aG printpilotproxy $USER; macOS: sudo dseditgroup -o edit -a $USER -t user printpilotproxy) and log in again.";

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }
    }
}

/// <summary>Plain aligned columns; no borders, so the output stays easy to grep and cut.</summary>
public static class Table
{
    public static void Write(TextWriter writer, string[] headers, IEnumerable<string[]> rows)
    {
        var all = new List<string[]> { headers };
        all.AddRange(rows);
        if (all.Count == 1)
        {
            writer.WriteLine("(none)");
            return;
        }

        var widths = new int[headers.Length];
        foreach (var row in all)
        {
            for (var i = 0; i < headers.Length && i < row.Length; i++)
            {
                widths[i] = Math.Max(widths[i], (row[i] ?? string.Empty).Length);
            }
        }

        foreach (var row in all)
        {
            var line = new StringBuilder();
            for (var i = 0; i < headers.Length; i++)
            {
                var cell = i < row.Length ? row[i] ?? string.Empty : string.Empty;
                line.Append(i == headers.Length - 1 ? cell : cell.PadRight(widths[i] + 2));
            }

            writer.WriteLine(line.ToString().TrimEnd());
        }
    }

    /// <summary>"Label:   value" lines with the values aligned.</summary>
    public static void WritePairs(TextWriter writer, IEnumerable<(string Label, string? Value)> pairs)
    {
        var list = pairs.ToList();
        var width = list.Count == 0 ? 0 : list.Max(p => p.Label.Length) + 2;
        foreach (var (label, value) in list)
        {
            writer.WriteLine((label + ":").PadRight(width + 1) + (value ?? "-"));
        }
    }
}
