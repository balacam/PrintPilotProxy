using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;
using PrintPilotProxy.Infrastructure.Tests.Platform;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Security;

/// <summary>Authorization decisions for Unix peers, with synthetic credentials (runs everywhere).</summary>
public class UnixPeerAuthorizationTests
{
    private static readonly UnixManagementPolicy Policy = new(ServiceUserId: 990, ManagementGroupId: 990);
    private static UnixPeerCredentials Peer(int uid, int gid, params int[] groups) => new(1234, uid, gid, groups);

    private static bool Allowed(UnixPeerCredentials? peer, string command, bool requireAdmin = false)
        => new IpcSecurityValidator(NullLogger<IpcSecurityValidator>.Instance, new IpcSecurityOptions { RequireAdministrator = requireAdmin })
            .IsAuthorized(UnixPeerAuthorization.CreateIdentity(peer, Policy), command, out _);

    [Fact]
    public void Root_MayChangeSettings_EvenWhenAdministratorIsRequired()
    {
        Allowed(Peer(0, 0), IpcMessageTypes.UpdateConfiguration, requireAdmin: true).Should().BeTrue();
        UnixPeerAuthorization.CreateIdentity(Peer(0, 0), Policy).IsLocalSystem.Should().BeTrue();
    }

    [Fact]
    public void ServiceAccount_MayChangeSettings()
        => Allowed(Peer(990, 990), IpcMessageTypes.StopProxy, requireAdmin: true).Should().BeTrue();

    [Fact]
    public void GroupMember_ByPrimaryOrSupplementaryGroup_MayChangeSettings()
    {
        Allowed(Peer(1000, 990), IpcMessageTypes.UpdateConfiguration).Should().BeTrue();
        Allowed(Peer(1000, 1000, 27, 990), IpcMessageTypes.StartProxy).Should().BeTrue();
    }

    [Fact]
    public void GroupMember_IsRefused_WhenAdministratorIsRequired()
    {
        Allowed(Peer(1000, 1000, 990), IpcMessageTypes.UpdateConfiguration, requireAdmin: true).Should().BeFalse();
        Allowed(Peer(1000, 1000, 990), IpcMessageTypes.GetStatus, requireAdmin: true).Should().BeTrue();
    }

    [Fact]
    public void OtherUser_GetsReadOnlyAccessOnly()
    {
        var other = Peer(1001, 1001, 27, 100);
        Allowed(other, IpcMessageTypes.GetStatus).Should().BeTrue();
        Allowed(other, IpcMessageTypes.GetConfiguration).Should().BeTrue();
        foreach (var command in new[] { IpcMessageTypes.StartProxy, IpcMessageTypes.StopProxy, IpcMessageTypes.UpdateConfiguration,
                     IpcMessageTypes.RestoreConfiguration, IpcMessageTypes.UpdateUpstreamProxy, IpcMessageTypes.BackupConfiguration })
        {
            Allowed(other, command).Should().BeFalse(command);
        }
    }

    [Fact]
    public void UnknownPeer_IsTreatedAsUnprivileged()
    {
        Allowed(null, IpcMessageTypes.StopProxy).Should().BeFalse();
        Allowed(null, IpcMessageTypes.GetStatus).Should().BeTrue();
    }

    [Fact]
    public void ServiceRunningAsRoot_DoesNotTurnGroupZeroIntoManagers()
    {
        var rootPolicy = new UnixManagementPolicy(0, 0);
        var identity = UnixPeerAuthorization.CreateIdentity(Peer(1000, 0), rootPolicy);
        identity.IsActiveConsoleUser.Should().BeFalse();
        identity.IsLocalSystem.Should().BeFalse();
    }

    [Fact]
    public void NewMessageTypes_AreClassified()
    {
        var validator = new IpcSecurityValidator(NullLogger<IpcSecurityValidator>.Instance);
        validator.IsReadOnlyCommand(IpcMessageTypes.GetBackups).Should().BeTrue();
        validator.IsPrivilegedCommand(IpcMessageTypes.BackupConfiguration).Should().BeTrue();
        validator.IsPrivilegedCommand(IpcMessageTypes.RestoreConfiguration).Should().BeTrue();
        validator.IsPrivilegedCommand(IpcMessageTypes.UpdateUpstreamProxy).Should().BeTrue();
        LocalIpcClient.IsReadOnlyCommand(IpcMessageTypes.GetBackups).Should().BeTrue();
        LocalIpcClient.IsReadOnlyCommand(IpcMessageTypes.UpdateUpstreamProxy).Should().BeFalse("a lost reply must not cause a second apply");
    }
}

/// <summary>
/// The Unix domain socket server and client with the shared protocol. Windows 10+ supports AF_UNIX too, so the
/// transport runs everywhere; real peer credentials need Linux/macOS.
/// </summary>
public class UnixSocketIpcRoundTripTests
{
    // sun_path is limited to about 104 bytes, and Windows' AF_UNIX cannot connect through a non-ASCII path (a user
    // folder such as C:\Users\Bülent), not even through its 8.3 short form. There the public folder is used instead.
    private static string ShortSocketPath()
        => Path.Combine(AsciiTempPath(), "ppx-" + Guid.NewGuid().ToString("N")[..8], "m.sock");

    private static string AsciiTempPath()
    {
        var temp = Path.GetTempPath();
        if (!OperatingSystem.IsWindows() || temp.All(c => c < 128))
        {
            return temp;
        }

        var shared = Environment.GetEnvironmentVariable("PUBLIC");
        return !string.IsNullOrEmpty(shared) && shared.All(c => c < 128) && Directory.Exists(shared) ? shared : temp;
    }

    private static void Cleanup(string socketPath)
    {
        try { File.Delete(socketPath); } catch (IOException) { }
        try { Directory.Delete(Path.GetDirectoryName(socketPath)!, recursive: true); } catch (IOException) { }
    }

    private static bool UnixSocketsSupported()
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Fact]
    public async Task ClientAndServer_ExchangeMessages_AndTheIdentityComesFromTheServer()
    {
        if (!UnixSocketsSupported()) return;
        var path = ShortSocketPath();
        IpcClientIdentity? seen = null;
        await using var server = new UnixSocketIpcServer(null, path, new UnixManagementPolicy(990, 990), _ => new UnixPeerCredentials(1, 1000, 990, Array.Empty<int>()));
        server.MessageReceived += message =>
        {
            seen = message.ClientIdentity;
            return Task.FromResult(new IpcMessage { Type = IpcMessageTypes.Success, CorrelationId = message.CorrelationId, Payload = "pong" });
        };
        await server.StartAsync();
        try
        {
            await using var client = new UnixSocketIpcClient(socketPath: path);
            var forged = new IpcMessage { Type = IpcMessageTypes.GetStatus, ClientIdentity = IpcClientIdentity.LocalSystem };
            var reply = await client.SendAsync(forged);
            reply.Payload.Should().Be("pong");
            (await client.SendAsync(new IpcMessage { Type = IpcMessageTypes.GetStatus })).Payload.Should().Be("pong", "the connection is reused");
            seen!.UnixUserId.Should().Be(1000, "the identity a client sends is replaced by the transport's");
            seen.IsLocalSystem.Should().BeFalse();
            seen.IsActiveConsoleUser.Should().BeTrue();
        }
        finally
        {
            await server.StopAsync();
            Cleanup(path);
        }

        File.Exists(path).Should().BeFalse("the socket file is removed on stop");
    }

    [Fact]
    public async Task OversizedMessage_IsAnsweredWithAnError()
    {
        if (!UnixSocketsSupported()) return;
        var path = ShortSocketPath();
        await using var server = new UnixSocketIpcServer(null, path, new UnixManagementPolicy(990, 990), _ => null);
        server.MessageReceived += m => Task.FromResult(new IpcMessage { Type = IpcMessageTypes.Success });
        await server.StartAsync();
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            await using var stream = new NetworkStream(socket);
            var big = Encoding.UTF8.GetBytes(new string('a', 1024 * 1024 + 10) + "\n");
            try { await stream.WriteAsync(big); } catch (IOException) { /* server may close early */ }
            using var reader = new StreamReader(stream);
            var line = await reader.ReadLineAsync();
            line.Should().Contain("exceeds the permitted size");
        }
        finally
        {
            await server.StopAsync();
            Cleanup(path);
        }
    }

    [Fact]
    public async Task MissingSocket_IsReportedAsNotRunning()
    {
        if (!UnixSocketsSupported()) return;
        await using var client = new UnixSocketIpcClient(socketPath: ShortSocketPath());
        var act = () => client.SendAsync(new IpcMessage { Type = IpcMessageTypes.GetStatus });
        (await act.Should().ThrowAsync<IpcConnectException>()).Which.Failure.Should().Be(IpcConnectFailure.NotRunning);
    }

    [Fact]
    public async Task SecondServer_OnALiveSocket_IsRefused()
    {
        if (!UnixSocketsSupported()) return;
        var path = ShortSocketPath();
        await using var first = new UnixSocketIpcServer(null, path, new UnixManagementPolicy(990, 990), _ => null);
        await first.StartAsync();
        try
        {
            await using var second = new UnixSocketIpcServer(null, path, new UnixManagementPolicy(990, 990), _ => null);
            var act = () => second.StartAsync();
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already listening*");
        }
        finally
        {
            await first.StopAsync();
            Cleanup(path);
        }
    }

    [UnixFact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RealPeerCredentials_AreThisProcess_AndTheSocketIs0660()
    {
        var path = ShortSocketPath();
        IpcClientIdentity? seen = null;
        await using var server = new UnixSocketIpcServer(null, path, null, null);
        server.MessageReceived += message =>
        {
            seen = message.ClientIdentity;
            return Task.FromResult(new IpcMessage { Type = IpcMessageTypes.Success, CorrelationId = message.CorrelationId });
        };
        await server.StartAsync();
        try
        {
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
            await using var client = new UnixSocketIpcClient(socketPath: path);
            await client.SendAsync(new IpcMessage { Type = IpcMessageTypes.GetStatus });
            seen!.UnixUserId.Should().Be(UnixProcessIdentity.EffectiveUserId);
            seen.IsLocalSystem.Should().BeTrue("the caller is the service account itself");
        }
        finally
        {
            await server.StopAsync();
            Cleanup(path);
        }
    }
}
