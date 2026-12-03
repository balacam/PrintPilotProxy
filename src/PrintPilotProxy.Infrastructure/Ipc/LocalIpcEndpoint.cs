namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>
/// Where the management channel lives. Windows: the named pipe <c>\\.\pipe\PrintPilotProxy</c> (unchanged). Linux and
/// macOS: a Unix domain socket in the service's runtime folder.
/// </summary>
public static class LocalIpcEndpoint
{
    /// <summary>Overrides the socket path (tests, a service run by hand without root).</summary>
    public const string SocketPathVariable = "PRINTPILOTPROXY_SOCKET";

    public const string LinuxSocketPath = "/run/printpilotproxy/management.sock";
    /// <summary>
    /// macOS keeps the socket in the product folder rather than /var/run: /var/run is emptied at every boot and launchd
    /// cannot create a folder there for an unprivileged daemon, while the installer creates this one once, owned by the
    /// service user and its group (0750).
    /// </summary>
    public const string MacSocketPath = "/Library/Application Support/PrintPilotProxy/run/management.sock";

    /// <summary>The socket path for this machine: the override, then the root override, then the platform default.</summary>
    public static string UnixSocketPath => ResolveUnixSocketPath(
        Environment.GetEnvironmentVariable(SocketPathVariable),
        Environment.GetEnvironmentVariable(Platform.UnixPathProvider.RootVariable),
        OperatingSystem.IsMacOS());

    public static string ResolveUnixSocketPath(string? socketOverride, string? rootOverride, bool isMacOS)
    {
        if (!string.IsNullOrWhiteSpace(socketOverride))
        {
            return socketOverride;
        }

        if (!string.IsNullOrWhiteSpace(rootOverride))
        {
            return Path.Combine(rootOverride, "run", "management.sock");
        }

        return isMacOS ? MacSocketPath : LinuxSocketPath;
    }

    /// <summary>A human-readable name of the endpoint, for messages.</summary>
    public static string Describe()
        => OperatingSystem.IsWindows() ? $@"\\.\pipe\{NamedPipeIpcServer.PipeName}" : UnixSocketPath;
}
