namespace PrintPilotProxy.Core.Models;

/// <summary>
/// Messages exchanged between local management clients and the service.
/// </summary>
public sealed class IpcMessage
{
    /// <summary>Message type identifier.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>JSON payload.</summary>
    public string? Payload { get; set; }

    /// <summary>Correlation ID for request/response matching.</summary>
    public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Timestamp of the message.</summary>
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Caller security identity attached by the IPC server.</summary>
    public IpcClientIdentity? ClientIdentity { get; set; }
}

/// <summary>
/// Well-known IPC message types.
/// </summary>
public static class IpcMessageTypes
{
    // Requests
    public const string GetStatus = "GetStatus";
    public const string StartProxy = "StartProxy";
    public const string StopProxy = "StopProxy";
    public const string RestartProxy = "RestartProxy";
    public const string GetConfiguration = "GetConfiguration";
    public const string UpdateConfiguration = "UpdateConfiguration";
    /// <summary>Applies a complete configuration and a replacement upstream password in one operation.</summary>
    public const string UpdateConfigurationWithUpstreamPassword = "UpdateConfigurationWithUpstreamPassword";
    public const string GetRecentRequests = "GetRecentRequests";
    public const string RunDiagnostics = "RunDiagnostics";
    public const string RunInternetTest = "RunInternetTest";
    public const string GetSecurityAudit = "GetSecurityAudit";
    public const string GetNetworkInterfaces = "GetNetworkInterfaces";
    public const string GetFirewallStatus = "GetFirewallStatus";
    public const string ApplyFirewallRule = "ApplyFirewallRule";
    public const string RemoveFirewallRule = "RemoveFirewallRule";

    // Added with the cross-platform command-line tool. They are additive: an older client never sends them, and an
    // older service answers them with "Unknown management request."
    /// <summary>Lists the configuration backups the service keeps (read-only).</summary>
    public const string GetBackups = "GetBackups";
    /// <summary>Copies the current config.json into the backup folder.</summary>
    public const string BackupConfiguration = "BackupConfiguration";
    /// <summary>Applies a backup (payload: its file name, no folder) as the configuration.</summary>
    public const string RestoreConfiguration = "RestoreConfiguration";
    /// <summary>
    /// Sets the upstream proxy. The payload carries the password in plain text over the local channel; the service
    /// protects it with its own data protector, so a client never needs access to the protection key.
    /// </summary>
    public const string UpdateUpstreamProxy = "UpdateUpstreamProxy";

    public const string StatusResponse = "StatusResponse";
    public const string ConfigurationResponse = "ConfigurationResponse";
    public const string RecentRequestsResponse = "RecentRequestsResponse";
    public const string DiagnosticsResponse = "DiagnosticsResponse";
    public const string InternetTestResponse = "InternetTestResponse";
    public const string SecurityAuditResponse = "SecurityAuditResponse";
    public const string NetworkInterfacesResponse = "NetworkInterfacesResponse";
    public const string FirewallStatusResponse = "FirewallStatusResponse";
    public const string BackupsResponse = "BackupsResponse";

    // Generic
    public const string Error = "Error";
    public const string Success = "Success";
}

/// <summary>One configuration backup, as listed by <see cref="IpcMessageTypes.GetBackups"/>.</summary>
public sealed class ConfigurationBackupInfo
{
    /// <summary>File name inside the backup folder; pass it to <see cref="IpcMessageTypes.RestoreConfiguration"/>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Last write time of the file (UTC).</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>File size in bytes.</summary>
    public long SizeBytes { get; set; }
}

/// <summary>Payload of <see cref="IpcMessageTypes.UpdateUpstreamProxy"/>.</summary>
public sealed class UpstreamProxyUpdate
{
    public UpstreamProxyMode Mode { get; set; } = UpstreamProxyMode.Manual;
    public string? Host { get; set; }
    public int Port { get; set; } = 8080;
    public string? Username { get; set; }

    /// <summary>The new password in plain text. Ignored while <see cref="KeepPassword"/> is true.</summary>
    public string? Password { get; set; }

    /// <summary>True keeps the stored password (the client did not ask for a new one).</summary>
    public bool KeepPassword { get; set; } = true;
}
