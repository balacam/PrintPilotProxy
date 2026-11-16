using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>Why the management channel could not be reached.</summary>
public enum IpcConnectFailure
{
    /// <summary>Nothing is listening: the service is not installed, not running, or still starting.</summary>
    NotRunning,

    /// <summary>The endpoint exists but this account may not open it (socket mode, pipe ACL).</summary>
    PermissionDenied
}

/// <summary>
/// The management channel could not be opened. Derives from <see cref="IOException"/>, so callers that already handle
/// "service not reachable" as an I/O error keep working; the command-line tool uses <see cref="Failure"/> to tell the
/// operator what to do.
/// </summary>
public sealed class IpcConnectException : IOException
{
    public IpcConnectException(IpcConnectFailure failure, string message, Exception? inner = null)
        : base(message, inner) => Failure = failure;

    public IpcConnectFailure Failure { get; }
}

/// <summary>
/// The client half of the management protocol, independent of the transport: one connection reused for many
/// requests, one request at a time, a read-only request retried once on a fresh connection, a state-changing one never
/// (PROXY-009). <see cref="NamedPipeIpcClient"/> (Windows) and <see cref="UnixSocketIpcClient"/> (Linux, macOS) only
/// open the stream.
/// </summary>
public abstract class LocalIpcClient : IIpcClient, IDisposable
{
    protected const int ConnectTimeoutMs = 3000;
    private const int IoTimeoutMs = 5000;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Stream? _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private bool _requestSent;

    protected LocalIpcClient(ILogger logger)
    {
        Logger = logger;
    }

    protected ILogger Logger { get; }

    /// <summary>
    /// Time allowed for one request and its answer. Diagnostics and the internet test do network work in the service,
    /// so a caller may raise it; the default matches the earlier fixed value.
    /// </summary>
    public int RequestTimeoutMs { get; set; } = IoTimeoutMs;

    /// <summary>The reason the last connection attempt failed, if it did.</summary>
    public IpcConnectException? LastConnectFailure { get; private set; }

    public bool IsConnected => _stream is not null && IsStreamConnected(_stream);

    /// <summary>Opens a connected stream, or throws <see cref="IpcConnectException"/>.</summary>
    protected abstract Task<Stream> OpenStreamAsync(int timeoutMs, CancellationToken cancellationToken);

    protected abstract bool IsStreamConnected(Stream stream);

    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await ConnectCoreAsync(cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<bool> ConnectCoreAsync(CancellationToken cancellationToken)
    {
        if (IsConnected)
        {
            return true;
        }

        Disconnect();
        try
        {
            var stream = await OpenStreamAsync(ConnectTimeoutMs, cancellationToken);
            _stream = stream;
            _reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            LastConnectFailure = null;
            Logger.LogInformation("Connected to local IPC server.");
            return true;
        }
        catch (IpcConnectException ex)
        {
            Logger.LogDebug(ex, "Could not connect to local IPC server.");
            LastConnectFailure = ex;
            Disconnect();
            return false;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            Logger.LogDebug(ex, "Could not connect to local IPC server.");
            LastConnectFailure = new IpcConnectException(
                ex is UnauthorizedAccessException ? IpcConnectFailure.PermissionDenied : IpcConnectFailure.NotRunning,
                "Could not connect to the PrintPilotProxy service.", ex);
            Disconnect();
            return false;
        }
    }

    public async Task<IpcMessage> SendAsync(IpcMessage message, CancellationToken cancellationToken = default)
    {
        // Acquire lock with a reasonable timeout so concurrent polling requests
        // queue cleanly instead of immediately failing
        bool acquired = await _lock.WaitAsync(3000, cancellationToken);
        if (!acquired)
        {
            throw new TimeoutException("Another IPC request is already in progress.");
        }

        try
        {
            return await SendWithRetryAsync(message, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IpcMessage> SendWithRetryAsync(IpcMessage message, CancellationToken cancellationToken)
    {
        // First attempt: use existing connection if available
        try
        {
            return await SendCoreAsync(message, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                    ex is IOException or TimeoutException or OperationCanceledException)
        {
            // A command that changes the service may already have run when only the reply was lost (PROXY-009):
            // repeating it blindly could apply it twice, so report the unknown outcome instead.
            if (_requestSent && !IsReadOnlyCommand(message.Type))
            {
                Disconnect();
                throw new IOException(
                    $"The service did not answer '{message.Type}' in time. It may have been applied; check the current state before trying again.", ex);
            }

            Logger.LogDebug(ex, "IPC request failed; will disconnect and retry once.");
            Disconnect();
        }

        // Second attempt: fresh connection, fresh timeout
        return await SendCoreAsync(message, cancellationToken);
    }

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        IpcMessageTypes.GetStatus,
        IpcMessageTypes.GetConfiguration,
        IpcMessageTypes.GetRecentRequests,
        IpcMessageTypes.RunDiagnostics,
        IpcMessageTypes.RunInternetTest,
        IpcMessageTypes.GetSecurityAudit,
        IpcMessageTypes.GetNetworkInterfaces,
        IpcMessageTypes.GetFirewallStatus,
        IpcMessageTypes.GetBackups
    };

    /// <summary>True for commands that only read state and are safe to send again.</summary>
    public static bool IsReadOnlyCommand(string? type) => type is not null && ReadOnlyCommands.Contains(type);

    private async Task<IpcMessage> SendCoreAsync(IpcMessage message, CancellationToken cancellationToken)
    {
        _requestSent = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestTimeoutMs);
        var ct = cts.Token;

        try
        {
            if (!IsConnected && !await ConnectCoreAsync(ct))
            {
                throw LastConnectFailure ?? new IpcConnectException(IpcConnectFailure.NotRunning, "Could not connect to the PrintPilotProxy service.");
            }

            var json = JsonSerializer.Serialize(message);
            await _writer!.WriteLineAsync(json.AsMemory(), ct);
            _requestSent = true;
            var responseJson = await _reader!.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new IOException("The service closed the IPC connection.");
            }

            var response = JsonSerializer.Deserialize<IpcMessage>(responseJson);
            if (response is null)
            {
                throw new IOException("The service returned an invalid IPC response.");
            }

            return response;
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    private void Disconnect()
    {
        try { _reader?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _stream?.Dispose(); } catch { }
        _reader = null;
        _writer = null;
        _stream = null;
    }

    public void Dispose()
    {
        Disconnect();
        _lock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The client for this operating system's management channel.</summary>
    public static LocalIpcClient CreateForCurrentPlatform(ILoggerFactory? loggerFactory = null)
        => OperatingSystem.IsWindows()
            ? new NamedPipeIpcClient(loggerFactory?.CreateLogger<NamedPipeIpcClient>())
            : new UnixSocketIpcClient(loggerFactory?.CreateLogger<UnixSocketIpcClient>());
}
