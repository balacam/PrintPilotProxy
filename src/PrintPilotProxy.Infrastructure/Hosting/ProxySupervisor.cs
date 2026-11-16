using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Hosting;

/// <summary>Timing knobs for <see cref="ProxySupervisor"/>. The defaults are the production values.</summary>
public sealed class ProxySupervisorOptions
{
    /// <summary>
    /// What one unit of <c>Service.RestartDelaySeconds</c> means. One second in production; tests shrink it so a
    /// backoff sequence runs in milliseconds.
    /// </summary>
    public TimeSpan DelayUnit { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound of the retry delay, in delay units. It also bounds how often a failure is logged.</summary>
    public int MaxDelayUnits { get; init; } = 300;

    /// <summary>
    /// How often the supervisor looks at the engine without being woken. It is the safety net for state changes nobody
    /// signals: an address change the operating system did not report, or an engine that faulted on its own.
    /// </summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>What <see cref="ProxySupervisor"/> is doing, for the status response.</summary>
/// <param name="DesiredRunning">Whether the operator wants the proxy running.</param>
/// <param name="StartRetryPending">The proxy should run but is not, and another start attempt is scheduled.</param>
/// <param name="FailedStartAttempts">Engine start attempts that failed since the last successful start.</param>
/// <param name="NextStartAttempt">When the next attempt is due, while one is pending.</param>
/// <param name="LastStartError">Why the last attempt failed, until a start succeeds.</param>
public sealed record SupervisionState(
    bool DesiredRunning,
    bool StartRetryPending,
    int FailedStartAttempts,
    DateTimeOffset? NextStartAttempt,
    string? LastStartError);

/// <summary>
/// Keeps the proxy engine and UDP discovery in the state the operator asked for.
/// <para>
/// The supervisor remembers whether the proxy should be running (service start with <c>AutoStartProxy</c>, or the
/// <c>StartProxy</c>/<c>RestartProxy</c> commands) or was stopped on purpose (<c>StopProxy</c>). While it should run
/// and the engine is <see cref="ProxyState.Stopped"/> or <see cref="ProxyState.Faulted"/>, the start is retried with
/// capped exponential backoff, reloading config.json each time so a fix sent over the management channel is picked
/// up. With <c>Service.AutoRestartOnFailure</c> off it makes a single attempt, as before. A deliberate stop is never
/// undone. When the machine's addresses change, the engine is asked to bring its listeners in line.
/// </para>
/// <para>
/// Every pass runs under the same gate as the state-changing management commands, so it can never interleave with a
/// configuration apply or an operator start/stop. Methods documented as "caller holds the gate" are for those
/// command handlers.
/// </para>
/// </summary>
public sealed class ProxySupervisor : IDisposable
{
    private readonly IProxyEngine _engine;
    private readonly IProxyDiscoveryService _discovery;
    private readonly IConfigurationManager _configManager;
    private readonly Func<ProxyConfiguration, CancellationToken, Task> _startEngine;
    private readonly SemaphoreSlim _gate;
    private readonly ILogger _logger;
    private readonly INetworkChangeMonitor? _networkMonitor;
    private readonly ProxySupervisorOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _wake = new(0, 1);

    // Mutated only while the gate is held.
    private bool _desiredRunning;
    private RetryState _engineRetry;
    private RetryState _discoveryRetry;
    // Set from the network monitor's thread, consumed by the next pass (Interlocked).
    private int _addressesChanged;

    /// <summary>Retry bookkeeping for one supervised component.</summary>
    private struct RetryState
    {
        public int Failures;
        public DateTimeOffset NextAttempt;
        public bool GaveUp;
    }

    public ProxySupervisor(
        IProxyEngine engine,
        IProxyDiscoveryService discovery,
        IConfigurationManager configManager,
        Func<ProxyConfiguration, CancellationToken, Task> startEngine,
        SemaphoreSlim gate,
        ILogger logger,
        INetworkChangeMonitor? networkMonitor = null,
        ProxySupervisorOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
        _startEngine = startEngine ?? throw new ArgumentNullException(nameof(startEngine));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _networkMonitor = networkMonitor;
        _options = options ?? new ProxySupervisorOptions();
        _time = timeProvider ?? TimeProvider.System;

        if (_networkMonitor is not null)
        {
            _networkMonitor.AddressesChanged += OnAddressesChanged;
        }
    }

    /// <summary>Whether the operator wants the proxy running.</summary>
    public bool DesiredRunning => _desiredRunning;

    /// <summary>Engine start attempts that failed since the last success (for status and tests).</summary>
    public int ConsecutiveEngineFailures => _engineRetry.Failures;

    /// <summary>
    /// The supervision state as last published. Safe to read from any thread without the gate (the status request
    /// does): the fields above change only under the gate, and each change publishes a new immutable snapshot.
    /// </summary>
    public SupervisionState State => _published;

    private volatile SupervisionState _published = new(false, false, 0, null, null);
    // Message of the last failed engine start; cleared by a successful start. Mutated under the gate.
    private string? _lastEngineError;

    private void Publish()
    {
        var retry = _engineRetry;
        var pending = _desiredRunning && retry.Failures > 0 && !retry.GaveUp;
        DateTimeOffset? next = pending
            ? (retry.NextAttempt == DateTimeOffset.MinValue ? _time.GetUtcNow() : retry.NextAttempt)
            : null;
        _published = new SupervisionState(_desiredRunning, pending, retry.Failures, next, _lastEngineError);
    }

    /// <summary>
    /// Records what the operator wants. Caller holds the gate. Asking for "running" also clears any earlier give-up,
    /// so a manual start always gets a fresh set of retries.
    /// </summary>
    public void SetDesiredRunning(bool running)
    {
        _desiredRunning = running;
        if (running)
        {
            ResetBackoffCore();
        }

        Publish();
        Wake();
    }

    /// <summary>
    /// The configuration changed (caller holds the gate): the next pass retries at once, with the new settings, instead
    /// of waiting out a backoff that was computed for the old ones.
    /// </summary>
    public void NotifyConfigurationChanged()
    {
        ResetBackoffCore();
        Publish();
        Wake();
    }

    /// <summary>
    /// Starts the engine now on behalf of an operator command (caller holds the gate) and then makes sure discovery
    /// runs. A failure is rethrown so the command can report it, and is counted like any other failed attempt: when
    /// automatic recovery is on, the supervisor keeps trying in the background.
    /// </summary>
    public async Task StartNowAsync(CancellationToken cancellationToken = default)
    {
        await TryStartEngineAsync(rethrow: true, cancellationToken);
        await EnsureDiscoveryAsync(cancellationToken);
    }

    /// <summary>Runs one supervision pass under the gate.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await ReconcileCoreAsync(cancellationToken);
        }
        finally
        {
            Publish();
            _gate.Release();
        }
    }

    /// <summary>
    /// Supervises until <paramref name="cancellationToken"/> is cancelled. The first pass runs immediately; later
    /// passes run when woken (desired state, configuration or addresses changed), when a retry is due, or every
    /// <see cref="ProxySupervisorOptions.CheckInterval"/>.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A pass must never end supervision; the next one starts from fresh state.
                _logger.LogError(ex, "Proxy supervision pass failed.");
            }

            try
            {
                await _wake.WaitAsync(NextWait(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ReconcileCoreAsync(CancellationToken cancellationToken)
    {
        var addressesChanged = Interlocked.Exchange(ref _addressesChanged, 0) == 1;
        if (!_desiredRunning)
        {
            // Deliberately stopped (or never asked to run): leave the engine and discovery exactly as they are.
            return;
        }

        if (addressesChanged)
        {
            // A start that is waiting out its backoff is most likely waiting for exactly this (DHCP late after boot),
            // so the new address gets one attempt straight away instead of after the remaining delay.
            ExpediteRetry(ref _engineRetry);
            ExpediteRetry(ref _discoveryRetry);
        }

        await SuperviseEngineAsync(cancellationToken);

        // Discovery runs whenever the proxy should run, even while the engine is still being recovered. That is how the
        // service behaved before supervision existed: clients get an answer, with the engine state in its Status field.
        if (!_discoveryRetry.GaveUp && _time.GetUtcNow() >= _discoveryRetry.NextAttempt)
        {
            await EnsureDiscoveryAsync(cancellationToken);
        }
    }

    private async Task SuperviseEngineAsync(CancellationToken cancellationToken)
    {
        var state = _engine.GetStatus().State;
        if (state is ProxyState.Stopped or ProxyState.Faulted)
        {
            if (!_engineRetry.GaveUp && _time.GetUtcNow() >= _engineRetry.NextAttempt)
            {
                await TryStartEngineAsync(rethrow: false, cancellationToken);
            }
        }
        else if (state == ProxyState.Running)
        {
            // The address check also runs on the periodic pass, so an address change the OS did not report is caught
            // within one check interval. The engine only logs when its listeners really change.
            try
            {
                await _engine.RefreshListenersAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not bring the proxy listeners in line with the current network addresses.");
            }
        }

        // Starting or Stopping: another code path owns the engine right now; the next pass looks again.
    }

    private async Task<bool> TryStartEngineAsync(bool rethrow, CancellationToken cancellationToken)
    {
        ProxyConfiguration? configuration = null;
        try
        {
            // Reloaded on every attempt: an administrator may have fixed the configuration in the meantime.
            configuration = await _configManager.LoadAsync(cancellationToken);
            await _startEngine(configuration, cancellationToken);
            if (_engine.GetStatus().State != ProxyState.Running)
            {
                throw new InvalidOperationException("The proxy engine did not enter the Running state.");
            }

            if (_engineRetry.Failures > 0)
            {
                _logger.LogInformation("Proxy engine started after {FailedAttempts} failed attempt(s).", _engineRetry.Failures);
            }

            _engineRetry = default;
            _lastEngineError = null;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastEngineError = ex.Message;
            RecordFailure(ref _engineRetry, configuration, ex, "Proxy engine start");
            if (rethrow)
            {
                throw;
            }

            return false;
        }
        finally
        {
            Publish();
        }
    }

    /// <summary>
    /// Discovery is optional (clients that know the address keep working), so its failures are only logged and
    /// retried on the same backoff rules as the engine.
    /// </summary>
    private async Task EnsureDiscoveryAsync(CancellationToken cancellationToken)
    {
        if (_discovery.GetStatus().IsRunning)
        {
            return;
        }

        ProxyConfiguration? configuration = null;
        try
        {
            if (_discovery.IsRunning)
            {
                // The service thinks it runs but its transport is down: StartAsync alone would be a no-op.
                await _discovery.StopAsync(cancellationToken);
            }

            await _discovery.StartAsync(cancellationToken);
            if (_discoveryRetry.Failures > 0)
            {
                _logger.LogInformation("Discovery service started after {FailedAttempts} failed attempt(s).", _discoveryRetry.Failures);
            }

            _discoveryRetry = default;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            try
            {
                configuration = await _configManager.LoadAsync(cancellationToken);
            }
            catch (Exception loadException) when (loadException is not OperationCanceledException)
            {
                // Use the defaults below.
            }

            RecordFailure(ref _discoveryRetry, configuration, ex, "Discovery service start");
        }
    }

    /// <summary>
    /// Counts a failed attempt and schedules the next one. Only the first failure carries the stack trace; repeats are a
    /// one-line warning, and the backoff cap bounds how often that line appears.
    /// </summary>
    private void RecordFailure(ref RetryState retry, ProxyConfiguration? configuration, Exception ex, string what)
    {
        retry.Failures++;
        var service = configuration?.Service ?? new ServiceSettings();

        if (!service.AutoRestartOnFailure)
        {
            retry.GaveUp = true;
            _logger.LogError(ex,
                "{What} failed (attempt {Attempt}). Automatic recovery is disabled (Service.AutoRestartOnFailure), so it is not retried; " +
                "the Windows Service remains available for local administration.", what, retry.Failures);
            return;
        }

        var delay = BackoffDelay(service.RestartDelaySeconds, retry.Failures);
        retry.NextAttempt = _time.GetUtcNow() + delay;
        if (retry.Failures == 1)
        {
            _logger.LogError(ex, "{What} failed. Retrying in {DelaySeconds:0.#} s, and keeps retrying while the proxy should run.",
                what, delay.TotalSeconds);
        }
        else
        {
            _logger.LogWarning("{What} attempt {Attempt} failed: {Reason} Retrying in {DelaySeconds:0.#} s.",
                what, retry.Failures, ex.Message, delay.TotalSeconds);
        }
    }

    /// <summary>base, 2×base, 4×base … capped at <see cref="ProxySupervisorOptions.MaxDelayUnits"/>.</summary>
    public TimeSpan BackoffDelay(int restartDelaySeconds, int failures)
    {
        var cap = Math.Max(1, _options.MaxDelayUnits);
        var baseUnits = Math.Clamp(restartDelaySeconds, 1, cap);
        var exponent = Math.Clamp(failures - 1, 0, 30);
        var units = Math.Min((long)baseUnits << exponent, cap);
        return _options.DelayUnit * units;
    }

    private TimeSpan NextWait()
    {
        var wait = _options.CheckInterval;
        var now = _time.GetUtcNow();
        foreach (var retry in new[] { _engineRetry, _discoveryRetry })
        {
            if (retry.Failures > 0 && !retry.GaveUp)
            {
                var due = retry.NextAttempt - now;
                if (due < wait)
                {
                    wait = due;
                }
            }
        }

        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private void ResetBackoffCore()
    {
        _engineRetry = default;
        _discoveryRetry = default;
    }

    private static void ExpediteRetry(ref RetryState retry)
    {
        if (retry.Failures > 0 && !retry.GaveUp)
        {
            retry.NextAttempt = DateTimeOffset.MinValue;
        }
    }

    // Raised on a thread-pool thread: only set a flag and wake the loop; the pass itself runs under the gate.
    private void OnAddressesChanged(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _addressesChanged, 1);
        Wake();
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; one pending wake-up is enough.
        }
        catch (ObjectDisposedException)
        {
            // A late network notification after shutdown.
        }
    }

    public void Dispose()
    {
        if (_networkMonitor is not null)
        {
            _networkMonitor.AddressesChanged -= OnAddressesChanged;
        }

        _wake.Dispose();
    }
}
