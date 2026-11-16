using System.IO;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>Client for the management Unix domain socket (Linux, macOS).</summary>
public sealed class UnixSocketIpcClient : LocalIpcClient, IAsyncDisposable
{
    private readonly string _socketPath;

    public UnixSocketIpcClient(ILogger<UnixSocketIpcClient>? logger = null, string? socketPath = null)
        : base(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<UnixSocketIpcClient>.Instance)
    {
        _socketPath = socketPath ?? LocalIpcEndpoint.UnixSocketPath;
    }

    public string SocketPath => _socketPath;

    protected override async Task<Stream> OpenStreamAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        try
        {
            var endPoint = new UnixDomainSocketEndPoint(_socketPath);
            if (OperatingSystem.IsWindows())
            {
                // Windows' AF_UNIX has no ConnectEx, which the asynchronous connect uses (WSAEINVAL). Only tests use
                // this transport on Windows; the product uses the named pipe there.
                await Task.Run(() => socket.Connect(endPoint), timeout.Token);
            }
            else
            {
                await socket.ConnectAsync(endPoint, timeout.Token);
            }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
        {
            socket.Dispose();
            throw new IpcConnectException(IpcConnectFailure.PermissionDenied,
                $"Permission denied opening {_socketPath}.", ex);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            socket.Dispose();
            throw new IpcConnectException(IpcConnectFailure.NotRunning,
                $"Could not connect to the PrintPilotProxy service at {_socketPath}.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            socket.Dispose();
            throw new IpcConnectException(IpcConnectFailure.PermissionDenied, $"Permission denied opening {_socketPath}.", ex);
        }
    }

    protected override bool IsStreamConnected(Stream stream) => stream is NetworkStream network && network.Socket.Connected;
}
