using System.Net.Sockets;
using System.Text;

namespace PrintPilotProxy.Proxy.Tests;

/// <summary>Helpers for the tiny HTTP origin servers in the engine tests.</summary>
internal static class HttpTestKit
{
    private static readonly byte[] HeadTerminator = "\r\n\r\n"u8.ToArray();

    /// <summary>
    /// Reads until the end of the request head ("\r\n\r\n") has arrived, or the peer closed the connection. A single
    /// read may return only part of the head, so an origin that answered after one read could answer a request the
    /// proxy had not finished forwarding.
    /// </summary>
    public static async Task<string> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var received = new List<byte>();
        var buffer = new byte[4096];
        while (IndexOf(received, HeadTerminator) < 0)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            received.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        return Encoding.ASCII.GetString(received.ToArray());
    }

    /// <summary>Reads until <paramref name="expected"/> has arrived, or the peer closed the connection.</summary>
    public static async Task<string> ReadUntilAsync(NetworkStream stream, string expected, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        while (!text.ToString().Contains(expected, StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return text.ToString();
    }

    private static int IndexOf(List<byte> haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Count; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length && match; j++)
            {
                match = haystack[i + j] == needle[j];
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }
}
