using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace PrintPilotProxy.Proxy.Tests.Contract;

/// <summary>
/// Socket-level helpers for the engine contract tests: a loopback echo server standing in for the destination, and a
/// raw CONNECT client that reads the proxy's answer byte by byte so no tunnel bytes are swallowed by a reader buffer.
/// </summary>
internal static class TunnelTestKit
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>An OS-assigned port that is free at the moment of the call.</summary>
    public static int FreePort(IPAddress? address = null)
    {
        using var reservation = new TcpListener(address ?? IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        return port;
    }

    public sealed record ConnectResponse(TcpClient Client, NetworkStream Stream, int StatusCode, string StatusLine, IReadOnlyList<string> Headers) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    /// <summary>
    /// Opens a connection to the proxy and sends <c>CONNECT host:port</c>, returning the parsed response head. The target
    /// host defaults to the echo server's loopback address; a name or a bracketed IPv6 literal can be passed instead.
    /// </summary>
    public static async Task<ConnectResponse> ConnectAsync(IPAddress proxyAddress, int proxyPort, int targetPort, string? proxyAuthorization = null, string targetHost = "127.0.0.1")
    {
        var client = new TcpClient(proxyAddress.AddressFamily);
        try
        {
            await client.ConnectAsync(proxyAddress, proxyPort).WaitAsync(Timeout);
            var stream = client.GetStream();
            var request = new StringBuilder()
                .Append($"CONNECT {targetHost}:{targetPort} HTTP/1.1\r\n")
                .Append($"Host: {targetHost}:{targetPort}\r\n");
            if (proxyAuthorization is not null)
            {
                request.Append($"Proxy-Authorization: {proxyAuthorization}\r\n");
            }

            request.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()));

            var statusLine = await ReadLineAsync(stream);
            var headers = new List<string>();
            while (true)
            {
                var line = await ReadLineAsync(stream);
                if (line.Length == 0)
                {
                    break;
                }

                headers.Add(line);
            }

            var parts = statusLine.Split(' ', 3);
            var status = parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : -1;

            // A refused request may carry a body (plain HTTP style); it is not needed by the tests.
            return new ConnectResponse(client, stream, status, statusLine, headers);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Writes a payload through an established tunnel and asserts the echo server returns it unchanged.</summary>
    public static async Task AssertEchoAsync(NetworkStream stream, int size = 4096)
    {
        var payload = new byte[size];
        Random.Shared.NextBytes(payload);
        await stream.WriteAsync(payload).AsTask().WaitAsync(Timeout);

        var received = new byte[size];
        await stream.ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
        Assert.Equal(payload, received);
    }

    /// <summary>True when nothing accepts TCP connections on the endpoint any more.</summary>
    public static async Task<bool> IsRefusedAsync(IPAddress address, int port)
    {
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            await client.ConnectAsync(address, port).WaitAsync(Timeout);
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one).AsTask().WaitAsync(Timeout);
            if (read == 0)
            {
                throw new EndOfStreamException("The proxy closed the connection before the response head was complete.");
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            bytes.Add(one[0]);
        }

        return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
    }
}

/// <summary>A loopback TCP server that writes back every byte it receives, on every connection.</summary>
public sealed class EchoServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _connections;

    public EchoServer()
    {
        _listener.Start(backlog: 1024);
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Connections the destination has accepted (how the tests tell "tunnel opened" from "refused").</summary>
    public int Connections => Volatile.Read(ref _connections);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = EchoAsync(client);
        }
    }

    private async Task EchoAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, _cts.Token)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                }
            }
            catch
            {
                // Connection closed by either side.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop; } catch { }
        _cts.Dispose();
    }
}

/// <summary>
/// A test that only runs when <c>PRINTPILOT_RUN_SOAK=1</c> is set, so the default <c>dotnet test</c> run stays fast.
/// Combine with <c>--filter Category=Soak</c> to run only these.
/// </summary>
public sealed class SoakFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "PRINTPILOT_RUN_SOAK";

    public SoakFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = $"Soak test: set {EnvironmentVariable}=1 to run it.";
        }
    }
}
