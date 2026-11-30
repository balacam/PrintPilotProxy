using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;

namespace PrintPilotProxy.App.Services;

/// <summary>What the last request learned about the management channel.</summary>
public enum ServiceConnectionState
{
    /// <summary>No request has finished yet.</summary>
    Unknown,

    /// <summary>The service answered.</summary>
    Connected,

    /// <summary>Nothing answered: the service is not installed, not running, still starting, or did not reply in time.</summary>
    NotReachable,

    /// <summary>
    /// The channel exists but this account may not use it: the Unix socket's group, the pipe ACL, or a service that
    /// requires an administrator (Ipc:RequireAdministrator) and answered "Access denied".
    /// </summary>
    PermissionDenied
}

/// <summary>
/// Typed wrapper around IIpcClient, providing strongly-typed request/response methods
/// for all IPC message types used by the management apps.
/// </summary>
public sealed class IpcClientService
{
    private readonly IIpcClient _client;
    private readonly ILogger<IpcClientService> _logger;

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public IpcClientService(IIpcClient client, ILogger<IpcClientService>? logger = null)
    {
        _client = client;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IpcClientService>.Instance;
    }

    // ─── Connection ──────────────────────────────────────────────────────────

    public bool IsConnected => _client.IsConnected;

    /// <summary>
    /// The outcome of the most recent request. The apps use it to tell "the service is not running" from "you may not
    /// talk to it"; the request methods still report a failure as null or false, as before.
    /// </summary>
    public ServiceConnectionState ConnectionState { get; private set; } = ServiceConnectionState.Unknown;

    public Task<bool> ConnectAsync(CancellationToken ct = default)
        => _client.ConnectAsync(ct);

    // ─── Status ──────────────────────────────────────────────────────────────

    public async Task<ProxyStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.GetStatus }, ct);
        return response?.Type == IpcMessageTypes.StatusResponse
            ? Deserialize<ProxyStatus>(response.Payload)
            : null;
    }

    // ─── Proxy Control ───────────────────────────────────────────────────────

    public async Task<(bool Success, string Message)> StartProxyAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.StartProxy }, ct);
        return ParseResult(response);
    }

    public async Task<(bool Success, string Message)> StopProxyAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.StopProxy }, ct);
        return ParseResult(response);
    }

    public async Task<(bool Success, string Message)> RestartProxyAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.RestartProxy }, ct);
        return ParseResult(response);
    }

    // ─── Configuration ───────────────────────────────────────────────────────

    public async Task<ProxyConfiguration?> GetConfigurationAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.GetConfiguration }, ct);
        return response?.Type == IpcMessageTypes.ConfigurationResponse
            ? Deserialize<ProxyConfiguration>(response.Payload)
            : null;
    }

    public async Task<(bool Success, string Message)> UpdateConfigurationAsync(
        ProxyConfiguration config, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(config, _jsonOptions);
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.UpdateConfiguration, Payload = payload }, ct);
        return ParseResult(response);
    }

    public async Task<(bool Success, string Message)> UpdateConfigurationWithUpstreamPasswordAsync(
        ProxyConfiguration config, string password, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { Configuration = config, UpstreamPassword = password }, _jsonOptions);
        var response = await SendAsync(new IpcMessage
        {
            Type = IpcMessageTypes.UpdateConfigurationWithUpstreamPassword,
            Payload = payload
        }, ct);
        return ParseResult(response);
    }

    // ─── Recent Requests ─────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ProxyRequestEntry>> GetRecentRequestsAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(new IpcMessage { Type = IpcMessageTypes.GetRecentRequests }, ct);
        if (response?.Type == IpcMessageTypes.RecentRequestsResponse && response.Payload != null)
        {
            return Deserialize<List<ProxyRequestEntry>>(response.Payload)
                   ?? new List<ProxyRequestEntry>();
        }
        return Array.Empty<ProxyRequestEntry>();
    }

    // ─── Network Interfaces ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<DiscoveredNetworkInterface>> GetNetworkInterfacesAsync(
        CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.GetNetworkInterfaces }, ct);
        if (response?.Type == IpcMessageTypes.NetworkInterfacesResponse && response.Payload != null)
        {
            return Deserialize<List<DiscoveredNetworkInterface>>(response.Payload)
                   ?? new List<DiscoveredNetworkInterface>();
        }
        return Array.Empty<DiscoveredNetworkInterface>();
    }

    // ─── Firewall ────────────────────────────────────────────────────────────

    public async Task<FirewallStatus?> GetFirewallStatusAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.GetFirewallStatus }, ct);
        return response?.Type == IpcMessageTypes.FirewallStatusResponse
            ? Deserialize<FirewallStatus>(response.Payload)
            : null;
    }

    public async Task<(bool Success, string Message)> ApplyFirewallRuleAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.ApplyFirewallRule }, ct);
        return ParseResult(response);
    }

    public async Task<(bool Success, string Message)> RemoveFirewallRuleAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.RemoveFirewallRule }, ct);
        return ParseResult(response);
    }

    // ─── Security ─────────────────────────────────────────────────────────

    public async Task<SecurityAudit?> GetSecurityAuditAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.GetSecurityAudit }, ct);
        return response?.Type == IpcMessageTypes.SecurityAuditResponse
            ? Deserialize<SecurityAudit>(response.Payload)
            : null;
    }

    public async Task<string?> RunInternetTestAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(
            new IpcMessage { Type = IpcMessageTypes.RunInternetTest }, ct);
        return response?.Type == IpcMessageTypes.InternetTestResponse
            ? response.Payload
            : null;
    }

    // ─── Internal helpers ────────────────────────────────────────────────────

    private async Task<IpcMessage?> SendAsync(IpcMessage message, CancellationToken ct = default)
    {
        try
        {
            var response = await _client.SendAsync(message, ct);
            ConnectionState = IsAccessDenied(response) ? ServiceConnectionState.PermissionDenied : ServiceConnectionState.Connected;
            return response;
        }
        catch (Exception ex)
        {
            ConnectionState = IsPermissionFailure(ex) ? ServiceConnectionState.PermissionDenied : ServiceConnectionState.NotReachable;
            _logger.LogDebug(ex, "IPC request '{MessageType}' failed.", message.Type);
            return null;
        }
    }

    // A service with Ipc:RequireAdministrator refuses a state-changing request from another account with this text
    // (the command-line tool recognises the same prefix).
    private static bool IsAccessDenied(IpcMessage? response)
        => response?.Type == IpcMessageTypes.Error
           && response.Payload?.StartsWith("Access denied", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsPermissionFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is IpcConnectException { Failure: IpcConnectFailure.PermissionDenied } or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    private T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, _jsonOptions); }
        catch { return default; }
    }

    private static (bool Success, string Message) ParseResult(IpcMessage? response)
    {
        if (response == null)
            return (false, "No response from service. Is the service running?");
        return (response.Type == IpcMessageTypes.Success,
                response.Payload ?? response.Type);
    }
}
