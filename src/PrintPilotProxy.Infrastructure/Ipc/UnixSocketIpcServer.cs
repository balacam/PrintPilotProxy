using System.IO;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>
/// The management channel on Linux and macOS: a Unix domain socket with the same newline-delimited JSON protocol,
/// size limit, connection budget and idle timeout as the Windows named pipe (<see cref="IpcConnectionHandler"/>).
/// <para>
/// Access is controlled twice. The socket file is mode 0660 in a folder that is 0750, both owned by the service user
/// and its group, so only root, the service user and members of that group can connect. Each connection's peer
/// credentials (SO_PEERCRED / LOCAL_PEERCRED) are then mapped by <see cref="UnixPeerAuthorization"/> and checked by the
/// same <see cref="IIpcSecurityValidator"/> as on Windows.
/// </para>
/// </summary>
public sealed class UnixSocketIpcServer : IIpcServer
{
    private const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    private readonly ILogger<UnixSocketIpcServer> _logger;
    private readonly string _socketPath;
    private readonly Func<UnixManagementPolicy> _policy;
    private readonly Func<Socket, UnixPeerCredentials?> _peerReader;
    private readonly SemaphoreSlim _connectionBudget = new(IpcConnectionHandler.MaxConcurrentConnections, IpcConnectionHandler.MaxConcurrentConnections);
    private CancellationTokenSource? _cts;
    private Task? _serverTask;
    private Socket? _listener;

    public event Func<IpcMessage, Task<IpcMessage>>? MessageReceived;

    public UnixSocketIpcServer(ILogger<UnixSocketIpcServer>? logger = null)
        : this(logger, null, null, null)
    {
    }

    /// <summary>Test seam: another socket path, a fixed policy, and a fake credential reader.</summary>
    public UnixSocketIpcServer(
        ILogger<UnixSocketIpcServer>? logger,
        string? socketPath,
        UnixManagementPolicy? policy,
        Func<Socket, UnixPeerCredentials?>? peerReader)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<UnixSocketIpcServer>.Instance;
        _socketPath = socketPath ?? LocalIpcEndpoint.UnixSocketPath;
        _policy = policy is null ? UnixProcessIdentity.CurrentPolicy : () => policy;
        _peerReader = peerReader ?? UnixPeerCredentialReader.Read;
    }

    public string SocketPath => _socketPath;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is not null)
        {
            return Task.CompletedTask;
        }

        PrepareSocketPath();
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            if (!OperatingSystem.IsWindows())
            {
                // Connecting needs write permission on the socket file. The folder (0750) keeps anyone else out during
                // the moment between bind and this chmod, whatever the umask made of the file.
                File.SetUnixFileMode(_socketPath, SocketMode);
            }

            listener.Listen(64);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _serverTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token), CancellationToken.None);
        _logger.LogInformation("IPC server started on Unix domain socket {SocketPath}.", _socketPath);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates the folder if needed and removes a socket file left behind by a crashed service. A socket that still
    /// answers belongs to a running service and is never taken over.
    /// </summary>
    private void PrepareSocketPath()
    {
        var folder = Path.GetDirectoryName(_socketPath);
        if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, FolderMode);
            }
        }

        if (!File.Exists(_socketPath))
        {
            return;
        }

        using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            try
            {
                probe.Connect(new UnixDomainSocketEndPoint(_socketPath));
                throw new InvalidOperationException(
                    $"Another PrintPilotProxy service is already listening on {_socketPath}. Stop it before starting this one.");
            }
            catch (SocketException)
            {
                // Nobody answers: a stale file.
            }
        }

        File.Delete(_socketPath);
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in IPC server loop.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (!await _connectionBudget.WaitAsync(0, CancellationToken.None))
            {
                _logger.LogWarning("IPC connection budget ({Max}) exhausted; rejecting a client.", IpcConnectionHandler.MaxConcurrentConnections);
                client.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // Credentials are fixed at connect time, so they are read once per connection.
                    var identity = UnixPeerAuthorization.CreateIdentity(_peerReader(client), _policy());
                    _logger.LogDebug("IPC client connected: {User} (pid {Pid}).", identity.Name, identity.SessionId);
                    await using var stream = new NetworkStream(client, ownsSocket: true);
                    await IpcConnectionHandler.RunAsync(stream, () => client.Connected, () => identity, () => MessageReceived, _logger, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Normal client disconnect or service shutdown.
                }
                catch (IOException)
                {
                    // The client went away mid-message.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error handling IPC client connection.");
                }
                finally
                {
                    client.Dispose();
                    _connectionBudget.Release();
                }
            }, CancellationToken.None);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is null)
        {
            return;
        }

        _cts.Cancel();
        try { _listener?.Dispose(); } catch { /* closing */ }
        try
        {
            if (_serverTask is not null)
            {
                await _serverTask.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal service shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping the IPC server.");
        }
        finally
        {
            try
            {
                // No File.Exists check: on Windows (tests) a socket file is a reparse point that Exists may not report.
                File.Delete(_socketPath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not remove the socket file {SocketPath}.", _socketPath);
            }

            _cts.Dispose();
            _cts = null;
            _serverTask = null;
            _listener = null;
            _logger.LogInformation("IPC server stopped.");
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
