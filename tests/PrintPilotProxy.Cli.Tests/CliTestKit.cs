using System.Text.Json;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;

namespace PrintPilotProxy.Cli.Tests;

/// <summary>A management channel in memory: a configuration the commands read and change, and every request sent.</summary>
internal sealed class FakeIpcClient : IIpcClient
{
    public ProxyConfiguration Configuration { get; set; } = DefaultConfiguration();
    public List<IpcMessage> Sent { get; } = new();
    public Func<IpcMessage, IpcMessage?>? Override { get; set; }
    public IpcConnectFailure? ConnectFailure { get; set; }

    public static ProxyConfiguration DefaultConfiguration()
    {
        var configuration = new ProxyConfiguration();
        configuration.ClientAccess.Mode = ClientAccessMode.AllowList;
        configuration.ClientAccess.AllowedClients.Add(new AllowedClient { Id = "c1", IpOrCidr = "192.168.1.10", Name = "PC", Enabled = true });
        configuration.UpstreamProxy.ProtectedPassword = ConfigurationSecrets.UnchangedSentinel;
        return configuration;
    }

    public bool IsConnected => true;
    public Task<bool> ConnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(ConnectFailure is null);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public IEnumerable<IpcMessage> Mutations => Sent.Where(m => !LocalIpcClient.IsReadOnlyCommand(m.Type));

    public Task<IpcMessage> SendAsync(IpcMessage message, CancellationToken cancellationToken = default)
    {
        if (ConnectFailure is not null)
        {
            throw new IpcConnectException(ConnectFailure.Value, "fake");
        }

        Sent.Add(message);
        var custom = Override?.Invoke(message);
        if (custom is not null) return Task.FromResult(custom);

        IpcMessage Json(string type, object value) => new() { Type = type, CorrelationId = message.CorrelationId, Payload = JsonSerializer.Serialize(value, CommandContext.WireJson) };
        IpcMessage Ok(string text) => new() { Type = IpcMessageTypes.Success, CorrelationId = message.CorrelationId, Payload = text };

        return Task.FromResult(message.Type switch
        {
            IpcMessageTypes.GetStatus => Json(IpcMessageTypes.StatusResponse, new ProxyStatus { State = ProxyState.Running, ListeningAddress = "192.168.1.5:3128", DesiredRunning = true, DiscoveryRunning = true, DiscoveryPort = 37421, Platform = "Linux" }),
            IpcMessageTypes.GetConfiguration => Json(IpcMessageTypes.ConfigurationResponse, Configuration),
            IpcMessageTypes.UpdateConfiguration => Apply(message),
            IpcMessageTypes.GetBackups => Json(IpcMessageTypes.BackupsResponse, new[] { new ConfigurationBackupInfo { Name = "config_backup_1.json", SizeBytes = 10 } }),
            IpcMessageTypes.GetSecurityAudit => Json(IpcMessageTypes.SecurityAuditResponse, new PrintPilotProxy.Core.Security.SecurityAuditor().Audit(Configuration)),
            IpcMessageTypes.GetFirewallStatus => Json(IpcMessageTypes.FirewallStatusResponse, new FirewallStatus { Managed = false, ErrorMessage = "not managed; see docs/LINUX.md" }),
            IpcMessageTypes.GetNetworkInterfaces => Json(IpcMessageTypes.NetworkInterfacesResponse, new[] { new DiscoveredNetworkInterface { Name = "eth0", InterfaceType = "Ethernet", Addresses = new() { "192.168.1.5" } } }),
            IpcMessageTypes.GetRecentRequests => Json(IpcMessageTypes.RecentRequestsResponse, new[] { new ProxyRequestEntry { ClientIp = "192.168.1.10", Method = "CONNECT", Destination = "smtp.example.com:587", StatusCode = 200 } }),
            IpcMessageTypes.RunDiagnostics => Json(IpcMessageTypes.DiagnosticsResponse, new[] { new DiagnosticResult { Id = "proxy", Name = "Proxy Engine", Outcome = DiagnosticOutcome.Pass, Message = "ok" } }),
            _ => Ok($"{message.Type} done.")
        });
    }

    private IpcMessage Apply(IpcMessage message)
    {
        Configuration = JsonSerializer.Deserialize<ProxyConfiguration>(message.Payload!, CommandContext.WireJson)!;
        return new IpcMessage { Type = IpcMessageTypes.Success, CorrelationId = message.CorrelationId, Payload = "Configuration applied." };
    }
}

internal sealed class CliRun
{
    public required int ExitCode { get; init; }
    public required string Out { get; init; }
    public required string Error { get; init; }
}

internal static class Cli
{
    public static CliEnvironment Environment(FakeIpcClient client, bool interactive = false, string input = "", Func<string, string?>? secret = null, string? logFolder = null)
    {
        var service = new Mock<IPlatformServiceManager>();
        service.Setup(s => s.GetInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PlatformServiceInfo { Status = ServiceStatus.Running, StartupType = ServiceStartupType.Automatic });
        var paths = new Mock<IPlatformPathProvider>();
        paths.SetupGet(p => p.LogDirectory).Returns(logFolder ?? Path.Combine(Path.GetTempPath(), "ppx-cli-no-logs-" + Guid.NewGuid().ToString("N")));
        return new CliEnvironment
        {
            Out = new StringWriter(),
            Error = new StringWriter(),
            In = new StringReader(input),
            IsInteractive = interactive,
            OutputIsTerminal = false,
            ProgramName = "printpilotproxy",
            PlatformName = "Linux",
            CreateClient = () => client,
            CreateServiceManager = () => service.Object,
            CreatePaths = () => paths.Object,
            ReadSecret = secret,
            Endpoint = "/run/printpilotproxy/management.sock"
        };
    }

    public static async Task<CliRun> RunAsync(FakeIpcClient client, params string[] args) => await RunAsync(Environment(client), args);

    public static async Task<CliRun> RunAsync(CliEnvironment env, params string[] args)
    {
        var code = await CliApp.RunAsync(args, env);
        return new CliRun { ExitCode = code, Out = env.Out.ToString()!, Error = env.Error.ToString()! };
    }
}
