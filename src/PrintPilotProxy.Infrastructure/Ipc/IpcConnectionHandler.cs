using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>
/// The management protocol, independent of the transport: newline-delimited JSON <see cref="IpcMessage"/> objects, at
/// most <see cref="MaxMessageCharacters"/> characters per message, a connection closed after
/// <see cref="ReadIdleTimeout"/> without a message. The Windows named pipe and the Unix domain socket both run every
/// connection through this one loop, so the two servers cannot drift apart in what they accept.
/// </summary>
internal static class IpcConnectionHandler
{
    public const int MaxMessageCharacters = 1024 * 1024;
    public const int MaxConcurrentConnections = 32;
    public static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(60);

    /// <param name="stream">The connected stream.</param>
    /// <param name="isConnected">Whether the peer is still connected (checked before each message).</param>
    /// <param name="resolveIdentity">
    /// Called for every message, never trusted from the payload: the caller identity is what the transport says.
    /// </param>
    /// <param name="handler">The service's dispatcher, or null while it is not wired up yet.</param>
    /// <param name="logger">The server's logger.</param>
    /// <param name="cancellationToken">Service shutdown.</param>
    public static async Task RunAsync(
        Stream stream,
        Func<bool> isConnected,
        Func<IpcClientIdentity> resolveIdentity,
        Func<Func<IpcMessage, Task<IpcMessage>>?> handler,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

        while (isConnected() && !cancellationToken.IsCancellationRequested)
        {
            string? line;
            bool tooLong;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                idle.CancelAfter(ReadIdleTimeout);
                try
                {
                    (line, tooLong) = await ReadBoundedLineAsync(reader, idle.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("IPC client idle for {Seconds}s; closing the connection.", ReadIdleTimeout.TotalSeconds);
                    break;
                }
            }

            if (line is null && !tooLong)
            {
                break;
            }

            if (tooLong)
            {
                await WriteResponseAsync(writer, new IpcMessage
                {
                    Type = IpcMessageTypes.Error,
                    Payload = "IPC message exceeds the permitted size."
                }, cancellationToken);
                break;
            }

            IpcMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<IpcMessage>(line!);
            }
            catch (JsonException)
            {
                await WriteResponseAsync(writer, new IpcMessage
                {
                    Type = IpcMessageTypes.Error,
                    Payload = "Invalid IPC message."
                }, cancellationToken);
                continue;
            }

            if (message is null || string.IsNullOrWhiteSpace(message.Type))
            {
                await WriteResponseAsync(writer, new IpcMessage
                {
                    Type = IpcMessageTypes.Error,
                    CorrelationId = message?.CorrelationId ?? Guid.NewGuid().ToString("N"),
                    Payload = "IPC message type is required."
                }, cancellationToken);
                continue;
            }

            // Resolve and attach caller identity context; whatever the client put in the field is overwritten.
            message.ClientIdentity = resolveIdentity();

            IpcMessage response;
            try
            {
                var dispatch = handler();
                response = dispatch is null
                    ? new IpcMessage
                    {
                        Type = IpcMessageTypes.Error,
                        CorrelationId = message.CorrelationId,
                        Payload = "Service management endpoint is not ready."
                    }
                    : await dispatch(message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error processing IPC message {MessageType}.", message.Type);
                response = new IpcMessage
                {
                    Type = IpcMessageTypes.Error,
                    CorrelationId = message.CorrelationId,
                    Payload = "The service could not process the management request."
                };
            }

            await WriteResponseAsync(writer, response, cancellationToken);
        }
    }

    /// <summary>Reads one newline-terminated message without ever buffering more than the size limit.</summary>
    private static async Task<(string? Line, bool TooLong)> ReadBoundedLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[1];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
            if (read == 0)
            {
                return sb.Length == 0 ? (null, false) : (sb.ToString(), false);
            }

            var ch = buffer[0];
            if (ch == (char)10)
            {
                if (sb.Length > 0 && sb[sb.Length - 1] == (char)13) sb.Length--;
                return (sb.ToString(), false);
            }

            if (sb.Length >= MaxMessageCharacters)
            {
                return (null, true);
            }

            sb.Append(ch);
        }
    }

    private static async Task WriteResponseAsync(StreamWriter writer, IpcMessage response, CancellationToken cancellationToken)
        => await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), cancellationToken);
}
