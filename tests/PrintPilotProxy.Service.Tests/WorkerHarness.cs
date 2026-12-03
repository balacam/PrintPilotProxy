using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Security;
using PrintPilotProxy.Infrastructure.Configuration;
using Serilog.Core;
using Serilog.Events;

namespace PrintPilotProxy.Service.Tests;

/// <summary>
/// A <see cref="ProxyWorker"/> with a real configuration manager on a temporary folder and fakes for everything that
/// would touch the machine (engine, pipe, firewall, network). Nothing here creates C:\ProgramData\PrintPilotProxy.
/// </summary>
internal sealed class WorkerHarness : IAsyncDisposable
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Service.Tests", Guid.NewGuid().ToString("N"));
    private bool _started;

    public WorkerHarness() : this(null, null)
    {
    }

    /// <param name="protector">Data protector for UpdateUpstreamProxy (null: none, as before).</param>
    /// <param name="firewall">A real firewall manager instead of the mock (e.g. the Linux "not managed" one).</param>
    public WorkerHarness(IDataProtector? protector, IPlatformFirewallManager? firewall)
    {
        Paths = new TempPaths(_root);
        Directory.CreateDirectory(_root);
        ConfigManager = new JsonConfigurationManager(Paths);

        NetworkDiscovery.Setup(d => d.GetUsablePrivateIpAddressesAsync()).ReturnsAsync(new[] { IPAddress.Loopback });
        NetworkDiscovery.Setup(d => d.GetInterfacesAsync()).ReturnsAsync(new List<DiscoveredNetworkInterface>
        {
            new() { Name = "Loopback", IsOperational = true, Addresses = new List<string> { "127.0.0.1" } }
        });
        NetworkManager.Setup(n => n.IsPortAvailable(It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        Discovery.Setup(d => d.GetStatus()).Returns(() => new DiscoveryStatus { IsRunning = _discoveryRunning });
        Discovery.SetupGet(d => d.IsRunning).Returns(() => _discoveryRunning);
        Discovery.Setup(d => d.StartAsync(It.IsAny<CancellationToken>())).Returns(() => { _discoveryRunning = true; return Task.CompletedTask; });
        Discovery.Setup(d => d.StopAsync(It.IsAny<CancellationToken>())).Returns(() => { _discoveryRunning = false; return Task.CompletedTask; });
        Acl.Setup(a => a.Refresh(It.IsAny<ProxyConfiguration>())).Callback<ProxyConfiguration>(c => LastAclRefresh = c);
        Firewall.SetupGet(f => f.HasPermission).Returns(() => FirewallPermission);
        Firewall.Setup(f => f.CreateRuleAsync(It.IsAny<FirewallRule>(), It.IsAny<CancellationToken>()))
            .Returns(async (FirewallRule rule, CancellationToken _) =>
            {
                lock (CreatedRules) CreatedRules.Add(rule);
                await FirewallGate.Task;
                return true;
            });
        Firewall.Setup(f => f.RemoveRuleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        Worker = new ProxyWorker(
            Logger, Engine, Discovery.Object, ConfigManager, firewall ?? Firewall.Object, NetworkManager.Object, NetworkDiscovery.Object,
            Ipc, Acl.Object, Mock.Of<IDiagnosticsRunner>(), Mock.Of<IInternetConnectivityTester>(), new SecurityAuditor(),
            securityValidator: null, networkMonitor: null, levelSwitch: LevelSwitch, dataProtector: protector);
    }

    private bool _discoveryRunning;

    public TempPaths Paths { get; }
    public JsonConfigurationManager ConfigManager { get; }
    public FakeEngine Engine { get; } = new();
    public FakeIpcServer Ipc { get; } = new();
    public CapturingLogger Logger { get; } = new();
    public LoggingLevelSwitch LevelSwitch { get; } = new(LogEventLevel.Information);
    public Mock<IProxyDiscoveryService> Discovery { get; } = new();
    public Mock<IPlatformFirewallManager> Firewall { get; } = new();
    public Mock<IPlatformNetworkManager> NetworkManager { get; } = new();
    public Mock<INetworkInterfaceDiscovery> NetworkDiscovery { get; } = new();
    public Mock<IAccessControlList> Acl { get; } = new();
    public ProxyWorker Worker { get; }
    public ProxyConfiguration? LastAclRefresh { get; private set; }
    public bool FirewallPermission { get; set; }
    public List<FirewallRule> CreatedRules { get; } = new();

    /// <summary>Completed by default; replace it to make firewall rule creation block (a command holding the gate).</summary>
    public TaskCompletionSource FirewallGate { get; set; } = Completed();

    public static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    /// <summary>A configuration that starts cleanly against the fakes.</summary>
    public static ProxyConfiguration ValidConfiguration()
    {
        var config = new ProxyConfiguration();
        config.ClientAccess.Mode = ClientAccessMode.AllowList;
        config.ClientAccess.AllowedClients.Add(new AllowedClient { Name = "PC", IpOrCidr = "192.168.1.10", Enabled = true });
        return config;
    }

    public Task WriteConfigFileAsync(string content) => File.WriteAllTextAsync(Paths.ConfigurationFilePath, content);

    public Task SaveConfigAsync(ProxyConfiguration configuration) => ConfigManager.SaveAsync(configuration);

    /// <summary>
    /// Starts the worker and waits until it has processed the configuration at service start (it refreshes the access
    /// control list either way). ExecuteAsync runs in the background, so returning earlier would race it.
    /// </summary>
    public async Task StartAsync()
    {
        _started = true;
        await Worker.StartAsync(CancellationToken.None);
        await EventuallyAsync(() => LastAclRefresh is not null && Ipc.Running, "the worker processed its start-up configuration");
    }

    public Task StopAsync() => Worker.StopAsync(CancellationToken.None);

    public Task<IpcMessage> SendAsync(string type, string? payload = null)
        => Ipc.SendAsync(new IpcMessage { Type = type, Payload = payload });

    public Task<IpcMessage> SendAsync(string type, ProxyConfiguration configuration)
        => SendAsync(type, JsonSerializer.Serialize(configuration, Json));

    public async Task<ProxyStatus> StatusAsync()
    {
        var response = await SendAsync(IpcMessageTypes.GetStatus);
        return JsonSerializer.Deserialize<ProxyStatus>(response.Payload!, Json)!;
    }

    public static async Task EventuallyAsync(Func<bool> condition, string because, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {because}.");
            }

            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        FirewallGate.TrySetResult();
        if (_started)
        {
            try { await Worker.StopAsync(CancellationToken.None); } catch { /* already stopped */ }
        }

        Worker.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class TempPaths : IPlatformPathProvider
{
    public TempPaths(string root) => ConfigurationDirectory = root;

    public string ConfigurationDirectory { get; }
    public string LogDirectory => Path.Combine(ConfigurationDirectory, "logs");
    public string DataDirectory => Path.Combine(ConfigurationDirectory, "data");
    public string BackupDirectory => Path.Combine(ConfigurationDirectory, "backups");
    public string ConfigurationFilePath => Path.Combine(ConfigurationDirectory, "config.json");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(ConfigurationDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(BackupDirectory);
    }
}

/// <summary>The named-pipe server, minus the pipe: the test calls the worker's handler directly.</summary>
internal sealed class FakeIpcServer : IIpcServer
{
    private Func<IpcMessage, Task<IpcMessage>>? _handler;

    /// <summary>The last handler the worker registered, kept after it unregistered (a message already in flight).</summary>
    public Func<IpcMessage, Task<IpcMessage>>? LastHandler { get; private set; }

    public event Func<IpcMessage, Task<IpcMessage>>? MessageReceived
    {
        add { _handler += value; LastHandler = value; }
        remove { _handler -= value; }
    }

    public bool Running { get; private set; }

    public Task<IpcMessage> SendAsync(IpcMessage message)
        => (_handler ?? throw new InvalidOperationException("The worker is not listening."))(message);

    public Task StartAsync(CancellationToken cancellationToken = default) { Running = true; return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken = default) { Running = false; return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeEngine : IProxyEngine
{
    private readonly object _lock = new();
    public ProxyState State { get; set; } = ProxyState.Stopped;
    public List<ProxyConfiguration> StartedWith { get; } = new();
    public int Stops { get; private set; }
    public int FailStarts { get; set; }

    public event EventHandler<ProxyRequestEntry>? RequestProcessed;
    public event EventHandler<ProxyErrorEventArgs>? ErrorOccurred { add { } remove { } }

    public Task StartAsync(ProxyConfiguration configuration, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            StartedWith.Add(configuration);
            if (FailStarts > 0)
            {
                FailStarts--;
                State = ProxyState.Faulted;
                throw new InvalidOperationException("The configured listener address is not assigned to this computer.");
            }

            State = ProxyState.Running;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            Stops++;
            State = ProxyState.Stopped;
        }

        return Task.CompletedTask;
    }

    public Task<bool> RefreshListenersAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public ProxyStatus GetStatus() => new() { State = State };
    public IReadOnlyList<ProxyRequestEntry> GetRecentRequests(int count = 100) => Array.Empty<ProxyRequestEntry>();
    public void Raise(ProxyRequestEntry entry) => RequestProcessed?.Invoke(this, entry);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class CapturingLogger : ILogger<ProxyWorker>
{
    private readonly List<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get { lock (_entries) return _entries.ToList(); }
    }

    public IReadOnlyList<string> At(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Message).ToList();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
    }
}
