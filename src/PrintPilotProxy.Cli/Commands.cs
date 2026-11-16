using static PrintPilotProxy.Cli.Handlers;

namespace PrintPilotProxy.Cli;

/// <summary>
/// Every command of the tool. Each one says what it does, takes and returns, with at least one example; the help
/// output, docs/CLI.md and the tests read this table.
/// </summary>
public static class Commands
{
    private static readonly OptionSpec Lines = new("lines", "<n>", "Number of entries to show.", "n");

    public static IReadOnlyList<CommandSpec> All { get; } = new List<CommandSpec>
    {
        // Service and engine state
        new()
        {
            Name = "status", Summary = "Show engine state, listeners, supervision, configuration errors and discovery",
            Details = "Reads the proxy status from the service: engine state, listening addresses, uptime and counters,\nwhether the proxy should run and a pending start retry, a config.json read error, and the UDP discovery listener.",
            SupportsJson = true, Examples = new[] { "status", "status --json" }, Run = StatusAsync
        },
        new()
        {
            Name = "start", Summary = "Start the proxy engine in the running service",
            Details = "Sets the desired state to running; the service retries failed starts in the background while\nService.AutoRestartOnFailure is on. This does not start the OS service itself (see 'service status').",
            Examples = new[] { "start" }, Run = c => SimpleAsync(c, Core.Models.IpcMessageTypes.StartProxy)
        },
        new()
        {
            Name = "stop", Summary = "Stop the proxy engine (clients are disconnected)", NeedsConfirmation = true,
            Details = "Stops the engine and discovery. The stop is kept: the service does not restart the engine until 'start'.\nOpen tunnels are closed and clients cannot connect until the proxy is started again.",
            Examples = new[] { "stop", "stop --yes" }, Run = StopAsync
        },
        new()
        {
            Name = "restart", Summary = "Restart the proxy engine with the stored configuration",
            Details = "Stops and starts the engine. Open tunnels are closed; clients reconnect.",
            Examples = new[] { "restart" }, Run = c => SimpleAsync(c, Core.Models.IpcMessageTypes.RestartProxy)
        },

        // Configuration
        new()
        {
            Name = "config show", Summary = "Print the current configuration as JSON",
            Details = "The stored upstream password is never shown; it appears as \"(unchanged)\".",
            SupportsJson = true, Examples = new[] { "config show" }, Run = ConfigShowAsync
        },
        new()
        {
            Name = "config validate", Summary = "Validate a configuration file, or the service's configuration",
            Arguments = "[file]", MaxArgs = 1, Aliases = new[] { "validate" },
            Details = "With a file: checks it locally, without changing anything (no service needed).\nWithout a file: asks the service whether its config.json is readable and valid.\nExit code 5 when invalid.",
            Examples = new[] { "config validate", "config validate ./config.json" }, Run = ConfigValidateAsync
        },
        new()
        {
            Name = "config export", Summary = "Write the current configuration to a file",
            Arguments = "<file>", MinArgs = 1, MaxArgs = 1,
            Options = new[] { new OptionSpec("force", null, "Overwrite an existing file.") },
            Details = "The password is exported as the \"(unchanged)\" placeholder, so the file holds no secret.",
            Examples = new[] { "config export ./printpilotproxy-config.json" }, Run = ConfigExportAsync
        },
        new()
        {
            Name = "config import", Summary = "Replace the configuration with the one in a file",
            Arguments = "<file>", MinArgs = 1, MaxArgs = 1, NeedsConfirmation = true,
            Details = "Validates the file, then applies it as a whole (the service backs up the current file first).\nA file without clientAccess.mode is imported as AllowList (deny by default). The stored upstream\npassword is kept; set a new one with 'upstream set --password'.",
            Examples = new[] { "config import ./printpilotproxy-config.json --yes" }, Run = ConfigImportAsync
        },
        new()
        {
            Name = "config backup", Summary = "Save a backup copy of the current configuration in the service",
            Examples = new[] { "config backup" }, Run = c => SimpleAsync(c, Core.Models.IpcMessageTypes.BackupConfiguration)
        },
        new()
        {
            Name = "config backups", Summary = "List the configuration backups kept by the service",
            SupportsJson = true, Examples = new[] { "config backups" }, Run = ConfigBackupsAsync
        },
        new()
        {
            Name = "config restore", Summary = "Apply a configuration backup by name",
            Arguments = "<backup-name>", MinArgs = 1, MaxArgs = 1, NeedsConfirmation = true,
            Details = "Takes a name from 'config backups' (no folder). The current configuration is backed up first.\nTo apply a file of your own, use 'config import'.",
            Examples = new[] { "config restore config_backup_20261116_101500_000.json --yes" }, Run = ConfigRestoreAsync
        },

        // Listener and interfaces
        new()
        {
            Name = "listener show", Summary = "Show where the proxy listens", SupportsJson = true,
            Examples = new[] { "listener show" }, Run = ListenerShowAsync
        },
        new()
        {
            Name = "listener set", Summary = "Change the listener mode, address, adapter, port, timeout or connection limit",
            NeedsConfirmation = true,
            Options = new[]
            {
                new OptionSpec("mode", "<auto|address|adapter|all>", "auto: every usable local address; address: one IP; adapter: the address of one adapter; all: 0.0.0.0."),
                new OptionSpec("address", "<ip>", "Listen address (mode address)."),
                new OptionSpec("adapter", "<name>", "Adapter name as listed by 'interfaces' (mode adapter)."),
                new OptionSpec("port", "<port>", "TCP port (default 3128; PrintPilot clients learn it through discovery)."),
                new OptionSpec("timeout", "<seconds>", "Idle connection timeout in seconds."),
                new OptionSpec("max-connections", "<n>", "Connection count that triggers a warning.")
            },
            Details = "Changing the listener restarts the engine: open tunnels are closed and clients reconnect to the new address.",
            Examples = new[] { "listener set --mode adapter --adapter eth0 --yes", "listener set --mode address --address 192.168.10.10 --port 3128" },
            Run = ListenerSetAsync
        },
        new()
        {
            Name = "interfaces", Summary = "List network adapters and their usable addresses", SupportsJson = true,
            Examples = new[] { "interfaces" }, Run = InterfacesAsync
        },

        // Client access
        new()
        {
            Name = "clients list", Summary = "List allowed clients", SupportsJson = true,
            Examples = new[] { "clients list" }, Run = ClientsListAsync
        },
        new()
        {
            Name = "clients add", Summary = "Allow a client IP address or CIDR range",
            Arguments = "<ip-or-cidr>", MinArgs = 1, MaxArgs = 1,
            Options = new[]
            {
                new OptionSpec("name", "<name>", "A label for the entry."),
                new OptionSpec("description", "<text>", "A longer note."),
                new OptionSpec("disabled", null, "Add the entry disabled.")
            },
            Examples = new[] { "clients add 192.168.10.25 --name \"Front desk PC\"", "clients add 10.20.0.0/24 --name Ward-3" },
            Run = ClientsAddAsync
        },
        new()
        {
            Name = "clients remove", Summary = "Remove an allowed client (by address or id)",
            Arguments = "<ip-or-cidr|id>", MinArgs = 1, MaxArgs = 1, NeedsConfirmation = true,
            Details = "Asks for confirmation when this removes the last enabled client in allow-list mode, which refuses everyone.",
            Examples = new[] { "clients remove 192.168.10.25" }, Run = ClientsRemoveAsync
        },
        new()
        {
            Name = "clients enable", Summary = "Enable an allowed client entry",
            Arguments = "<ip-or-cidr|id>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "clients enable 192.168.10.25" }, Run = c => ClientsSetEnabledAsync(c, true)
        },
        new()
        {
            Name = "clients disable", Summary = "Disable an allowed client entry without removing it",
            Arguments = "<ip-or-cidr|id>", MinArgs = 1, MaxArgs = 1, NeedsConfirmation = true,
            Examples = new[] { "clients disable 192.168.10.25" }, Run = c => ClientsSetEnabledAsync(c, false)
        },
        new()
        {
            Name = "access mode", Summary = "Set client access to allow-list or allow-all",
            Arguments = "<allow-list|allow-all>", MinArgs = 1, MaxArgs = 1, NeedsConfirmation = true,
            Details = "allow-list (recommended): only listed clients may connect. allow-all: anyone who can reach the port.",
            Examples = new[] { "access mode allow-list --yes" }, Run = AccessModeAsync
        },

        // Destination policy
        new()
        {
            Name = "ports list", Summary = "List allowed destination ports", SupportsJson = true,
            Examples = new[] { "ports list" }, Run = PortsListAsync
        },
        new()
        {
            Name = "ports add", Summary = "Allow a destination port", Arguments = "<port>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "ports add 25" }, Run = c => PortsChangeAsync(c, add: true)
        },
        new()
        {
            Name = "ports remove", Summary = "Remove an allowed destination port", Arguments = "<port>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "ports remove 80" }, Run = c => PortsChangeAsync(c, add: false)
        },
        new()
        {
            Name = "ports restrict", Summary = "Turn the destination port restriction on or off",
            Arguments = "<on|off>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "ports restrict on" }, Run = PortsRestrictAsync
        },
        new()
        {
            Name = "hosts list", Summary = "List allowed destination hosts", SupportsJson = true,
            Examples = new[] { "hosts list" }, Run = HostsListAsync
        },
        new()
        {
            Name = "hosts add", Summary = "Allow a destination host (name, *.domain, IP or CIDR)",
            Arguments = "<host>", MinArgs = 1, MaxArgs = 1,
            Details = "Matched against the host the client asks for; not DNS-pinned (see docs/SECURITY.md).",
            Examples = new[] { "hosts add smtp.office365.com", "hosts add *.sendgrid.net" }, Run = c => HostsChangeAsync(c, add: true)
        },
        new()
        {
            Name = "hosts remove", Summary = "Remove an allowed destination host", Arguments = "<host>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "hosts remove smtp.office365.com" }, Run = c => HostsChangeAsync(c, add: false)
        },
        new()
        {
            Name = "hosts restrict", Summary = "Turn the destination host allow list on or off",
            Arguments = "<on|off>", MinArgs = 1, MaxArgs = 1,
            Details = "With 'on', only the listed hosts can be reached; an empty list then refuses every destination.",
            Examples = new[] { "hosts restrict on" }, Run = HostsRestrictAsync
        },
        new()
        {
            Name = "auth", Summary = "Require PrintPilot-HMAC authentication (on|off) or show it (status)",
            Arguments = "<on|off|status>", MinArgs = 1, MaxArgs = 1, SupportsJson = true,
            Details = "With 'on', clients must send a valid Proxy-Authorization: PrintPilot-HMAC header; others get 407.",
            Examples = new[] { "auth status", "auth on" }, Run = AuthAsync
        },

        // Upstream proxy
        new()
        {
            Name = "upstream show", Summary = "Show the upstream (corporate) proxy settings", SupportsJson = true,
            Examples = new[] { "upstream show" }, Run = UpstreamShowAsync
        },
        new()
        {
            Name = "upstream set", Summary = "Send traffic through an upstream proxy",
            Options = new[]
            {
                new OptionSpec("host", "<host>", "Upstream proxy host name or IP (required)."),
                new OptionSpec("port", "<port>", "Upstream proxy port (default 8080)."),
                new OptionSpec("user", "<name>", "User name for Basic authentication."),
                new OptionSpec("password", null, "Prompt for the password (no echo). The password is never taken as an argument."),
                new OptionSpec("password-stdin", null, "Read the password from the first line of stdin."),
                new OptionSpec("no-password", null, "Remove the stored password.")
            },
            Details = "Without --password, --password-stdin or --no-password the stored password is kept.\nThe service encrypts the password (DPAPI on Windows, its key file on Linux/macOS).",
            Examples = new[] { "upstream set --host proxy.corp.local --port 8080 --user svc-print --password", "$ printf '%s\\n' \"$PW\" | printpilotproxy upstream set --host proxy.corp.local --user svc-print --password-stdin" },
            Run = UpstreamSetAsync
        },
        new()
        {
            Name = "upstream clear", Summary = "Connect directly again (remove the upstream proxy and its password)",
            Examples = new[] { "upstream clear" }, Run = UpstreamClearAsync
        },

        // Logs and requests
        new()
        {
            Name = "logs tail", Summary = "Show the end of the service log", Options = new[] { Lines, new OptionSpec("follow", null, "Keep printing new lines (Ctrl+C to stop).", "f") },
            Details = "Reads the newest service log file directly (Linux: /var/log/printpilotproxy, macOS: /Library/Logs/PrintPilotProxy,\nWindows: C:\\ProgramData\\PrintPilotProxy\\logs). On Linux the journal has the same lines: journalctl -u printpilotproxy.",
            Examples = new[] { "logs tail -n 100", "logs tail -f" }, Run = LogsTailAsync
        },
        new()
        {
            Name = "logs level", Summary = "Set the service log level (applies without a restart)",
            Arguments = "<Verbose|Debug|Information|Warning|Error|Fatal>", MinArgs = 1, MaxArgs = 1,
            Examples = new[] { "logs level Debug", "logs level Information" }, Run = LogsLevelAsync
        },
        new()
        {
            Name = "requests", Summary = "Show recent proxy requests", Options = new[] { Lines }, SupportsJson = true,
            Examples = new[] { "requests -n 20" }, Run = RequestsAsync
        },

        // Checks
        new()
        {
            Name = "diagnostics", Summary = "Run the service's diagnostic checks", SupportsJson = true,
            Details = "Exit code 1 when a check fails.", Examples = new[] { "diagnostics" }, Run = DiagnosticsAsync
        },
        new()
        {
            Name = "internet-test", Summary = "Test internet access from the service (through the upstream proxy if set)",
            Examples = new[] { "internet-test" }, Run = InternetTestAsync
        },
        new()
        {
            Name = "audit", Summary = "Run the security audit of the configuration", SupportsJson = true,
            Details = "Exit code 5 when a check is critical.", Examples = new[] { "audit", "audit --json" }, Run = AuditAsync
        },

        // Firewall and OS service
        new()
        {
            Name = "firewall status", Summary = "Show the managed firewall rules (Windows) or explain the manual setup", SupportsJson = true,
            Examples = new[] { "firewall status" }, Run = FirewallStatusAsync
        },
        new()
        {
            Name = "firewall apply", Summary = "Create or update the managed firewall rules (Windows only)",
            Examples = new[] { "firewall apply" }, Run = c => FirewallChangeAsync(c, Core.Models.IpcMessageTypes.ApplyFirewallRule)
        },
        new()
        {
            Name = "firewall remove", Summary = "Remove the managed firewall rules (Windows only)", NeedsConfirmation = true,
            Examples = new[] { "firewall remove --yes" }, Run = c => FirewallChangeAsync(c, Core.Models.IpcMessageTypes.RemoveFirewallRule)
        },
        new()
        {
            Name = "service status", Summary = "Show the operating-system service (Windows Service, systemd unit, launchd daemon)",
            SupportsJson = true, Details = "Works without the management channel, so it also answers when the service is stopped.",
            Examples = new[] { "service status" }, Run = ServiceStatusAsync
        },
        new()
        {
            Name = "service install-hint", Summary = "Print how to install, start, upgrade and remove the service on this OS",
            Examples = new[] { "service install-hint" }, Run = ServiceInstallHintAsync
        },
        new()
        {
            Name = "version", Summary = "Print the tool version and platform", SupportsJson = true,
            Examples = new[] { "version" }, Run = VersionAsync
        },
        new()
        {
            Name = "standalone", Summary = "Developer tool: run a throwaway engine on 127.0.0.1:8080 in this console",
            Details = "Not for production: no service, no configuration file, only 127.0.0.1 may connect. This was the\n'start' command up to 1.1.0 development; 'start' now starts the engine in the installed service.",
            Examples = new[] { "standalone" }, Run = StandaloneAsync
        }
    };
}
