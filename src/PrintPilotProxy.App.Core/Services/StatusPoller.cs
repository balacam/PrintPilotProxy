using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.Services;

/// <summary>A periodic tick. Each app uses its UI toolkit's dispatcher timer; tests supply their own.</summary>
public interface IPollingTimer : IDisposable
{
    TimeSpan Interval { get; set; }

    /// <summary>Raised on the thread that owns the timer (the UI thread for the dispatcher implementation).</summary>
    event EventHandler? Tick;

    void Start();

    void Stop();
}

/// <summary>What the service reported in one poll.</summary>
/// <param name="Status">The engine and supervision status, or null when the service did not answer.</param>
/// <param name="Configuration">The configuration, fetched only while a subscriber asked for it and the service answered.</param>
/// <param name="RetrievedAt">When the poll finished.</param>
public sealed record StatusSnapshot(ProxyStatus? Status, ProxyConfiguration? Configuration, DateTimeOffset RetrievedAt)
{
    public bool IsConnected => Status is not null;

    /// <summary>Why the service did not answer (not running, or this account may not use the channel).</summary>
    public ServiceConnectionState ConnectionState { get; init; } = ServiceConnectionState.Unknown;
}

/// <summary>
/// The one status poll of the management app. Pages used to run a 5-second timer each and send their own status
/// requests over the single named-pipe connection; now one timer polls and every subscriber gets the same snapshot.
/// The timer runs only while someone is subscribed, polls never overlap (a request for a refresh while one is running
/// joins it), and the configuration is fetched only while a subscriber needs it.
/// <para>
/// Free of UI-toolkit types: the WPF and the Avalonia app each inject their own <see cref="IPollingTimer"/>. Meant to
/// be used from the UI thread: subscribers are called on the thread that awaited the poll.
/// </para>
/// </summary>
public sealed class StatusPoller : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    private readonly IpcClientService _ipc;
    private readonly IPollingTimer _timer;
    private readonly object _lock = new();
    private readonly List<Subscription> _subscriptions = new();
    private Task? _inFlight;
    private bool _disposed;

    public StatusPoller(IpcClientService ipc, IPollingTimer timer)
    {
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _timer.Interval = DefaultInterval;
        _timer.Tick += OnTick;
    }

    /// <summary>The most recent snapshot, or null before the first poll finished.</summary>
    public StatusSnapshot? Latest { get; private set; }

    /// <summary>Number of active subscriptions (for tests and diagnostics).</summary>
    public int SubscriberCount
    {
        get { lock (_lock) return _subscriptions.Count; }
    }

    /// <summary>
    /// Calls <paramref name="onSnapshot"/> after every poll until the returned handle is disposed, and polls once right
    /// away so a new page does not wait a full interval. Set <paramref name="includeConfiguration"/> when the handler
    /// reads <see cref="StatusSnapshot.Configuration"/>.
    /// </summary>
    public IDisposable Subscribe(Func<StatusSnapshot, Task> onSnapshot, bool includeConfiguration = false)
    {
        ArgumentNullException.ThrowIfNull(onSnapshot);
        var subscription = new Subscription(this, onSnapshot, includeConfiguration);
        bool first;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _subscriptions.Add(subscription);
            first = _subscriptions.Count == 1;
        }

        if (first)
        {
            _timer.Start();
        }

        // A poll that is already running took its list of subscribers before this one joined and would not call it.
        _ = RequestFreshAsync();
        return subscription;
    }

    /// <summary>
    /// Polls after any poll that is already running, so the result reflects the state after the caller's own change
    /// (a start or stop command) and reaches subscribers that joined after that poll began.
    /// </summary>
    public async Task RequestFreshAsync()
    {
        Task? running;
        lock (_lock)
        {
            running = _inFlight is { IsCompleted: false } ? _inFlight : null;
        }

        if (running is not null)
        {
            await running;
        }

        await RefreshAsync();
    }

    /// <summary>Polls now and notifies every subscriber; joins a poll that is already running.</summary>
    public Task RefreshAsync()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (_inFlight is { IsCompleted: false })
            {
                return _inFlight;
            }

            _inFlight = PollAsync();
            return _inFlight;
        }
    }

    private void OnTick(object? sender, EventArgs e) => _ = RefreshAsync();

    private async Task PollAsync()
    {
        // Let the caller of RefreshAsync store _inFlight before any work (and any re-entrant RefreshAsync) happens.
        await Task.Yield();

        Subscription[] subscribers;
        lock (_lock)
        {
            subscribers = _subscriptions.ToArray();
        }

        ProxyStatus? status = null;
        ProxyConfiguration? configuration = null;
        var connectionState = ServiceConnectionState.NotReachable;
        try
        {
            status = await _ipc.GetStatusAsync();
            // Read right after the status request: a configuration request below must not overwrite why the status
            // request failed.
            connectionState = _ipc.ConnectionState;
            // Skipped when the service did not answer: each request would wait out its own connect timeout.
            if (status is not null && subscribers.Any(s => s.IncludeConfiguration))
            {
                configuration = await _ipc.GetConfigurationAsync();
            }
        }
        catch
        {
            // IpcClientService reports failures as null; anything else still means "no answer".
            status = null;
            configuration = null;
        }

        var snapshot = new StatusSnapshot(status, configuration, DateTimeOffset.UtcNow) { ConnectionState = connectionState };
        Latest = snapshot;

        foreach (var subscriber in subscribers)
        {
            if (!subscriber.IsActive)
            {
                continue;
            }

            try
            {
                await subscriber.Handler(snapshot);
            }
            catch
            {
                // One page failing to render a snapshot must not keep the others from getting it.
            }
        }
    }

    private void Remove(Subscription subscription)
    {
        bool last;
        lock (_lock)
        {
            if (!_subscriptions.Remove(subscription))
            {
                return;
            }

            last = _subscriptions.Count == 0;
        }

        if (last)
        {
            _timer.Stop();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _subscriptions.Clear();
        }

        _timer.Tick -= OnTick;
        _timer.Stop();
        _timer.Dispose();
    }

    private sealed class Subscription : IDisposable
    {
        private readonly StatusPoller _owner;
        private volatile bool _active = true;

        public Subscription(StatusPoller owner, Func<StatusSnapshot, Task> handler, bool includeConfiguration)
        {
            _owner = owner;
            Handler = handler;
            IncludeConfiguration = includeConfiguration;
        }

        public Func<StatusSnapshot, Task> Handler { get; }
        public bool IncludeConfiguration { get; }
        public bool IsActive => _active;

        public void Dispose()
        {
            _active = false;
            _owner.Remove(this);
        }
    }
}
