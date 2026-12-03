using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Security;
using Xunit;

namespace PrintPilotProxy.Proxy.Tests.Contract;

/// <summary>
/// Behaviour every <see cref="IProxyEngine"/> must show on the wire, written against the interface only. A second
/// engine implementation gets the same coverage by deriving from this class and implementing <see cref="CreateEngine"/>.
/// Everything runs on loopback with OS-assigned ports and a local echo server as the destination.
/// </summary>
public abstract class ProxyEngineContractTests : IAsyncLifetime
{
    /// <summary>The exact challenge deployed PrintPilot clients look for.</summary>
    protected const string ExpectedChallenge = "Proxy-Authenticate: PrintPilot-HMAC realm=\"PrintPilotProxy\"";

    private readonly List<IProxyEngine> _engines = new();
    protected EchoServer Destination { get; } = new();
    protected Mock<INetworkInterfaceDiscovery> NetworkDiscovery { get; } = new();
    protected AccessControlList Acl { get; } = new();

    protected ProxyEngineContractTests()
    {
        NetworkDiscovery.Setup(n => n.GetInterfacesAsync()).ReturnsAsync(new List<DiscoveredNetworkInterface>
        {
            new() { Name = "Loopback", IsOperational = true, Addresses = new List<string> { "127.0.0.1" } }
        });
        NetworkDiscovery.Setup(n => n.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(new[] { IPAddress.Loopback });
    }

    /// <summary>Creates the engine under test. The ACL and discovery passed in are the ones the test configures.</summary>
    protected abstract IProxyEngine CreateEngine(IAccessControlList acl, INetworkInterfaceDiscovery networkDiscovery, IProxyAuthenticator? authenticator);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines)
        {
            await engine.StopAsync();
            await engine.DisposeAsync();
        }

        await Destination.DisposeAsync();
    }

    /// <summary>A loopback configuration that lets the echo server's port through unless a test narrows it.</summary>
    protected ProxyConfiguration LoopbackConfiguration(int proxyPort) => new()
    {
        Listener = new ListenerSettings { Mode = ListenerMode.SpecificAddress, ListenAddress = "127.0.0.1", Port = proxyPort },
        ClientAccess = new ClientAccessSettings
        {
            Mode = ClientAccessMode.AllowList,
            AllowedClients = new List<AllowedClient> { new() { Name = "Loopback", IpOrCidr = "127.0.0.1", Enabled = true } }
        },
        Security = new SecuritySettings
        {
            DestinationPortRestrictionsEnabled = true,
            AllowedDestinationPorts = new List<int> { Destination.Port }
        }
    };

    protected async Task<IProxyEngine> StartAsync(ProxyConfiguration configuration, IProxyAuthenticator? authenticator = null)
    {
        Acl.Refresh(configuration);
        var engine = CreateEngine(Acl, NetworkDiscovery.Object, authenticator);
        _engines.Add(engine);
        await engine.StartAsync(configuration);
        return engine;
    }

    [Fact]
    public async Task Connect_AllowedClientAndPort_TunnelsBytesBothWays()
    {
        var port = TunnelTestKit.FreePort();
        await StartAsync(LoopbackConfiguration(port));

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream, 4096);
        await TunnelTestKit.AssertEchoAsync(response.Stream, 64 * 1024);
    }

    [Fact]
    public async Task Connect_ClientNotInAllowList_Gets403AndNoTunnel()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.ClientAccess.AllowedClients = new List<AllowedClient> { new() { Name = "Elsewhere", IpOrCidr = "10.255.255.1", Enabled = true } };
        await StartAsync(configuration);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(403);
        Destination.Connections.Should().Be(0);
    }

    [Fact]
    public async Task Connect_DestinationPortNotAllowed_Gets403AndNoTunnel()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.AllowedDestinationPorts = new List<int> { 443 };
        await StartAsync(configuration);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(403);
        Destination.Connections.Should().Be(0);
    }

    [Fact]
    public async Task Connect_AuthenticationRequiredWithoutHeader_Gets407WithExactChallenge()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.RequireAuthentication = true;
        await StartAsync(configuration, new PrintPilotHmacAuthenticator());

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(407);
        response.Headers.Should().Contain(ExpectedChallenge);
        Destination.Connections.Should().Be(0);
    }

    [Fact]
    public async Task Connect_ValidHmacHeader_Tunnels()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.RequireAuthentication = true;
        var authenticator = new PrintPilotHmacAuthenticator();
        await StartAsync(configuration, authenticator);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port, authenticator.GenerateAuthHeader());

        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream);
    }

    [Fact]
    public async Task Connect_ReplayedNonce_IsRefusedWith407()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.RequireAuthentication = true;
        var authenticator = new PrintPilotHmacAuthenticator();
        await StartAsync(configuration, authenticator);
        var header = authenticator.GenerateAuthHeader();

        using (var first = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port, header))
        {
            first.StatusCode.Should().Be(200, first.StatusLine);
        }

        using var replay = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port, header);
        replay.StatusCode.Should().Be(407);
        replay.Headers.Should().Contain(ExpectedChallenge);
    }

    [Fact]
    public async Task Stop_ClosesListeners()
    {
        var port = TunnelTestKit.FreePort();
        var engine = await StartAsync(LoopbackConfiguration(port));
        (await TunnelTestKit.IsRefusedAsync(IPAddress.Loopback, port)).Should().BeFalse("the engine is listening");

        await engine.StopAsync();

        (await TunnelTestKit.IsRefusedAsync(IPAddress.Loopback, port)).Should().BeTrue();
        engine.GetStatus().State.Should().Be(ProxyState.Stopped);
    }

    [Fact]
    public async Task Status_ReflectsListeningAddresses()
    {
        var port = TunnelTestKit.FreePort();
        var engine = await StartAsync(LoopbackConfiguration(port));

        var running = engine.GetStatus();
        running.State.Should().Be(ProxyState.Running);
        running.ListeningAddress.Should().Be($"127.0.0.1:{port}");

        await engine.StopAsync();
        engine.GetStatus().ListeningAddress.Should().BeNull();
    }

    [Fact]
    public async Task RefreshListeners_AutoModeAddressChange_RebindsOnlyChangedAddresses()
    {
        var first = IPAddress.Parse("127.0.0.1");
        var leaving = IPAddress.Parse("127.0.0.2");
        var arriving = IPAddress.Parse("127.0.0.3");
        var port = TunnelTestKit.FreePort();
        NetworkDiscovery.Setup(n => n.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(new[] { first, leaving });
        var configuration = LoopbackConfiguration(port);
        configuration.Listener = new ListenerSettings { Mode = ListenerMode.Auto, Port = port };
        configuration.ClientAccess.AllowedClients[0].IpOrCidr = "127.0.0.0/8";
        var engine = await StartAsync(configuration);

        using var survivor = await TunnelTestKit.ConnectAsync(first, port, Destination.Port);
        survivor.StatusCode.Should().Be(200, survivor.StatusLine);

        // DHCP hands out a new address and takes the old one away.
        NetworkDiscovery.Setup(n => n.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(new[] { first, arriving });
        (await engine.RefreshListenersAsync()).Should().BeTrue();

        engine.GetStatus().ListeningAddress.Should().Be($"127.0.0.1:{port}, 127.0.0.3:{port}");
        await TunnelTestKit.AssertEchoAsync(survivor.Stream);
        (await TunnelTestKit.IsRefusedAsync(leaving, port)).Should().BeTrue();
        using var fresh = await TunnelTestKit.ConnectAsync(arriving, port, Destination.Port);
        fresh.StatusCode.Should().Be(200, fresh.StatusLine);

        (await engine.RefreshListenersAsync()).Should().BeFalse("nothing changed since the last refresh");
    }

    [Fact]
    public async Task RefreshListeners_FixedAddressMode_DoesNothing()
    {
        var port = TunnelTestKit.FreePort();
        var engine = await StartAsync(LoopbackConfiguration(port));
        NetworkDiscovery.Setup(n => n.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(new[] { IPAddress.Parse("127.0.0.9") });

        (await engine.RefreshListenersAsync()).Should().BeFalse();
        engine.GetStatus().ListeningAddress.Should().Be($"127.0.0.1:{port}");
    }

    [Fact]
    public async Task RefreshListeners_WhenNotRunning_DoesNothing()
    {
        var engine = CreateEngine(Acl, NetworkDiscovery.Object, null);
        _engines.Add(engine);

        (await engine.RefreshListenersAsync()).Should().BeFalse();
        engine.GetStatus().State.Should().Be(ProxyState.Stopped);
    }

    [Fact]
    public async Task Connect_AllowedTunnel_IsRecordedOnceAsForwarded()
    {
        var port = TunnelTestKit.FreePort();
        var engine = await StartAsync(LoopbackConfiguration(port));

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);
        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream);

        var entry = engine.GetRecentRequests().Should().ContainSingle().Subject;
        entry.Method.Should().Be("CONNECT");
        entry.StatusCode.Should().Be(200);
        entry.Outcome.Should().Be(ProxyRequestOutcome.Forwarded);
        entry.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Connect_DestinationHostRestrictionsDisabled_AnyHostTunnels()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.DestinationHostRestrictionsEnabled = false;
        configuration.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com" };
        await StartAsync(configuration);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.0/8")]
    public async Task Connect_DestinationHostInAllowList_Tunnels(string entry)
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.DestinationHostRestrictionsEnabled = true;
        configuration.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com", entry };
        await StartAsync(configuration);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream);
    }

    [Fact]
    public async Task Connect_DestinationHostNameInAllowList_Tunnels()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.DestinationHostRestrictionsEnabled = true;
        configuration.Security.AllowedDestinationHosts = new List<string> { "LOCALHOST" };
        await StartAsync(configuration);

        // The engine resolves the name itself; the echo server listens on 127.0.0.1 only, which localhost resolves to.
        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port, targetHost: "localhost");

        response.StatusCode.Should().Be(200, response.StatusLine);
        await TunnelTestKit.AssertEchoAsync(response.Stream);
    }

    [Theory]
    [InlineData("127.0.0.1", "smtp.example.com")]
    [InlineData("localhost", "127.0.0.1")]          // an IP entry does not cover a name that resolves to it
    [InlineData("127.0.0.1", "localhost")]          // and a name entry does not cover the IP it resolves to
    [InlineData("localhost", "*.localhost")]        // a wildcard covers subdomains, not the name itself
    [InlineData("127.0.0.2", "127.0.0.1")]
    public async Task Connect_DestinationHostNotInAllowList_Gets403AndNoTunnel(string targetHost, string allowedEntry)
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Security.DestinationHostRestrictionsEnabled = true;
        configuration.Security.AllowedDestinationHosts = new List<string> { allowedEntry };
        var engine = await StartAsync(configuration);

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port, targetHost: targetHost);

        response.StatusCode.Should().Be(403);
        Destination.Connections.Should().Be(0);
        var entry = engine.GetRecentRequests().Should().ContainSingle().Subject;
        entry.Outcome.Should().Be(ProxyRequestOutcome.Denied);
        entry.ErrorMessage.Should().StartWith("Destination host ").And.EndWith(" is not allowed");
    }

    [Fact]
    public async Task Connect_HostRestrictionChangedByRefresh_AppliesWithoutRestart()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        await StartAsync(configuration);
        using (var before = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port))
        {
            before.StatusCode.Should().Be(200, before.StatusLine);
        }

        configuration.Security.DestinationHostRestrictionsEnabled = true;
        configuration.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com" };
        Acl.Refresh(configuration);

        using var after = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);
        after.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task Connect_DeniedByAcl_IsRecordedOnceAsDenied()
    {
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.ClientAccess.AllowedClients = new List<AllowedClient> { new() { Name = "Elsewhere", IpOrCidr = "10.255.255.1", Enabled = true } };
        var engine = await StartAsync(configuration);
        var processed = new List<ProxyRequestEntry>();
        engine.RequestProcessed += (_, entry) => { lock (processed) processed.Add(entry); };

        using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);

        response.StatusCode.Should().Be(403);
        lock (processed)
        {
            processed.Should().ContainSingle().Which.Outcome.Should().Be(ProxyRequestOutcome.Denied);
        }
    }

    [SoakFact]
    [Trait("Category", "Soak")]
    public async Task Soak_ManyConcurrentTunnels_AllEchoCorrectly()
    {
        const int tunnels = 200;
        const int rounds = 5;
        var port = TunnelTestKit.FreePort();
        var configuration = LoopbackConfiguration(port);
        configuration.Listener.MaxConnections = tunnels * 2;
        var engine = await StartAsync(configuration);

        var work = Enumerable.Range(0, tunnels).Select(async _ =>
        {
            using var response = await TunnelTestKit.ConnectAsync(IPAddress.Loopback, port, Destination.Port);
            response.StatusCode.Should().Be(200, response.StatusLine);
            for (var round = 0; round < rounds; round++)
            {
                await TunnelTestKit.AssertEchoAsync(response.Stream, 32 * 1024);
            }
        });
        await Task.WhenAll(work);

        engine.GetStatus().State.Should().Be(ProxyState.Running);
        Destination.Connections.Should().Be(tunnels);
    }
}

/// <summary>Runs the engine contract against the Unobtanium-based engine.</summary>
public sealed class UnobtaniumProxyEngineContractTests : ProxyEngineContractTests
{
    protected override IProxyEngine CreateEngine(IAccessControlList acl, INetworkInterfaceDiscovery networkDiscovery, IProxyAuthenticator? authenticator)
    {
        var protector = new Mock<IDataProtector>();
        protector.Setup(p => p.Unprotect(It.IsAny<string>())).Returns(string.Empty);
        return new UnobtaniumProxyEngine(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<UnobtaniumProxyEngine>.Instance,
            acl, networkDiscovery, protector.Object, authenticator, TestPaths.Provider);
    }
}
