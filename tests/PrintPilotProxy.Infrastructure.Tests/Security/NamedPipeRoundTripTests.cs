using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Security;

/// <summary>Real named-pipe tests: the local path still works after PROXY-007/008, and the pipe refuses network callers.</summary>
public class NamedPipeRoundTripTests
{
    private static bool PipeAlreadyExists() => File.Exists(@"\\.\pipe\" + NamedPipeIpcServer.PipeName);

    // A non-elevated test process cannot create a second server instance (the pipe ACL reserves CreateNewInstance
    // for LocalSystem/Administrators), so each test below uses exactly one connection.
    [Fact]
    public async Task LocalClient_CanExchangeMessages()
    {
        if (!OperatingSystem.IsWindows() || PipeAlreadyExists())
        {
            return; // Another instance owns the fixed pipe name on this machine; do not interfere with it.
        }

        await using var server = new NamedPipeIpcServer();
        server.MessageReceived += message => Task.FromResult(new IpcMessage
        {
            Type = IpcMessageTypes.Success,
            CorrelationId = message.CorrelationId,
            Payload = "pong"
        });
        await server.StartAsync();

        try
        {
            using var client = new NamedPipeIpcClient();
            var reply = await client.SendAsync(new IpcMessage { Type = IpcMessageTypes.GetStatus });
            reply.Type.Should().Be(IpcMessageTypes.Success);
            reply.Payload.Should().Be("pong");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task OversizedMessage_IsAnsweredWithAnErrorAndRejected()
    {
        if (!OperatingSystem.IsWindows() || PipeAlreadyExists())
        {
            return;
        }

        await using var server = new NamedPipeIpcServer();
        await server.StartAsync();
        try
        {
            // 1 MiB + 10 characters on one line must be answered with an error and the connection closed.
            using var raw = new NamedPipeClientStream(".", NamedPipeIpcServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await raw.ConnectAsync(5000, cts.Token);
            var big = Encoding.UTF8.GetBytes(new string('x', 1024 * 1024 + 10) + "\n");
            await raw.WriteAsync(big, cts.Token);
            using var reader = new StreamReader(raw, Encoding.UTF8, false, 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(cts.Token);
            line.Should().Contain("exceeds the permitted size");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task PipeAcl_DeniesNetworkCallers()
    {
        if (!OperatingSystem.IsWindows() || PipeAlreadyExists())
        {
            return;
        }

        await using var server = new NamedPipeIpcServer();
        await server.StartAsync();
        try
        {
            using var raw = new NamedPipeClientStream(".", NamedPipeIpcServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await raw.ConnectAsync(5000, cts.Token);

            var acl = raw.GetAccessControl();
            var rules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier));
            var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
            var denied = false;
            foreach (PipeAccessRule rule in rules)
            {
                if (rule.IdentityReference.Equals(networkSid) && rule.AccessControlType == AccessControlType.Deny)
                {
                    denied = true;
                }
            }

            denied.Should().BeTrue();
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public void QueryActiveConsoleSessionId_ResolvesKernel32ExportOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Calling WTSGetActiveConsoleSessionId directly must never throw EntryPointNotFoundException.
        var sessionId = NamedPipeIpcServer.QueryActiveConsoleSessionId();
        if (System.Diagnostics.Process.GetCurrentProcess().SessionId > 0)
        {
            sessionId.Should().NotBe(0u);
        }
    }

    [Theory]
    [InlineData(1, 1u, true)]
    [InlineData(2, 2u, true)]
    [InlineData(0, 0u, false)]
    [InlineData(2, 1u, false)]
    [InlineData(1, NamedPipeIpcServer.NoActiveConsoleSession, false)]
    [InlineData(-1, NamedPipeIpcServer.NoActiveConsoleSession, false)]
    public void IsActiveConsoleSession_EvaluatesSessionMatchSafely(int callerSession, uint activeSession, bool expected)
    {
        NamedPipeIpcServer.IsActiveConsoleSession(callerSession, activeSession).Should().Be(expected);
    }

    [Fact]
    public async Task ResolveWindowsCallerIdentity_DoesNotLeakImpersonationAcrossAwait()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var pipeName = "PrintPilotProxy_Test_" + Guid.NewGuid().ToString("N");
        await using var serverStream = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var clientStream = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var waitTask = serverStream.WaitForConnectionAsync();
        await clientStream.ConnectAsync(5000);
        await waitTask;

        // Read one byte from the client before calling RunAsClient (Windows named pipe requirement).
        // Do not call clientStream.FlushAsync() before the server reads: FlushFileBuffers blocks until the server reads.
        var readTask = serverStream.ReadAsync(new byte[1]).AsTask();
        await clientStream.WriteAsync(new byte[] { 0x41 });
        (await readTask).Should().Be(1);

        await using var ipcServer = new NamedPipeIpcServer();
        var identity = ipcServer.ResolveWindowsCallerIdentity(serverStream);
        identity.UserSid.Should().NotBeNullOrWhiteSpace();
        identity.Name.Should().NotBeNullOrWhiteSpace();

        // After yielding to a ThreadPool continuation, the current thread must not carry a leaked impersonation token.
        await Task.Yield();
        await Task.Delay(10);
        using var after = WindowsIdentity.GetCurrent();
        after.ImpersonationLevel.Should().Be(TokenImpersonationLevel.None);
    }
}
