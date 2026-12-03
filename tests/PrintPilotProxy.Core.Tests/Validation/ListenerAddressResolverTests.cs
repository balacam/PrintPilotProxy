using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;
using Xunit;

namespace PrintPilotProxy.Core.Tests.Validation;

/// <summary>
/// The service checks the port on the addresses this resolves before a start, and the engine binds the same ones.
/// Before, Auto mode was checked against every interface address but bound only the usable ones.
/// </summary>
public class ListenerAddressResolverTests
{
    private readonly Mock<INetworkInterfaceDiscovery> _discovery = new();

    public ListenerAddressResolverTests()
    {
        _discovery.Setup(d => d.GetInterfacesAsync()).ReturnsAsync(new List<DiscoveredNetworkInterface>
        {
            new() { Name = "Ethernet", Addresses = new List<string> { "fe80::1", "192.168.1.10", "192.168.1.10", "garbage" } },
            new() { Name = "Wi-Fi", Addresses = new List<string> { "10.0.0.5" } },
            new() { Name = "Unplugged", Addresses = new List<string>() }
        });
        _discovery.Setup(d => d.GetUsablePrivateIpAddressesAsync())
            .ReturnsAsync(new[] { IPAddress.Parse("192.168.1.10"), IPAddress.Parse("192.168.1.10"), IPAddress.Parse("10.0.0.5") });
    }

    private Task<List<IPAddress>> Resolve(ListenerSettings listener, bool requireAddress = true)
        => new ListenerAddressResolver(_discovery.Object).ResolveAsync(listener, requireAddress);

    [Fact]
    public async Task Auto_UsesTheUsableAddresses_NotEveryInterfaceAddress()
    {
        var addresses = await Resolve(new ListenerSettings { Mode = ListenerMode.Auto });

        addresses.Should().Equal(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("10.0.0.5"));
    }

    [Fact]
    public async Task Auto_WithoutAddress_ThrowsOrReturnsEmpty()
    {
        _discovery.Setup(d => d.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(Array.Empty<IPAddress>());

        await FluentActions.Awaiting(() => Resolve(new ListenerSettings { Mode = ListenerMode.Auto }))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not find a usable local network address*");
        (await Resolve(new ListenerSettings { Mode = ListenerMode.Auto }, requireAddress: false)).Should().BeEmpty();
    }

    [Fact]
    public async Task SpecificAdapter_BindsEveryParsableAddressOfThatAdapter()
    {
        var addresses = await Resolve(new ListenerSettings { Mode = ListenerMode.SpecificAdapter, AdapterName = "ethernet" });

        addresses.Should().Equal(IPAddress.Parse("fe80::1"), IPAddress.Parse("192.168.1.10"));
    }

    [Theory]
    [InlineData("Unplugged")]
    [InlineData("Missing")]
    public async Task SpecificAdapter_WithoutAddress_Throws(string adapter)
    {
        await FluentActions.Awaiting(() => Resolve(new ListenerSettings { Mode = ListenerMode.SpecificAdapter, AdapterName = adapter }))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("192.168.1.10", true)]
    [InlineData("127.0.0.1", true)]   // loopback is always assigned
    [InlineData("192.168.1.99", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("not-an-ip", false)]
    public async Task SpecificAddress_MustBeAssignedHere(string address, bool ok)
    {
        var act = () => Resolve(new ListenerSettings { Mode = ListenerMode.SpecificAddress, ListenAddress = address });
        if (ok)
        {
            (await act()).Should().Equal(IPAddress.Parse(address));
        }
        else
        {
            await FluentActions.Awaiting(act).Should().ThrowAsync<InvalidOperationException>();
        }
    }

    [Fact]
    public async Task AllInterfaces_IsTheWildcard()
    {
        (await Resolve(new ListenerSettings { Mode = ListenerMode.AllInterfaces })).Should().Equal(IPAddress.Any);
    }
}
