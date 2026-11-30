using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PrintPilotProxy.Infrastructure.Ipc;

/// <summary>
/// Reads the peer credentials of a connected Unix domain socket: SO_PEERCRED (plus SO_PEERGROUPS for supplementary
/// groups) on Linux, LOCAL_PEERCRED (struct xucred) on macOS. Both come from the kernel at connect time, so a client
/// cannot claim another identity. Returns null where the platform has no such option (Windows) or the call fails;
/// the caller then treats the peer as unknown, which only permits read-only commands.
/// </summary>
public static class UnixPeerCredentialReader
{
    // Linux, x86-64 and arm64 (asm-generic values).
    private const int LinuxSolSocket = 1;
    private const int LinuxSoPeerCred = 17;
    private const int LinuxSoPeerGroups = 59;
    private const int LinuxRangeError = 34;

    // macOS (sys/un.h): SOL_LOCAL and LOCAL_PEERCRED; struct xucred has room for 16 groups.
    private const int MacSolLocal = 0;
    private const int MacLocalPeerCred = 0x001;
    private const int MacLocalPeerPid = 0x002;
    private const int MacXucredGroups = 16;

    public static UnixPeerCredentials? Read(Socket socket)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return ReadLinux(socket);
            }

            if (OperatingSystem.IsMacOS())
            {
                return ReadMac(socket);
            }
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or ObjectDisposedException)
        {
            // Unknown peer: read-only access only.
        }

        return null;
    }

    private static UnixPeerCredentials ReadLinux(Socket socket)
    {
        Span<byte> ucred = stackalloc byte[12];
        var length = socket.GetRawSocketOption(LinuxSolSocket, LinuxSoPeerCred, ucred);
        if (length < 12)
        {
            throw new SocketException((int)SocketError.InvalidArgument);
        }

        var pid = BinaryPrimitives.ReadInt32LittleEndian(ucred);
        var uid = BinaryPrimitives.ReadInt32LittleEndian(ucred[4..]);
        var gid = BinaryPrimitives.ReadInt32LittleEndian(ucred[8..]);
        return new UnixPeerCredentials(pid, uid, gid, ReadLinuxGroups(socket));
    }

    /// <summary>SO_PEERGROUPS (Linux 4.13+). Without it only the primary group is known.</summary>
    private static IReadOnlyList<int> ReadLinuxGroups(Socket socket)
    {
        foreach (var capacity in new[] { 64, 1024, 65536 })
        {
            var buffer = new byte[capacity * 4];
            var error = ReadOptionalSocketOption(socket, LinuxSolSocket, LinuxSoPeerGroups, buffer, out var length);
            if (error == 0)
            {
                var groups = new List<int>(length / 4);
                for (var offset = 0; offset + 4 <= length; offset += 4)
                {
                    groups.Add(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset)));
                }

                return groups;
            }
            if (error != LinuxRangeError)
                break;
        }

        return Array.Empty<int>();
    }

    private static UnixPeerCredentials ReadMac(Socket socket)
    {
        // struct xucred { u_int cr_version; uid_t cr_uid; short cr_ngroups; gid_t cr_groups[16]; } = 76 bytes.
        Span<byte> xucred = stackalloc byte[12 + MacXucredGroups * 4];
        var length = socket.GetRawSocketOption(MacSolLocal, MacLocalPeerCred, xucred);
        if (length < 12)
        {
            throw new SocketException((int)SocketError.InvalidArgument);
        }

        var uid = BinaryPrimitives.ReadInt32LittleEndian(xucred[4..]);
        var count = Math.Clamp((int)BinaryPrimitives.ReadInt16LittleEndian(xucred[8..]), 0, MacXucredGroups);
        var groups = new List<int>(count);
        for (var i = 0; i < count && 12 + (i + 1) * 4 <= length; i++)
        {
            groups.Add(BinaryPrimitives.ReadInt32LittleEndian(xucred[(12 + i * 4)..]));
        }

        var pidBuffer = new byte[4];
        var pid = ReadOptionalSocketOption(socket, MacSolLocal, MacLocalPeerPid, pidBuffer, out var pidLength) == 0
                  && pidLength == pidBuffer.Length
            ? BinaryPrimitives.ReadInt32LittleEndian(pidBuffer)
            : 0;

        // cr_groups[0] is the effective group id.
        return new UnixPeerCredentials(pid, uid, groups.Count > 0 ? groups[0] : -1, groups);
    }

    // Socket.GetRawSocketOption can mark a connected socket disconnected when an optional query returns ERANGE.
    // Calling getsockopt directly lets us retry or continue with the credentials the kernel already returned.
    private static int ReadOptionalSocketOption(Socket socket, int level, int option, byte[] buffer, out int length)
    {
        uint size = (uint)buffer.Length;
        if (GetSocketOption(socket.SafeHandle, level, option, buffer, ref size) != 0)
        {
            length = 0;
            return Marshal.GetLastPInvokeError();
        }

        length = (int)Math.Min(size, (uint)buffer.Length);
        return 0;
    }

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetSocketOption(SafeSocketHandle socket, int level, int option,
        [Out] byte[] buffer, ref uint length);
}

/// <summary>The service's own Unix ids (libc), used to build the <see cref="UnixManagementPolicy"/>.</summary>
public static class UnixProcessIdentity
{
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint NativeGetEuid();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint NativeGetEgid();

    /// <summary>Effective uid, or -1 on Windows.</summary>
    public static int EffectiveUserId => OperatingSystem.IsWindows() ? -1 : unchecked((int)NativeGetEuid());

    /// <summary>Effective gid, or -1 on Windows.</summary>
    public static int EffectiveGroupId => OperatingSystem.IsWindows() ? -1 : unchecked((int)NativeGetEgid());

    /// <summary>True when the process runs as root.</summary>
    public static bool IsRoot => EffectiveUserId == 0;

    public static UnixManagementPolicy CurrentPolicy() => new(EffectiveUserId, EffectiveGroupId);
}
