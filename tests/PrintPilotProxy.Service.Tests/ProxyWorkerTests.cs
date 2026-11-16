using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Models;
using Serilog.Events;
using Xunit;

namespace PrintPilotProxy.Service.Tests;

public class ProxyWorkerTests
{
    // ─── Task 8: a corrupt config.json must be repairable ────────────────────────────────────────────────────

    [Fact]
    public async Task CorruptConfigAtStart_ServiceStaysUp_ProxyClosed_ReasonVisible()
    {
        await using var h = new WorkerHarness();
        await h.WriteConfigFileAsync("{ \"schemaVersion\": 2, broken");

        await h.StartAsync();
        var status = await h.StatusAsync();

        h.Ipc.Running.Should().BeTrue("the management channel answers");
        status.State.Should().Be(ProxyState.Stopped);
        status.ConfigurationError.Should().Contain("cannot be read");
        status.DesiredRunning.Should().BeFalse("AutoStartProxy is unknown until a readable configuration exists");
        h.Engine.StartedWith.Should().BeEmpty("nothing is served on guessed settings");
        h.LastAclRefresh!.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        h.LastAclRefresh.ClientAccess.AllowedClients.Should().BeEmpty();

        var audit = JsonSerializer.Deserialize<SecurityAudit>((await h.SendAsync(IpcMessageTypes.GetSecurityAudit)).Payload!, WorkerHarness.Json)!;
        audit.Checks.Should().ContainSingle(c => c.Id == "SEC007" && c.Level == SecurityLevel.Critical && c.MessageArgs[1].Contains("cannot be read"));

        var config = await h.SendAsync(IpcMessageTypes.GetConfiguration);
        config.Type.Should().Be(IpcMessageTypes.ConfigurationResponse, "the app needs something to edit and send back");
        JsonSerializer.Deserialize<ProxyConfiguration>(config.Payload!, WorkerHarness.Json)!.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
    }

    [Fact]
    public async Task CorruptConfigAtStart_ApplyingAValidConfiguration_KeepsTheCorruptFileAndStartsTheProxy()
    {
        await using var h = new WorkerHarness();
        const string corrupt = "{ \"schemaVersion\": 2, broken";
        await h.WriteConfigFileAsync(corrupt);
        await h.StartAsync();

        var response = await h.SendAsync(IpcMessageTypes.UpdateConfiguration, WorkerHarness.ValidConfiguration());

        response.Type.Should().Be(IpcMessageTypes.Success, response.Payload);
        Directory.GetFiles(h.Paths.BackupDirectory).Select(File.ReadAllText).Should().Contain(corrupt);
        (await h.ConfigManager.LoadAsync()).ClientAccess.AllowedClients.Should().ContainSingle(c => c.IpOrCidr == "192.168.1.10");
        await WorkerHarness.EventuallyAsync(() => h.Engine.State == ProxyState.Running, "the supervisor started the proxy");
        var status = await h.StatusAsync();
        status.ConfigurationError.Should().BeNull();
        status.DesiredRunning.Should().BeTrue();
        h.Logger.At(LogLevel.Warning).Should().Contain(m => m.Contains("unreadable configuration file was replaced"));
    }

    [Fact]
    public async Task CorruptConfigAtStart_ApplyWithAutoStartOff_LeavesTheProxyStopped()
    {
        await using var h = new WorkerHarness();
        await h.WriteConfigFileAsync("not json");
        await h.StartAsync();
        var configuration = WorkerHarness.ValidConfiguration();
        configuration.Service.AutoStartProxy = false;

        (await h.SendAsync(IpcMessageTypes.UpdateConfiguration, configuration)).Type.Should().Be(IpcMessageTypes.Success);
        await Task.Delay(300);

        h.Engine.StartedWith.Should().BeEmpty("the applied configuration says not to start automatically");
        (await h.StatusAsync()).DesiredRunning.Should().BeFalse();
    }

    [Fact]
    public async Task CorruptConfigAtStart_StartProxyAfterTheFileWasRepaired_Starts()
    {
        await using var h = new WorkerHarness();
        await h.WriteConfigFileAsync("not json");
        await h.StartAsync();

        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration()); // repaired by hand
        var response = await h.SendAsync(IpcMessageTypes.StartProxy);

        response.Type.Should().Be(IpcMessageTypes.Success, response.Payload);
        h.Engine.State.Should().Be(ProxyState.Running);
        (await h.StatusAsync()).ConfigurationError.Should().BeNull();
    }

    // ─── PX-03 over the management channel ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UpdateWithoutClientAccessMode_IsRefused_AndNothingChanges()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        var before = await File.ReadAllTextAsync(h.Paths.ConfigurationFilePath);
        await h.StartAsync();

        var response = await h.SendAsync(IpcMessageTypes.UpdateConfiguration, "{\"schemaVersion\":2,\"listener\":{\"port\":3128}}");

        response.Type.Should().Be(IpcMessageTypes.Error);
        response.Payload.Should().Contain("clientAccess.mode");
        (await File.ReadAllTextAsync(h.Paths.ConfigurationFilePath)).Should().Be(before);
    }

    // ─── Task 10: supervision state in the status response ───────────────────────────────────────────────────

    [Fact]
    public async Task Status_ShowsRetryingWithTheReason()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        h.Engine.FailStarts = 1000;
        await h.StartAsync();

        await WorkerHarness.EventuallyAsync(() => h.Engine.StartedWith.Count >= 1, "a start was attempted");
        var status = await h.StatusAsync();

        status.State.Should().Be(ProxyState.Faulted);
        status.DesiredRunning.Should().BeTrue();
        status.StartRetryPending.Should().BeTrue();
        status.FailedStartAttempts.Should().BeGreaterThanOrEqualTo(1);
        status.NextStartAttempt.Should().NotBeNull();
        status.LastStartError.Should().Contain("not assigned to this computer");
    }

    [Fact]
    public async Task Status_FromAnOlderClientsPointOfView_StillParses()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();

        var payload = (await h.SendAsync(IpcMessageTypes.GetStatus)).Payload!;

        // An old client knows only the original members; unknown members are ignored by System.Text.Json.
        var old = JsonSerializer.Deserialize<OldStatus>(payload, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        old.State.Should().BeOneOf(0, 2);
        payload.Should().Contain("\"desiredRunning\"");
    }

    private sealed class OldStatus
    {
        public int State { get; set; }
        public string? ListeningAddress { get; set; }
        public long TotalRequests { get; set; }
    }

    // ─── Task 10: shutdown and in-flight commands ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Shutdown_WaitsForARunningCommand_AndRefusesOneThatArrivesLate()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        await WorkerHarness.EventuallyAsync(() => h.Engine.State == ProxyState.Running, "the proxy started");

        // A configuration apply that is still busy (its firewall step blocks) holds the command gate.
        h.FirewallPermission = true;
        h.FirewallGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateHandler = h.Ipc.LastHandler!;
        var busy = h.SendAsync(IpcMessageTypes.ApplyFirewallRule);
        await WorkerHarness.EventuallyAsync(() => h.CreatedRules.Count > 0, "the command is inside the gate");

        var shutdown = h.StopAsync();
        await Task.Delay(200);
        h.Engine.State.Should().Be(ProxyState.Running, "the stop waits for the command that holds the gate");

        h.FirewallGate.SetResult();
        await busy;
        await shutdown;
        h.Engine.State.Should().Be(ProxyState.Stopped);

        // A StartProxy that was already dispatched when the handler was removed must not bring the engine back.
        var late = await lateHandler(new IpcMessage { Type = IpcMessageTypes.StartProxy });
        late.Type.Should().Be(IpcMessageTypes.Error);
        late.Payload.Should().Contain("shutting down");
        h.Engine.State.Should().Be(ProxyState.Stopped);
    }

    // ─── Task 1: log volume and runtime log level ────────────────────────────────────────────────────────────

    [Fact]
    public async Task MinimumLevel_TakesEffectWhenAConfigurationIsApplied()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        h.LevelSwitch.MinimumLevel.Should().Be(LogEventLevel.Information);

        var debug = WorkerHarness.ValidConfiguration();
        debug.Logging.MinimumLevel = "debug";
        (await h.SendAsync(IpcMessageTypes.UpdateConfiguration, debug)).Type.Should().Be(IpcMessageTypes.Success);
        h.LevelSwitch.MinimumLevel.Should().Be(LogEventLevel.Debug);

        var warning = WorkerHarness.ValidConfiguration();
        warning.Logging.MinimumLevel = "Warning";
        (await h.SendAsync(IpcMessageTypes.UpdateConfiguration, warning)).Type.Should().Be(IpcMessageTypes.Success);
        h.LevelSwitch.MinimumLevel.Should().Be(LogEventLevel.Warning);
        h.Logger.At(LogLevel.Information).Should().Contain(m => m.Contains("Minimum log level changed from Debug to Warning"));
    }

    [Fact]
    public async Task MinimumLevel_IsTakenFromTheFileAtStart()
    {
        await using var h = new WorkerHarness();
        var configuration = WorkerHarness.ValidConfiguration();
        configuration.Logging.MinimumLevel = "Debug";
        await h.SaveConfigAsync(configuration);

        await h.StartAsync();

        h.LevelSwitch.MinimumLevel.Should().Be(LogEventLevel.Debug);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachRequest_IsOneLine_DenialsAlwaysAsWarnings(bool requestLogging)
    {
        await using var h = new WorkerHarness();
        var configuration = WorkerHarness.ValidConfiguration();
        configuration.Logging.RequestLoggingEnabled = requestLogging;
        await h.SaveConfigAsync(configuration);
        await h.StartAsync();
        var before = h.Logger.Entries.Count;

        h.Engine.Raise(new ProxyRequestEntry { ClientIp = "10.9.9.9", Method = "CONNECT", Destination = "smtp.example.com:587", StatusCode = 403, ErrorMessage = "Access denied by ACL", Outcome = ProxyRequestOutcome.Denied });
        h.Engine.Raise(new ProxyRequestEntry { ClientIp = "192.168.1.10", Method = "CONNECT", Destination = "smtp.example.com:587", StatusCode = 502, ErrorMessage = "Tunnel failed with status: 502", Outcome = ProxyRequestOutcome.Failed });
        h.Engine.Raise(new ProxyRequestEntry { ClientIp = "192.168.1.10", Method = "CONNECT", Destination = "smtp.example.com:587", StatusCode = 200, Outcome = ProxyRequestOutcome.Forwarded });

        // Only the request lines: the supervisor may be logging its start in the background.
        var lines = h.Logger.Entries.Skip(before).Where(e => e.Message.StartsWith("Proxy request", StringComparison.Ordinal)).ToList();
        lines.Should().HaveCount(requestLogging ? 3 : 2);
        lines[0].Should().Be((LogLevel.Warning, "Proxy request denied: 10.9.9.9 CONNECT smtp.example.com:587 - 403: Access denied by ACL"));
        lines[1].Should().Be((LogLevel.Warning, "Proxy request failed: 192.168.1.10 CONNECT smtp.example.com:587 - 502: Tunnel failed with status: 502"));
        if (requestLogging)
        {
            lines[2].Should().Be((LogLevel.Information, "Proxy request: 192.168.1.10 CONNECT smtp.example.com:587 - 200"));
        }
    }

    // ─── Task 5: firewall rules follow the configuration ─────────────────────────────────────────────────────

    [Fact]
    public async Task Firewall_TcpRuleFollowsTheListenerPort_AndDiscoveryGetsItsOwnUdpRule()
    {
        await using var h = new WorkerHarness();
        h.FirewallPermission = true;
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        await WorkerHarness.EventuallyAsync(() => h.Engine.State == ProxyState.Running, "the proxy started");

        h.CreatedRules.Should().Contain(r => r.Name == FirewallRuleNames.ManagedRule && r.Protocol == "TCP" && r.Port == 3128);
        h.CreatedRules.Should().Contain(r => r.Name == FirewallRuleNames.DiscoveryRule && r.Protocol == "UDP" && r.Port == 37421);
        h.CreatedRules.Should().NotContain(r => r.Protocol == "Any");

        h.CreatedRules.Clear();
        var moved = WorkerHarness.ValidConfiguration();
        moved.Listener.Port = 3130;
        (await h.SendAsync(IpcMessageTypes.UpdateConfiguration, moved)).Type.Should().Be(IpcMessageTypes.Success);

        h.CreatedRules.Should().Contain(r => r.Name == FirewallRuleNames.ManagedRule && r.Port == 3130);
    }

    // ─── Task 7: the destination host list applies without a proxy restart ───────────────────────────────────

    [Fact]
    public async Task HostRestrictionChange_RefreshesTheAclWithoutRestartingTheEngine()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        await WorkerHarness.EventuallyAsync(() => h.Engine.State == ProxyState.Running, "the proxy started");
        var stopsBefore = h.Engine.Stops;

        // Edited from what is stored, as the management app does (a new client entry would get a new id and restart).
        var restricted = await h.ConfigManager.LoadAsync();
        restricted.Security.DestinationHostRestrictionsEnabled = true;
        restricted.Security.AllowedDestinationHosts = new() { "smtp.office365.com" };
        var response = await h.SendAsync(IpcMessageTypes.UpdateConfiguration, restricted);

        response.Payload.Should().Be("Configuration applied.");
        h.Engine.Stops.Should().Be(stopsBefore);
        h.LastAclRefresh!.Security.AllowedDestinationHosts.Should().Equal("smtp.office365.com");
    }
}
