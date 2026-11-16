using System.IO;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>Thread-safe client for the local PrintPilotProxy management pipe (Windows).</summary>
public sealed class NamedPipeIpcClient : LocalIpcClient, IAsyncDisposable
{
    public NamedPipeIpcClient(ILogger<NamedPipeIpcClient>? logger = null)
        : base(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<NamedPipeIpcClient>.Instance)
    {
    }

    /// <summary>True for commands that only read state and are safe to send again.</summary>
    public static new bool IsReadOnlyCommand(string? type) => LocalIpcClient.IsReadOnlyCommand(type);

    protected override async Task<Stream> OpenStreamAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var stream = new NamedPipeClientStream(
            ".", NamedPipeIpcServer.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough);
        try
        {
            await stream.ConnectAsync(timeoutMs, cancellationToken);
            return stream;
        }
        catch (UnauthorizedAccessException ex)
        {
            await stream.DisposeAsync();
            throw new IpcConnectException(IpcConnectFailure.PermissionDenied,
                "Access to the PrintPilotProxy service pipe was denied.", ex);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            await stream.DisposeAsync();
            throw new IpcConnectException(IpcConnectFailure.NotRunning, "Could not connect to the PrintPilotProxy service.", ex);
        }
    }

    protected override bool IsStreamConnected(Stream stream) => stream is NamedPipeClientStream pipe && pipe.IsConnected;
}
