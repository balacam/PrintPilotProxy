using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Hosting;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Hosting;

public class ProxySupervisorTests
{
    private readonly FakeEngine _engine = new();
    private readonly Mock<IProxyDiscoveryService> _discovery = new();
    private readonly Mock<IConfigurationManager> _configManager = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ManualTime _time = new();
    private readonly FakeMonitor _monitor = new();
    private readonly List<ProxyConfiguration> _startedWith = new();
    private ProxyConfiguration _configuration = new();
    private bool _discoveryRunning;
    private int _discoveryStarts;

    /// <summary>How many of the next engine starts fail.</summary>
    private int _failNextStarts;

    public ProxySupervisorTests()
    {
        _configManager.Setup(c => c.LoadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _configuration);
        _discovery.Setup(d => d.GetStatus()).Returns(() => new DiscoveryStatus { IsRunning = _discoveryRunning });
        _discovery.SetupGet(d => d.IsRunning).Returns(() => _discoveryRunning);
        _discovery.Setup(d => d.StartAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            _discoveryStarts++;
            _discoveryRunning = true;
            return Task.CompletedTask;
        });
        _discovery.Setup(d => d.StopAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            _discoveryRunning = false;
            return Task.CompletedTask;
        });
    }

    private ProxySupervisor Create(ProxySupervisorOptions? options = null) => new(
        _engine, _discovery.Object, _configManager.Object, StartEngine, _gate,
        NullLogger.Instance, _monitor, options, _time);

    private Task StartEngine(ProxyConfiguration configuration, CancellationToken cancellationToken)
    {
        _startedWith.Add(configuration);
        if (_failNextStarts > 0)
        {
            _failNextStarts--;
            _engine.State = ProxyState.Faulted;
            throw new InvalidOperationException("Automatic listener mode could not find a usable local network address.");
        }

        _engine.State = ProxyState.Running;
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NotDesired_LeavesEverythingAlone()
    {
        using var supervisor = Create();

        await supervisor.ReconcileAsync();

        _startedWith.Should().BeEmpty();
        _discoveryStarts.Should().Be(0);
    }

    [Fact]
    public async Task Desired_StartsEngineAndDiscovery()
    {
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        await supervisor.ReconcileAsync();

        _engine.State.Should().Be(ProxyState.Running);
        _startedWith.Should().HaveCount(1);
        _discoveryStarts.Should().Be(1);
    }

    [Fact]
    public async Task StartFailures_AreRetriedBeyondTheOldThreeAttemptLimit_WithBackoff()
    {
        _failNextStarts = 6;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        var expectedDelays = new[] { 5, 10, 20, 40, 80, 160 };
        await supervisor.ReconcileAsync();
        foreach (var delay in expectedDelays)
        {
            var attemptsBefore = _startedWith.Count;

            // Not yet due: no attempt.
            _time.Advance(TimeSpan.FromSeconds(delay) - TimeSpan.FromMilliseconds(1));
            await supervisor.ReconcileAsync();
            _startedWith.Should().HaveCount(attemptsBefore);

            _time.Advance(TimeSpan.FromMilliseconds(1));
            await supervisor.ReconcileAsync();
            _startedWith.Should().HaveCount(attemptsBefore + 1);
        }

        _startedWith.Should().HaveCount(7);
        _engine.State.Should().Be(ProxyState.Running);
        supervisor.ConsecutiveEngineFailures.Should().Be(0);
    }

    [Fact]
    public async Task State_ReportsRetryingWithTheReason_UntilAStartSucceeds()
    {
        _failNextStarts = 2;
        using var supervisor = Create();
        supervisor.State.DesiredRunning.Should().BeFalse();
        supervisor.State.StartRetryPending.Should().BeFalse();

        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        var retrying = supervisor.State;
        retrying.DesiredRunning.Should().BeTrue();
        retrying.StartRetryPending.Should().BeTrue();
        retrying.FailedStartAttempts.Should().Be(1);
        retrying.NextStartAttempt.Should().Be(_time.GetUtcNow() + TimeSpan.FromSeconds(5));
        retrying.LastStartError.Should().Contain("usable local network address");

        _time.Advance(TimeSpan.FromSeconds(5));
        await supervisor.ReconcileAsync();
        supervisor.State.FailedStartAttempts.Should().Be(2);
        supervisor.State.NextStartAttempt.Should().Be(_time.GetUtcNow() + TimeSpan.FromSeconds(10));

        _time.Advance(TimeSpan.FromSeconds(10));
        await supervisor.ReconcileAsync();
        var running = supervisor.State;
        running.StartRetryPending.Should().BeFalse();
        running.FailedStartAttempts.Should().Be(0);
        running.NextStartAttempt.Should().BeNull();
        running.LastStartError.Should().BeNull();
    }

    [Fact]
    public async Task State_AfterGivingUp_IsNotPendingButKeepsTheReason()
    {
        _configuration.Service.AutoRestartOnFailure = false;
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        await supervisor.ReconcileAsync();

        supervisor.State.StartRetryPending.Should().BeFalse();
        supervisor.State.FailedStartAttempts.Should().Be(1);
        supervisor.State.LastStartError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task State_UnreadableConfiguration_IsTheLastStartError()
    {
        _configManager.Setup(c => c.LoadAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConfigurationUnreadableException("config.json", "'b' is an invalid start of a value."));
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        await supervisor.ReconcileAsync();

        _startedWith.Should().BeEmpty("nothing is started on guessed settings");
        supervisor.State.StartRetryPending.Should().BeTrue();
        supervisor.State.LastStartError.Should().Contain("cannot be read");
    }

    [Fact]
    public void BackoffDelay_DoublesFromTheConfiguredDelayAndIsCapped()
    {
        using var supervisor = Create();

        var delays = new List<double>();
        for (var failures = 1; failures <= 10; failures++)
        {
            delays.Add(supervisor.BackoffDelay(5, failures).TotalSeconds);
        }

        delays.Should().Equal(5, 10, 20, 40, 80, 160, 300, 300, 300, 300);
        supervisor.BackoffDelay(1000, 1).Should().Be(TimeSpan.FromSeconds(300));
        supervisor.BackoffDelay(0, 1).Should().Be(TimeSpan.FromSeconds(1));
        supervisor.BackoffDelay(5, int.MaxValue).Should().Be(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task AutoRestartDisabled_MakesASingleAttempt()
    {
        _configuration.Service.AutoRestartOnFailure = false;
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        await supervisor.ReconcileAsync();
        _time.Advance(TimeSpan.FromHours(1));
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(1);
        _engine.State.Should().Be(ProxyState.Faulted);
    }

    [Fact]
    public async Task EachAttempt_ReloadsTheConfiguration()
    {
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        var fixedConfiguration = new ProxyConfiguration();
        _configuration = fixedConfiguration;
        _time.Advance(TimeSpan.FromSeconds(5));
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(2);
        _startedWith[1].Should().BeSameAs(fixedConfiguration);
    }

    [Fact]
    public async Task DeliberateStop_IsNeverUndone()
    {
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        // StopProxy: desired state first, then the engine stops.
        supervisor.SetDesiredRunning(false);
        _engine.State = ProxyState.Stopped;
        _discoveryRunning = false;
        _time.Advance(TimeSpan.FromHours(1));
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(1);
        _engine.State.Should().Be(ProxyState.Stopped);
        _discoveryStarts.Should().Be(1);
    }

    [Theory]
    [InlineData(ProxyState.Faulted)]
    [InlineData(ProxyState.Stopped)]
    public async Task EngineThatDiesWhileItShouldRun_IsRestarted(ProxyState deadState)
    {
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        _engine.State = deadState;
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(2);
        _engine.State.Should().Be(ProxyState.Running);
    }

    [Fact]
    public async Task RunningEngine_IsAskedToRefreshItsListenersOnTheNextPass()
    {
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();
        _engine.RefreshCalls.Should().Be(0, "a fresh start has just bound the current addresses");

        _monitor.Raise();
        await supervisor.ReconcileAsync();

        _engine.RefreshCalls.Should().Be(1);
    }

    [Fact]
    public async Task AddressChange_WhileWaitingOutABackoff_RetriesAtOnce()
    {
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        await supervisor.ReconcileAsync();
        _startedWith.Should().HaveCount(1, "the retry is not due yet");

        _monitor.Raise();
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(2);
        _engine.State.Should().Be(ProxyState.Running);
    }

    [Fact]
    public async Task ConfigurationChange_ResetsTheBackoff()
    {
        _configuration.Service.AutoRestartOnFailure = false;
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        // The operator turns recovery back on (or fixes the adapter) through the management channel.
        _configuration = new ProxyConfiguration();
        supervisor.NotifyConfigurationChanged();
        await supervisor.ReconcileAsync();

        _startedWith.Should().HaveCount(2);
        _engine.State.Should().Be(ProxyState.Running);
    }

    [Fact]
    public async Task StartNow_ReportsTheFailureAndKeepsRetryingInTheBackground()
    {
        _failNextStarts = 1;
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        var start = () => supervisor.StartNowAsync();
        await start.Should().ThrowAsync<InvalidOperationException>();

        _time.Advance(TimeSpan.FromSeconds(5));
        await supervisor.ReconcileAsync();
        _engine.State.Should().Be(ProxyState.Running);
    }

    [Fact]
    public async Task DiscoveryWhoseTransportDied_IsStoppedAndStartedAgain()
    {
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);
        await supervisor.ReconcileAsync();

        // The service still believes it runs, but the status says the transport is down.
        _discovery.Setup(d => d.GetStatus()).Returns(new DiscoveryStatus { IsRunning = false });
        _discovery.SetupGet(d => d.IsRunning).Returns(true);
        await supervisor.ReconcileAsync();

        _discovery.Verify(d => d.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
        _discoveryStarts.Should().Be(2);
    }

    [Fact]
    public async Task DiscoveryStartFailure_IsRetriedWithBackoff()
    {
        var failures = 2;
        _discovery.Setup(d => d.StartAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            _discoveryStarts++;
            if (failures-- > 0) throw new System.Net.Sockets.SocketException(10048);
            _discoveryRunning = true;
            return Task.CompletedTask;
        });
        using var supervisor = Create();
        supervisor.SetDesiredRunning(true);

        await supervisor.ReconcileAsync();
        await supervisor.ReconcileAsync();
        _discoveryStarts.Should().Be(1, "the retry is not due yet");

        _time.Advance(TimeSpan.FromSeconds(5));
        await supervisor.ReconcileAsync();
        _time.Advance(TimeSpan.FromSeconds(10));
        await supervisor.ReconcileAsync();

        _discoveryStarts.Should().Be(3);
        _discoveryRunning.Should().BeTrue();
        _engine.State.Should().Be(ProxyState.Running, "a discovery failure never affects the engine");
    }

    [Fact]
    public async Task Run_WaitsForTheGate_SoItCannotInterleaveWithACommand()
    {
        using var supervisor = Create(new ProxySupervisorOptions { CheckInterval = TimeSpan.FromMilliseconds(20) });
        using var cts = new CancellationTokenSource();

        await _gate.WaitAsync();
        supervisor.SetDesiredRunning(true);
        var run = supervisor.RunAsync(cts.Token);
        await Task.Delay(200);
        _startedWith.Should().BeEmpty("a management command holds the gate");

        _gate.Release();
        await WaitUntilAsync(() => _engine.State == ProxyState.Running);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Run_RetriesOnItsOwnUntilTheStartSucceeds()
    {
        _failNextStarts = 3;
        _configuration.Service.RestartDelaySeconds = 1;
        var time = TimeProvider.System;
        using var supervisor = new ProxySupervisor(
            _engine, _discovery.Object, _configManager.Object, StartEngine, _gate, NullLogger.Instance, _monitor,
            new ProxySupervisorOptions { DelayUnit = TimeSpan.FromMilliseconds(10), CheckInterval = TimeSpan.FromSeconds(30) }, time);
        using var cts = new CancellationTokenSource();
        supervisor.SetDesiredRunning(true);

        var run = supervisor.RunAsync(cts.Token);
        await WaitUntilAsync(() => _engine.State == ProxyState.Running);

        _startedWith.Should().HaveCount(4);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 16, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeMonitor : INetworkChangeMonitor
    {
        public event EventHandler? AddressesChanged;
        public void Raise() => AddressesChanged?.Invoke(this, EventArgs.Empty);
        public void Dispose() { }
    }

    private sealed class FakeEngine : IProxyEngine
    {
        public volatile ProxyState State = ProxyState.Stopped;
        public int RefreshCalls;

        public Task StartAsync(ProxyConfiguration configuration, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The supervisor starts the engine through its start delegate.");

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            State = ProxyState.Stopped;
            return Task.CompletedTask;
        }

        public Task<bool> RefreshListenersAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RefreshCalls);
            return Task.FromResult(false);
        }

        public ProxyStatus GetStatus() => new() { State = State };
        public IReadOnlyList<ProxyRequestEntry> GetRecentRequests(int count = 100) => Array.Empty<ProxyRequestEntry>();
        public event EventHandler<ProxyRequestEntry>? RequestProcessed { add { } remove { } }
        public event EventHandler<ProxyErrorEventArgs>? ErrorOccurred { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
