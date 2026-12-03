using System.Globalization;
using System.Text.Json;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Cli;

/// <summary>Command handlers: clients, access mode, ports, hosts, authentication, upstream proxy.</summary>
public static partial class Handlers
{
    public static async Task<int> ClientsListAsync(CommandContext c)
    {
        var access = (await c.GetConfigurationAsync()).ClientAccess;
        if (c.Json)
        {
            c.WriteJson(access);
            return ExitCodes.Success;
        }

        c.Out.WriteLine($"Access mode: {(access.Mode == ClientAccessMode.AllowAll ? "allow-all (every client may connect)" : "allow-list")}");
        Table.Write(c.Out, new[] { "ADDRESS", "NAME", "ENABLED", "ID" },
            access.AllowedClients.Select(x => new[] { x.IpOrCidr, x.Name, x.Enabled ? "yes" : "no", x.Id }));
        return ExitCodes.Success;
    }

    public static Task<int> ClientsAddAsync(CommandContext c)
    {
        var address = c.Args[0].Trim();
        if (!NetworkValidator.IsValidIpOrCidr(address))
        {
            throw new CliException(ExitCodes.ValidationFailed, $"'{address}' is not an IP address or CIDR range (e.g. 192.168.10.25 or 10.20.0.0/24).");
        }

        return c.UpdateConfigurationAsync(configuration =>
        {
            if (configuration.ClientAccess.AllowedClients.Any(x => string.Equals(x.IpOrCidr, address, StringComparison.OrdinalIgnoreCase)))
            {
                throw new CliException(ExitCodes.Failed, $"{address} is already in the list.");
            }

            configuration.ClientAccess.AllowedClients.Add(new AllowedClient
            {
                IpOrCidr = address,
                // The validator requires a unique, non-empty name; the address is the natural default.
                Name = string.IsNullOrWhiteSpace(c.Get("name")) ? address : c.Get("name")!,
                Description = c.Get("description") ?? string.Empty,
                Enabled = !c.Has("disabled")
            });
            var warning = address.Contains('/') ? NetworkValidator.GetBroadSubnetWarning(address) : null;
            if (warning is not null) c.Out.WriteLine($"Warning: {warning}");
            if (configuration.ClientAccess.Mode == ClientAccessMode.AllowAll)
            {
                c.Out.WriteLine("Note: access mode is allow-all, so the list has no effect until 'access mode allow-list'.");
            }

            return null;
        });
    }

    private static AllowedClient FindClient(ProxyConfiguration configuration, string key)
        => configuration.ClientAccess.AllowedClients.FirstOrDefault(x =>
               string.Equals(x.IpOrCidr, key, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Id, key, StringComparison.OrdinalIgnoreCase))
           ?? throw new CliException(ExitCodes.Failed, $"No allowed client matches '{key}' (see 'clients list').");

    /// <summary>True when the change leaves an allow list without any enabled entry: nobody can connect.</summary>
    private static bool CutsEveryoneOff(ProxyConfiguration configuration)
        => configuration.ClientAccess.Mode == ClientAccessMode.AllowList && !configuration.ClientAccess.AllowedClients.Any(x => x.Enabled);

    public static Task<int> ClientsRemoveAsync(CommandContext c)
        => c.UpdateConfigurationAsync(configuration =>
        {
            var client = FindClient(configuration, c.Args[0]);
            configuration.ClientAccess.AllowedClients.Remove(client);
            return CutsEveryoneOff(configuration)
                ? $"{client.IpOrCidr} is the last enabled client: after removing it the proxy refuses every client."
                : null;
        });

    public static Task<int> ClientsSetEnabledAsync(CommandContext c, bool enabled)
        => c.UpdateConfigurationAsync(configuration =>
        {
            var client = FindClient(configuration, c.Args[0]);
            client.Enabled = enabled;
            client.ModifiedAt = DateTimeOffset.UtcNow;
            return !enabled && CutsEveryoneOff(configuration)
                ? $"{client.IpOrCidr} is the last enabled client: after disabling it the proxy refuses every client."
                : null;
        });

    public static Task<int> AccessModeAsync(CommandContext c)
    {
        var mode = c.Args[0].ToLowerInvariant() switch
        {
            "allow-list" or "allowlist" => ClientAccessMode.AllowList,
            "allow-all" or "allowall" => ClientAccessMode.AllowAll,
            _ => throw new CliException(ExitCodes.Usage, $"Mode must be allow-list or allow-all (got '{c.Args[0]}').", $"Usage: {CliApp.Usage(c.Env, c.Spec)}")
        };

        return c.UpdateConfigurationAsync(configuration =>
        {
            if (configuration.ClientAccess.Mode == mode)
            {
                return null;
            }

            configuration.ClientAccess.Mode = mode;
            return mode == ClientAccessMode.AllowAll
                ? "Every client that can reach the proxy port will be accepted (allow-all). Use this only on an isolated network."
                : $"Only the {configuration.ClientAccess.AllowedClients.Count(x => x.Enabled)} enabled client(s) in the list will be accepted; every other client is refused.";
        });
    }

    private static bool ParseOnOff(CommandContext c) => c.Args[0].ToLowerInvariant() switch
    {
        "on" or "true" or "yes" => true,
        "off" or "false" or "no" => false,
        _ => throw new CliException(ExitCodes.Usage, $"Expected on or off (got '{c.Args[0]}').", $"Usage: {CliApp.Usage(c.Env, c.Spec)}")
    };

    public static async Task<int> PortsListAsync(CommandContext c)
    {
        var security = (await c.GetConfigurationAsync()).Security;
        if (c.Json)
        {
            c.WriteJson(new { restricted = security.DestinationPortRestrictionsEnabled, ports = security.AllowedDestinationPorts });
            return ExitCodes.Success;
        }

        c.Out.WriteLine($"Port restriction: {(security.DestinationPortRestrictionsEnabled ? "on" : "off (every destination port is allowed)")}");
        Table.Write(c.Out, new[] { "PORT" }, security.AllowedDestinationPorts.OrderBy(p => p).Select(p => new[] { p.ToString(CultureInfo.InvariantCulture) }));
        return ExitCodes.Success;
    }

    public static Task<int> PortsChangeAsync(CommandContext c, bool add)
    {
        if (!int.TryParse(c.Args[0], out var port) || !NetworkValidator.IsValidPort(port))
        {
            throw new CliException(ExitCodes.ValidationFailed, $"'{c.Args[0]}' is not a port (1-65535).");
        }

        return c.UpdateConfigurationAsync(configuration =>
        {
            var ports = configuration.Security.AllowedDestinationPorts;
            if (add)
            {
                if (ports.Contains(port)) throw new CliException(ExitCodes.Failed, $"Port {port} is already allowed.");
                ports.Add(port);
            }
            else if (!ports.Remove(port))
            {
                throw new CliException(ExitCodes.Failed, $"Port {port} is not in the list.");
            }

            return null;
        });
    }

    public static Task<int> PortsRestrictAsync(CommandContext c)
    {
        var on = ParseOnOff(c);
        return c.UpdateConfigurationAsync(configuration =>
        {
            configuration.Security.DestinationPortRestrictionsEnabled = on;
            if (!on) c.Out.WriteLine("Warning: clients will be able to reach any destination port.");
            return null;
        });
    }

    public static async Task<int> HostsListAsync(CommandContext c)
    {
        var security = (await c.GetConfigurationAsync()).Security;
        if (c.Json)
        {
            c.WriteJson(new { restricted = security.DestinationHostRestrictionsEnabled, hosts = security.AllowedDestinationHosts });
            return ExitCodes.Success;
        }

        c.Out.WriteLine($"Host restriction: {(security.DestinationHostRestrictionsEnabled ? "on" : "off (any destination host is allowed)")}");
        Table.Write(c.Out, new[] { "HOST" }, (security.AllowedDestinationHosts ?? new List<string>()).Select(h => new[] { h }));
        return ExitCodes.Success;
    }

    public static Task<int> HostsChangeAsync(CommandContext c, bool add)
    {
        var host = c.Args[0].Trim();
        if (add && !DestinationHostRule.TryCreate(host, out _, out var error))
        {
            throw new CliException(ExitCodes.ValidationFailed, $"'{host}' is not a valid host entry: {error}");
        }

        return c.UpdateConfigurationAsync(configuration =>
        {
            var hosts = configuration.Security.AllowedDestinationHosts ??= new List<string>();
            var existing = hosts.FirstOrDefault(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));
            if (add)
            {
                if (existing is not null) throw new CliException(ExitCodes.Failed, $"{host} is already allowed.");
                hosts.Add(host);
                if (!configuration.Security.DestinationHostRestrictionsEnabled)
                {
                    c.Out.WriteLine("Note: the host restriction is off; turn it on with 'hosts restrict on'.");
                }

                return null;
            }

            if (existing is null) throw new CliException(ExitCodes.Failed, $"{host} is not in the list.");
            hosts.Remove(existing);
            return configuration.Security.DestinationHostRestrictionsEnabled && hosts.Count == 0
                ? "This removes the last allowed host while the host restriction is on: every destination will be refused."
                : null;
        });
    }

    public static Task<int> HostsRestrictAsync(CommandContext c)
    {
        var on = ParseOnOff(c);
        return c.UpdateConfigurationAsync(configuration =>
        {
            configuration.Security.DestinationHostRestrictionsEnabled = on;
            return on && (configuration.Security.AllowedDestinationHosts?.Count ?? 0) == 0
                ? "The host allow list is empty: with the restriction on, every destination is refused."
                : null;
        });
    }

    public static async Task<int> AuthAsync(CommandContext c)
    {
        var verb = c.Args[0].ToLowerInvariant();
        if (verb == "status")
        {
            var required = (await c.GetConfigurationAsync()).Security.RequireAuthentication;
            if (c.Json) c.WriteJson(new { requireAuthentication = required });
            else c.Out.WriteLine(required ? "PrintPilot-HMAC authentication is required." : "PrintPilot-HMAC authentication is not required.");
            return ExitCodes.Success;
        }

        if (c.Json) throw new CliException(ExitCodes.Usage, "--json is only available with 'auth status'.");
        var on = ParseOnOff(c);
        return await c.UpdateConfigurationAsync(configuration =>
        {
            configuration.Security.RequireAuthentication = on;
            return null;
        });
    }

    public static async Task<int> UpstreamShowAsync(CommandContext c)
    {
        var upstream = (await c.GetConfigurationAsync()).UpstreamProxy;
        var hasPassword = !string.IsNullOrEmpty(upstream.ProtectedPassword);
        if (c.Json)
        {
            c.WriteJson(new { mode = upstream.Mode, host = upstream.Host, port = upstream.Port, username = upstream.Username, passwordSet = hasPassword });
            return ExitCodes.Success;
        }

        Table.WritePairs(c.Out, new (string, string?)[]
        {
            ("Mode", upstream.Mode == UpstreamProxyMode.Manual ? "upstream proxy" : "direct"),
            ("Host", upstream.Mode == UpstreamProxyMode.Manual ? upstream.Host : "-"),
            ("Port", upstream.Mode == UpstreamProxyMode.Manual ? upstream.Port.ToString(CultureInfo.InvariantCulture) : "-"),
            ("User", upstream.Username),
            ("Password", hasPassword ? "set (never shown)" : "not set")
        });
        return ExitCodes.Success;
    }

    public static async Task<int> UpstreamSetAsync(CommandContext c)
    {
        var host = c.Get("host");
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new CliException(ExitCodes.Usage, "--host is required.", $"Usage: {CliApp.Usage(c.Env, c.Spec)}");
        }

        var passwordSources = new[] { "password", "password-stdin", "no-password" }.Count(c.Has);
        if (passwordSources > 1)
        {
            throw new CliException(ExitCodes.Usage, "Use only one of --password, --password-stdin and --no-password.");
        }

        var update = new UpstreamProxyUpdate
        {
            Mode = UpstreamProxyMode.Manual,
            Host = host.Trim(),
            Port = c.Has("port") ? c.GetInt("port", 1, 65535) : 8080,
            Username = c.Get("user"),
            KeepPassword = passwordSources == 0
        };

        if (c.Has("password-stdin"))
        {
            update.Password = (c.Env.In.ReadLine() ?? string.Empty).TrimEnd('\r', '\n');
            if (update.Password.Length == 0) throw new CliException(ExitCodes.Usage, "--password-stdin read an empty line; nothing was changed.");
        }
        else if (c.Has("password"))
        {
            if (!c.Env.IsInteractive || c.Env.ReadSecret is null)
            {
                throw new CliException(ExitCodes.Usage, "--password prompts on a terminal; in scripts use --password-stdin.");
            }

            var first = c.Env.ReadSecret("Upstream proxy password: ") ?? string.Empty;
            var second = c.Env.ReadSecret("Repeat the password: ") ?? string.Empty;
            if (first != second) throw new CliException(ExitCodes.Usage, "The passwords do not match; nothing was changed.");
            update.Password = first;
        }

        if (!c.Has("port"))
        {
            // Keep the stored port when one exists and none was given.
            var current = (await c.GetConfigurationAsync()).UpstreamProxy;
            if (current.Mode == UpstreamProxyMode.Manual) update.Port = current.Port;
        }

        var response = await c.SendAsync(IpcMessageTypes.UpdateUpstreamProxy, JsonSerializer.Serialize(update, CommandContext.WireJson));
        c.Out.WriteLine(response.Payload ?? "Upstream proxy set.");
        return ExitCodes.Success;
    }

    public static async Task<int> UpstreamClearAsync(CommandContext c)
    {
        var update = new UpstreamProxyUpdate { Mode = UpstreamProxyMode.Direct, KeepPassword = false };
        var response = await c.SendAsync(IpcMessageTypes.UpdateUpstreamProxy, JsonSerializer.Serialize(update, CommandContext.WireJson));
        c.Out.WriteLine(response.Payload ?? "Upstream proxy removed.");
        return ExitCodes.Success;
    }
}
