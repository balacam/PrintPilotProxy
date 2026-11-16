namespace PrintPilotProxy.Cli;

/// <summary>
/// Parses the command line, prints help and runs a command.
/// <para>
/// The parser is hand-written on purpose: the grammar is small (one or two command words, positional arguments,
/// <c>--option value</c> / <c>--option=value</c> / flags), and owning it keeps the help layout, the error messages and the
/// exit codes exactly as documented, with no extra dependency in a binary that ships to headless servers. Every
/// command is a <see cref="CommandSpec"/> in <see cref="Commands"/>, so the help, docs/CLI.md and the tests are all
/// driven from the same table.
/// </para>
/// </summary>
public static class CliApp
{
    public static readonly OptionSpec[] GlobalOptions =
    {
        new("json", null, "Print machine-readable JSON (read commands)."),
        new("yes", null, "Do not ask for confirmation (required for disruptive commands in scripts).", "y"),
        new("no-color", null, "Do not colour the output (also: the NO_COLOR environment variable, or output that is not a terminal)."),
        new("help", null, "Show help for the command.", "h")
    };

    public static async Task<int> RunAsync(string[] args, CliEnvironment env, IReadOnlyList<CommandSpec>? commands = null)
    {
        commands ??= Commands.All;
        try
        {
            return await RunCoreAsync(args, env, commands);
        }
        catch (CliException ex)
        {
            WriteError(env, ex.Message, ex.Hint);
            return ex.ExitCode;
        }
        catch (OperationCanceledException) when (env.Cancellation.IsCancellationRequested)
        {
            return ExitCodes.Failed;
        }
    }

    private static async Task<int> RunCoreAsync(string[] args, CliEnvironment env, IReadOnlyList<CommandSpec> commands)
    {
        if (args.Length == 0)
        {
            WriteTopLevelHelp(env, commands);
            return ExitCodes.Success;
        }

        var words = args.TakeWhile(a => !a.StartsWith('-')).ToList();
        if (words.Count > 0 && words[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            return HelpFor(env, commands, string.Join(' ', words.Skip(1)));
        }

        var (spec, consumed) = Match(commands, args);
        if (spec is null)
        {
            if (args[0] is "--help" or "-h")
            {
                WriteTopLevelHelp(env, commands);
                return ExitCodes.Success;
            }

            if (args[0] is "--version")
            {
                return await Commands.All.First(c => c.Name == "version").Run(new CommandContext(env, Commands.All.First(c => c.Name == "version"),
                    Array.Empty<string>(), new Dictionary<string, string?>(), false, false, false));
            }

            var group = commands.Where(c => c.Group.Equals(args[0], StringComparison.OrdinalIgnoreCase) && c.Name.Contains(' ')).ToList();
            if (group.Count > 0)
            {
                var wantsHelp = args.Skip(1).Any(a => a is "--help" or "-h");
                if (!wantsHelp)
                {
                    var sub = args.Length > 1 && !args[1].StartsWith('-') ? $"'{args[1]}' is not a subcommand of '{group[0].Group}'." : $"'{group[0].Group}' needs a subcommand.";
                    env.Error.WriteLine($"Error: {sub}");
                }

                var writer = wantsHelp ? env.Out : env.Error;
                writer.WriteLine();
                WriteCommandList(writer, env, group);
                writer.WriteLine();
                writer.WriteLine($"Run '{env.ProgramName} help {group[0].Group} <subcommand>' for details.");
                return wantsHelp ? ExitCodes.Success : ExitCodes.Usage;
            }

            var attempted = string.Join(' ', words.Take(2));
            var suggestion = Suggest(commands, attempted);
            throw new CliException(ExitCodes.Usage, $"Unknown command '{attempted}'.",
                suggestion is null ? $"Run '{env.ProgramName} help' to list the commands." : $"Did you mean: {env.ProgramName} {suggestion.Name} {suggestion.Arguments}".TrimEnd());
        }

        var rest = args.Skip(consumed).ToList();
        var parsed = ParseArguments(spec, rest, env);
        if (parsed.Help)
        {
            WriteCommandHelp(env.Out, env, spec);
            return ExitCodes.Success;
        }

        if (parsed.Options.ContainsKey("password") && parsed.Positionals.Count > spec.MaxArgs)
        {
            // "--password secret": refuse with the reason rather than a generic argument-count error.
            throw new CliException(ExitCodes.Usage,
                "Passwords are never accepted as command-line arguments. --password prompts for it; scripts use --password-stdin.",
                $"Usage: {Usage(env, spec)}");
        }

        if (parsed.Positionals.Count < spec.MinArgs || parsed.Positionals.Count > spec.MaxArgs)
        {
            var expected = spec.MinArgs == spec.MaxArgs ? $"{spec.MinArgs}" : $"{spec.MinArgs} to {spec.MaxArgs}";
            throw new CliException(ExitCodes.Usage,
                $"'{spec.Name}' takes {expected} argument(s), got {parsed.Positionals.Count}.",
                $"Usage: {Usage(env, spec)}");
        }

        if (parsed.Json && !spec.SupportsJson)
        {
            throw new CliException(ExitCodes.Usage, $"'{spec.Name}' has no JSON output.", $"Usage: {Usage(env, spec)}");
        }

        var color = env.OutputIsTerminal && !env.NoColorEnvironment && !parsed.NoColor && !parsed.Json;
        await using var context = new CommandContext(env, spec, parsed.Positionals, parsed.Options, parsed.Json, parsed.Yes, color);
        return await spec.Run(context);
    }

    /// <summary>The longest command name (up to two words) or alias that the leading words spell.</summary>
    public static (CommandSpec? Spec, int Consumed) Match(IReadOnlyList<CommandSpec> commands, IReadOnlyList<string> args)
    {
        for (var length = Math.Min(2, args.Count); length >= 1; length--)
        {
            if (args.Take(length).Any(a => a.StartsWith('-')))
            {
                continue;
            }

            var candidate = string.Join(' ', args.Take(length)).ToLowerInvariant();
            var spec = commands.FirstOrDefault(c => c.Name == candidate || c.Aliases.Contains(candidate));
            if (spec is not null)
            {
                return (spec, length);
            }
        }

        return (null, 0);
    }

    public sealed record Parsed(List<string> Positionals, Dictionary<string, string?> Options, bool Json, bool Yes, bool NoColor, bool Help);

    public static Parsed ParseArguments(CommandSpec spec, IReadOnlyList<string> args, CliEnvironment env)
    {
        var positionals = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        bool json = false, yes = false, noColor = false, help = false;
        var onlyPositionals = false;

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (onlyPositionals || token == "-" || !token.StartsWith('-') || IsNegativeNumber(token))
            {
                positionals.Add(token);
                continue;
            }

            if (token == "--")
            {
                onlyPositionals = true;
                continue;
            }

            string name;
            string? inlineValue = null;
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                name = token[2..];
                var eq = name.IndexOf('=');
                if (eq >= 0)
                {
                    inlineValue = name[(eq + 1)..];
                    name = name[..eq];
                }
            }
            else
            {
                var shortName = token[1..];
                var match = spec.Options.Concat(GlobalOptions).FirstOrDefault(o => o.Short == shortName);
                if (match is null)
                {
                    throw UnknownOption(env, spec, token);
                }

                name = match.Name;
            }

            // A password must never be visible in the process list or the shell history.
            if (name is "password" && inlineValue is not null)
            {
                throw new CliException(ExitCodes.Usage,
                    "Passwords are never accepted as command-line arguments. Use --password to be prompted, or --password-stdin.",
                    $"Usage: {Usage(env, spec)}");
            }

            switch (name)
            {
                case "json": json = true; continue;
                case "yes": yes = true; continue;
                case "no-color": noColor = true; continue;
                case "help": help = true; continue;
            }

            var option = spec.Options.FirstOrDefault(o => o.Name == name) ?? throw UnknownOption(env, spec, token);
            if (option.ValueName is null)
            {
                if (inlineValue is not null)
                {
                    throw new CliException(ExitCodes.Usage, $"--{name} does not take a value.", $"Usage: {Usage(env, spec)}");
                }

                options[name] = null;
                continue;
            }

            if (inlineValue is null)
            {
                if (i + 1 >= args.Count)
                {
                    throw new CliException(ExitCodes.Usage, $"--{name} needs a value ({option.ValueName}).", $"Usage: {Usage(env, spec)}");
                }

                inlineValue = args[++i];
            }

            options[name] = inlineValue;
        }

        return new Parsed(positionals, options, json, yes, noColor, help);
    }

    private static bool IsNegativeNumber(string token) => token.Length > 1 && token[0] == '-' && char.IsDigit(token[1]);

    private static CliException UnknownOption(CliEnvironment env, CommandSpec spec, string token)
        => new(ExitCodes.Usage, $"Unknown option '{token}' for '{spec.Name}'.", $"Usage: {Usage(env, spec)}");

    public static string Usage(CliEnvironment env, CommandSpec spec)
    {
        var parts = new List<string> { env.ProgramName, spec.Name };
        if (!string.IsNullOrEmpty(spec.Arguments)) parts.Add(spec.Arguments);
        foreach (var option in spec.Options)
        {
            parts.Add(option.ValueName is null ? $"[--{option.Name}]" : $"[--{option.Name} {option.ValueName}]");
        }

        if (spec.SupportsJson) parts.Add("[--json]");
        if (spec.NeedsConfirmation) parts.Add("[--yes]");
        return string.Join(' ', parts);
    }

    private static int HelpFor(CliEnvironment env, IReadOnlyList<CommandSpec> commands, string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            WriteTopLevelHelp(env, commands);
            return ExitCodes.Success;
        }

        var topicWords = topic.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (spec, consumed) = Match(commands, topicWords);
        if (spec is not null && consumed == topicWords.Length)
        {
            WriteCommandHelp(env.Out, env, spec);
            return ExitCodes.Success;
        }

        var group = commands.Where(c => c.Group.Equals(topic.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (group.Count > 0)
        {
            WriteCommandList(env.Out, env, group);
            env.Out.WriteLine();
            env.Out.WriteLine($"Run '{env.ProgramName} help {group[0].Group} <subcommand>' for details.");
            return ExitCodes.Success;
        }

        var suggestion = Suggest(commands, topic);
        throw new CliException(ExitCodes.Usage, $"No help for '{topic}': there is no such command.",
            suggestion is null ? $"Run '{env.ProgramName} help' to list the commands." : $"Did you mean: {env.ProgramName} help {suggestion.Name}");
    }

    public static void WriteTopLevelHelp(CliEnvironment env, IReadOnlyList<CommandSpec> commands)
    {
        var w = env.Out;
        w.WriteLine($"{env.ProgramName} - manage the PrintPilotProxy service");
        w.WriteLine();
        w.WriteLine($"Usage: {env.ProgramName} <command> [arguments] [options]");
        w.WriteLine();
        w.WriteLine("Commands:");
        WriteCommandList(w, env, commands);
        w.WriteLine();
        w.WriteLine("Global options:");
        WriteOptions(w, GlobalOptions);
        w.WriteLine();
        w.WriteLine("Exit codes:");
        foreach (var (code, meaning) in ExitCodes.All)
        {
            w.WriteLine($"  {code}  {meaning}");
        }

        w.WriteLine();
        w.WriteLine($"Run '{env.ProgramName} help <command>' or '{env.ProgramName} <command> --help' for details and examples.");
    }

    private static void WriteCommandList(TextWriter w, CliEnvironment env, IEnumerable<CommandSpec> commands)
    {
        var list = commands.ToList();
        var width = list.Max(c => c.Name.Length) + 2;
        foreach (var command in list)
        {
            w.WriteLine($"  {command.Name.PadRight(width)}{command.Summary}");
        }
    }

    private static void WriteOptions(TextWriter w, IEnumerable<OptionSpec> options)
    {
        var list = options.Select(o => (Text: (o.Short is null ? "    " : $"-{o.Short}, ") + "--" + o.Name + (o.ValueName is null ? "" : " " + o.ValueName), o.Description)).ToList();
        var width = list.Max(o => o.Text.Length) + 2;
        foreach (var (text, description) in list)
        {
            w.WriteLine($"  {text.PadRight(width)}{description}");
        }
    }

    public static void WriteCommandHelp(TextWriter w, CliEnvironment env, CommandSpec spec)
    {
        w.WriteLine($"{env.ProgramName} {spec.Name} - {spec.Summary}");
        w.WriteLine();
        w.WriteLine($"Usage: {Usage(env, spec)}");
        if (!string.IsNullOrWhiteSpace(spec.Details))
        {
            w.WriteLine();
            foreach (var line in spec.Details.Split('\n'))
            {
                w.WriteLine(line.TrimEnd());
            }
        }

        var options = spec.Options.ToList();
        if (spec.SupportsJson) options.Add(GlobalOptions[0]);
        if (spec.NeedsConfirmation) options.Add(GlobalOptions[1]);
        if (options.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("Options:");
            WriteOptions(w, options);
        }

        if (spec.Aliases.Length > 0)
        {
            w.WriteLine();
            w.WriteLine($"Also accepted as: {string.Join(", ", spec.Aliases)}");
        }

        w.WriteLine();
        w.WriteLine(spec.Examples.Length == 1 ? "Example:" : "Examples:");
        foreach (var example in spec.Examples)
        {
            // An example written as "$ ..." is a whole shell line (a pipe into the tool) and is printed as it is.
            w.WriteLine(example.StartsWith("$ ", StringComparison.Ordinal) ? $"  {example[2..]}" : $"  {env.ProgramName} {example}");
        }
    }

    /// <summary>The command closest to what was typed (edit distance), if it is close enough to be a typo.</summary>
    public static CommandSpec? Suggest(IReadOnlyList<CommandSpec> commands, string typed)
    {
        typed = typed.Trim().ToLowerInvariant();
        if (typed.Length == 0)
        {
            return null;
        }

        var best = commands
            .Select(c => (Spec: c, Distance: Math.Min(Distance(typed, c.Name), Distance(typed.Split(' ')[0], c.Group) + (c.Name.Contains(' ') ? 1 : 0))))
            .OrderBy(x => x.Distance)
            .ThenBy(x => x.Spec.Name.Length)
            .First();
        return best.Distance <= Math.Max(2, typed.Length / 3) ? best.Spec : null;
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    // A swapped pair of letters ("stauts") is one typo, not two.
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }

    private static void WriteError(CliEnvironment env, string message, string? hint)
    {
        env.Error.WriteLine($"Error: {message}");
        if (!string.IsNullOrWhiteSpace(hint))
        {
            env.Error.WriteLine(hint);
        }
    }
}
