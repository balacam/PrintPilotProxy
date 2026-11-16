namespace PrintPilotProxy.Core.Models;

/// <summary>
/// Current runtime status of the proxy engine.
/// </summary>
public sealed class ProxyStatus
{
    /// <summary>
    /// Current state of the proxy engine.
    /// </summary>
    public ProxyState State { get; set; } = ProxyState.Stopped;

    /// <summary>
    /// The address the proxy is listening on (e.g., "192.168.10.10:3128").
    /// </summary>
    public string? ListeningAddress { get; set; }

    /// <summary>
    /// When the proxy was last started.
    /// </summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>
    /// Total number of requests processed since last start.
    /// </summary>
    public long TotalRequests { get; set; }

    /// <summary>
    /// Total number of errors since last start.
    /// </summary>
    public long TotalErrors { get; set; }

    /// <summary>
    /// Body bytes of plain HTTP responses (their Content-Length) since the last start. CONNECT tunnel traffic, the
    /// product's main use, is NOT included: the current engine library reports only one direction of a tunnel, so it
    /// cannot be measured. Do not present this value as the proxy's total traffic.
    /// </summary>
    public long TotalBytesTransferred { get; set; }

    /// <summary>
    /// Timestamp of the last successful request.
    /// </summary>
    public DateTimeOffset? LastSuccessfulRequest { get; set; }

    /// <summary>
    /// Timestamp of the last failed request.
    /// </summary>
    public DateTimeOffset? LastFailedRequest { get; set; }

    /// <summary>
    /// Number of currently active connections.
    /// </summary>
    public int ActiveConnections { get; set; }

    /// <summary>
    /// Current uptime, or null if not running.
    /// </summary>
    public TimeSpan? Uptime => State == ProxyState.Running && StartedAt.HasValue
        ? DateTimeOffset.UtcNow - StartedAt.Value
        : null;

    /// <summary>
    /// Name of the proxy engine.
    /// </summary>
    public string EngineName { get; set; } = "Unobtanium Web Proxy";

    /// <summary>
    /// Version of the proxy engine.
    /// </summary>
    public string EngineVersion { get; set; } = string.Empty;

    // Supervision state, filled in by the service (the engine itself does not know it). All of these are additive and
    // nullable: a status from an older service leaves them null, and an older client ignores them.

    /// <summary>Whether the operator wants the proxy running (service start with AutoStartProxy, StartProxy, RestartProxy) or stopped (StopProxy).</summary>
    public bool? DesiredRunning { get; set; }

    /// <summary>True while the proxy should run but is not, and another start attempt is scheduled.</summary>
    public bool? StartRetryPending { get; set; }

    /// <summary>Engine start attempts that failed since the last successful start.</summary>
    public int? FailedStartAttempts { get; set; }

    /// <summary>When the next start attempt is due (UTC), while <see cref="StartRetryPending"/> is true.</summary>
    public DateTimeOffset? NextStartAttempt { get; set; }

    /// <summary>The reason the last start attempt failed, until a start succeeds.</summary>
    public string? LastStartError { get; set; }

    /// <summary>
    /// Set while config.json cannot be read. The proxy stays stopped until a valid configuration is applied through the
    /// management channel (or the file is repaired and the proxy is started).
    /// </summary>
    public string? ConfigurationError { get; set; }

    /// <summary>Whether the UDP discovery listener is running. Additive and nullable like the supervision fields.</summary>
    public bool? DiscoveryRunning { get; set; }

    /// <summary>The UDP port the discovery listener uses (37421).</summary>
    public int? DiscoveryPort { get; set; }

    /// <summary>The operating system the service runs on ("Windows", "Linux", "macOS").</summary>
    public string? Platform { get; set; }
}

/// <summary>
/// Possible states of the proxy engine.
/// </summary>
public enum ProxyState
{
    /// <summary>Proxy is stopped.</summary>
    Stopped,

    /// <summary>Proxy is starting up.</summary>
    Starting,

    /// <summary>Proxy is running and accepting connections.</summary>
    Running,

    /// <summary>Proxy is stopping.</summary>
    Stopping,

    /// <summary>Proxy has encountered a fatal error.</summary>
    Faulted
}

/// <summary>
/// Represents a single proxy request log entry.
/// </summary>
public sealed class ProxyRequestEntry
{
    /// <summary>Timestamp of the request.</summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>Client IP address.</summary>
    public string ClientIp { get; set; } = string.Empty;

    /// <summary>HTTP method (GET, POST, CONNECT, etc.).</summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>Destination host and port.</summary>
    public string Destination { get; set; } = string.Empty;

    /// <summary>HTTP status code returned.</summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// Body bytes of a plain HTTP response (its Content-Length). Always 0 for a CONNECT tunnel: that is "not measured",
    /// not "nothing was sent" (see <see cref="ProxyStatus.TotalBytesTransferred"/>).
    /// </summary>
    public long BytesTransferred { get; set; }

    /// <summary>Request duration.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Whether the request was successful.</summary>
    public bool IsSuccess => StatusCode >= 200 && StatusCode < 400;

    /// <summary>Error message if the request failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// How the proxy itself handled the request: forwarded, refused by a local check, or failed to reach the
    /// destination. An HTTP error status that came from the destination is still <see cref="ProxyRequestOutcome.Forwarded"/>.
    /// Additive: an older client ignores it.
    /// </summary>
    public ProxyRequestOutcome Outcome { get; set; } = ProxyRequestOutcome.Forwarded;
}

/// <summary>What the proxy did with a request (see <see cref="ProxyRequestEntry.Outcome"/>).</summary>
public enum ProxyRequestOutcome
{
    /// <summary>Forwarded to the destination (a tunnel was opened, or the destination answered a plain HTTP request).</summary>
    Forwarded,

    /// <summary>Refused by the proxy: client ACL, authentication, destination port or destination host.</summary>
    Denied,

    /// <summary>Allowed, but the tunnel to the destination could not be established.</summary>
    Failed
}
