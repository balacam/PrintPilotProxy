using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using Xunit;

namespace PrintPilotProxy.App.Tests;

/// <summary>One status poll for the whole app instead of one timer and one set of requests per page.</summary>
public class StatusPollerTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly List<string> _requests = new();
    private readonly FakeTimer _timer = new();
    private bool _serviceUp = true;

    private StatusPoller CreatePoller()
    {
        var client = new Mock<IIpcClient>();
        client.Setup(c => c.SendAsync(It.IsAny<IpcMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IpcMessage message, CancellationToken _) =>
            {
                lock (_requests) _requests.Add(message.Type);
                if (!_serviceUp) throw new InvalidOperationException("pipe down");
                return message.Type switch
                {
                    IpcMessageTypes.GetStatus => new IpcMessage
                    {
                        Type = IpcMessageTypes.StatusResponse,
                        Payload = JsonSerializer.Serialize(new ProxyStatus { State = ProxyState.Running, StartRetryPending = false }, Json)
                    },
                    IpcMessageTypes.GetConfiguration => new IpcMessage
                    {
                        Type = IpcMessageTypes.ConfigurationResponse,
                        Payload = JsonSerializer.Serialize(new ProxyConfiguration(), Json)
                    },
                    _ => new IpcMessage { Type = IpcMessageTypes.Error }
                };
            });
        return new StatusPoller(new IpcClientService(client.Object), _timer);
    }

    private int Count(string type)
    {
        lock (_requests) return _requests.Count(r => r == type);
    }

    [Fact]
    public async Task ThreeSubscribers_ShareOneStatusRequestPerTick()
    {
        using var poller = CreatePoller();
        var received = new int[3];
        for (var i = 0; i < 3; i++)
        {
            var index = i;
            poller.Subscribe(_ => { Interlocked.Increment(ref received[index]); return Task.CompletedTask; });
        }

        // Let the initial polls each subscription asked for settle.
        for (var i = 0; i < 3; i++)
        {
            await poller.RequestFreshAsync();
        }

        _timer.Interval.Should().Be(TimeSpan.FromSeconds(5));
        var requestsBefore = Count(IpcMessageTypes.GetStatus);
        var receivedBefore = received.ToArray();

        _timer.Fire();
        await poller.RefreshAsync(); // joins the poll the tick started

        Count(IpcMessageTypes.GetStatus).Should().Be(requestsBefore + 1, "one tick is one status request, whatever the number of pages");
        received.Select((n, i) => n - receivedBefore[i]).Should().OnlyContain(delta => delta == 1);
        poller.Latest!.Status!.State.Should().Be(ProxyState.Running);
    }

    [Fact]
    public async Task RefreshWhilePolling_JoinsTheRunningPoll()
    {
        using var poller = CreatePoller();
        poller.Subscribe(_ => Task.CompletedTask);
        for (var i = 0; i < 3; i++)
        {
            await poller.RequestFreshAsync();
        }

        var before = Count(IpcMessageTypes.GetStatus);
        var first = poller.RefreshAsync();
        var second = poller.RefreshAsync();
        second.Should().BeSameAs(first);
        await first;

        Count(IpcMessageTypes.GetStatus).Should().Be(before + 1);
    }

    [Fact]
    public async Task Configuration_IsFetchedOnlyWhileASubscriberNeedsIt()
    {
        using var poller = CreatePoller();
        poller.Subscribe(_ => Task.CompletedTask);
        await poller.RequestFreshAsync();
        Count(IpcMessageTypes.GetConfiguration).Should().Be(0);
        poller.Latest!.Configuration.Should().BeNull();

        using (poller.Subscribe(_ => Task.CompletedTask, includeConfiguration: true))
        {
            await poller.RequestFreshAsync();
            Count(IpcMessageTypes.GetConfiguration).Should().BeGreaterThan(0);
            poller.Latest!.Configuration.Should().NotBeNull();
        }

        var afterUnsubscribe = Count(IpcMessageTypes.GetConfiguration);
        await poller.RequestFreshAsync();
        Count(IpcMessageTypes.GetConfiguration).Should().Be(afterUnsubscribe);
    }

    [Fact]
    public async Task ServiceDown_PublishesADisconnectedSnapshot_WithoutAskingForTheConfiguration()
    {
        _serviceUp = false;
        using var poller = CreatePoller();
        StatusSnapshot? seen = null;
        poller.Subscribe(s => { seen = s; return Task.CompletedTask; }, includeConfiguration: true);

        await poller.RequestFreshAsync();

        seen.Should().NotBeNull();
        seen!.IsConnected.Should().BeFalse();
        Count(IpcMessageTypes.GetConfiguration).Should().Be(0, "each request would only wait out the pipe's connect timeout");
    }

    [Fact]
    public async Task Timer_RunsOnlyWhileSomeoneIsSubscribed()
    {
        using var poller = CreatePoller();
        _timer.Running.Should().BeFalse();

        var first = poller.Subscribe(_ => Task.CompletedTask);
        var second = poller.Subscribe(_ => Task.CompletedTask);
        _timer.Running.Should().BeTrue();

        first.Dispose();
        _timer.Running.Should().BeTrue();
        second.Dispose();
        _timer.Running.Should().BeFalse();
        poller.SubscriberCount.Should().Be(0);
        await poller.RequestFreshAsync();
    }

    [Fact]
    public async Task OneFailingSubscriber_DoesNotStopTheOthers()
    {
        using var poller = CreatePoller();
        var called = 0;
        poller.Subscribe(_ => throw new InvalidOperationException("page bug"));
        poller.Subscribe(_ => { Interlocked.Increment(ref called); return Task.CompletedTask; });

        await poller.RequestFreshAsync();

        called.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Disposed_UnsubscribedHandlerIsNotCalledAgain()
    {
        using var poller = CreatePoller();
        var calls = 0;
        var subscription = poller.Subscribe(_ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        await poller.RequestFreshAsync();
        var afterFirst = calls;

        subscription.Dispose();
        _timer.Fire();
        await poller.RequestFreshAsync();

        calls.Should().Be(afterFirst);
    }

    private sealed class FakeTimer : IPollingTimer
    {
        public TimeSpan Interval { get; set; }
        public bool Running { get; private set; }
        public event EventHandler? Tick;
        public void Start() => Running = true;
        public void Stop() => Running = false;
        public void Dispose() => Running = false;
        public void Fire() => Tick?.Invoke(this, EventArgs.Empty);
    }
}
