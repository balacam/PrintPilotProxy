using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.App.ViewModels;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using Xunit;

namespace PrintPilotProxy.App.Tests;

/// <summary>
/// The management app loads the whole configuration over the pipe, edits a few fields and sends the whole object
/// back. Settings it has no UI for (PX-05 destination hosts) must come back unchanged from every page that saves.
/// The pipe payloads are produced and read with the service's own JSON options.
/// </summary>
public class ConfigurationRoundTripTests
{
    // What ProxyWorker uses for responses and for reading UpdateConfiguration payloads.
    private static readonly JsonSerializerOptions ServiceJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly List<ProxyConfiguration> _sent = new();

    private static ProxyConfiguration Stored()
    {
        var config = new ProxyConfiguration();
        config.Listener = new ListenerSettings { Mode = ListenerMode.AllInterfaces, Port = 3128 };
        config.ClientAccess.Mode = ClientAccessMode.AllowList;
        config.ClientAccess.AllowedClients.Add(new AllowedClient { Name = "PC", IpOrCidr = "192.168.1.10", Enabled = true });
        config.Security.DestinationHostRestrictionsEnabled = true;
        config.Security.AllowedDestinationHosts = new List<string> { "smtp.office365.com", "*.sendgrid.net", "203.0.113.0/24" };
        return config;
    }

    private IpcClientService ServiceStub()
    {
        var client = new Mock<IIpcClient>();
        client.Setup(c => c.IsConnected).Returns(true);
        client.Setup(c => c.SendAsync(It.IsAny<IpcMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IpcMessage message, CancellationToken _) =>
            {
                switch (message.Type)
                {
                    case IpcMessageTypes.GetConfiguration:
                        return new IpcMessage { Type = IpcMessageTypes.ConfigurationResponse, Payload = JsonSerializer.Serialize(Stored(), ServiceJson) };
                    case IpcMessageTypes.GetNetworkInterfaces:
                        return new IpcMessage
                        {
                            Type = IpcMessageTypes.NetworkInterfacesResponse,
                            Payload = JsonSerializer.Serialize(new List<DiscoveredNetworkInterface>
                            {
                                new() { Name = "Ethernet", IsOperational = true, IsPrivate = true, Addresses = new List<string> { "192.168.1.100" } }
                            }, ServiceJson)
                        };
                    case IpcMessageTypes.UpdateConfiguration:
                        lock (_sent) _sent.Add(JsonSerializer.Deserialize<ProxyConfiguration>(message.Payload!, ServiceJson)!);
                        return new IpcMessage { Type = IpcMessageTypes.Success, Payload = "Configuration applied." };
                    case IpcMessageTypes.GetStatus:
                        return new IpcMessage { Type = IpcMessageTypes.StatusResponse, Payload = JsonSerializer.Serialize(new ProxyStatus { State = ProxyState.Running }, ServiceJson) };
                    default:
                        return new IpcMessage { Type = IpcMessageTypes.Success, Payload = "ok" };
                }
            });
        return new IpcClientService(client.Object);
    }

    private ProxyConfiguration SingleSent()
    {
        lock (_sent)
        {
            _sent.Should().ContainSingle();
            return _sent[0];
        }
    }

    private static void ShouldKeepTheHostRestriction(ProxyConfiguration sent)
    {
        sent.Security.DestinationHostRestrictionsEnabled.Should().BeTrue();
        sent.Security.AllowedDestinationHosts.Should().Equal("smtp.office365.com", "*.sendgrid.net", "203.0.113.0/24");
    }

    [Fact]
    public async Task NetworkSettingsPage_Apply_KeepsTheHostRestriction()
    {
        var vm = new NetworkSettingsViewModel(ServiceStub());
        await Task.Delay(200); // the page loads the configuration and adapters on construction

        await vm.ApplyCommand.ExecuteAsync(null);

        vm.StatusIsError.Should().BeFalse(vm.StatusMessage);
        var sent = SingleSent();
        ShouldKeepTheHostRestriction(sent);
        sent.Listener.Mode.Should().Be(ListenerMode.AllInterfaces);
    }

    [Fact]
    public async Task AllowedClientsPage_Apply_KeepsTheHostRestriction()
    {
        var vm = new AllowedClientsViewModel(ServiceStub());
        await Task.Delay(200);

        await vm.ApplyCommand.ExecuteAsync(null);

        var sent = SingleSent();
        ShouldKeepTheHostRestriction(sent);
        sent.ClientAccess.AllowedClients.Should().ContainSingle(c => c.IpOrCidr == "192.168.1.10");
    }

    [Fact]
    public async Task ServicePage_RecoverySwitch_KeepsTheHostRestriction()
    {
        var serviceManager = new Mock<IPlatformServiceManager>();
        serviceManager.Setup(s => s.GetInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformServiceInfo { Status = ServiceStatus.Running });
        var ipc = ServiceStub();
        using var poller = new StatusPoller(ipc, new InertTimer());
        var vm = new ServiceViewModel(ipc, serviceManager.Object, poller);
        await poller.RequestFreshAsync();

        vm.AutoRestartOnFailure = false;
        await vm.UpdateAutoRestartCommand.ExecuteAsync(null);

        var sent = SingleSent();
        ShouldKeepTheHostRestriction(sent);
        sent.Service.AutoRestartOnFailure.Should().BeFalse();
        vm.Dispose();
    }

    private sealed class InertTimer : IPollingTimer
    {
        public System.TimeSpan Interval { get; set; }
        public event System.EventHandler? Tick { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
