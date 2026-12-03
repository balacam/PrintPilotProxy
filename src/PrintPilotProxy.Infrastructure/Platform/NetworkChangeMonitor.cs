using System;
using System.Net.NetworkInformation;
using System.Threading;
using PrintPilotProxy.Core.Interfaces;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>
/// <see cref="INetworkChangeMonitor"/> on top of <see cref="NetworkChange"/>. One DHCP renewal or adapter replug
/// produces a burst of notifications while addresses are added, become preferred and are removed, so they are
/// collapsed into a single event once the burst has been quiet for the debounce interval.
/// </summary>
public sealed class NetworkChangeMonitor : INetworkChangeMonitor
{
    /// <summary>Long enough for a renewal burst to settle, short enough that clients barely notice the gap.</summary>
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _debounce;
    private readonly Timer _timer;
    private int _disposed;

    public event EventHandler? AddressesChanged;

    public NetworkChangeMonitor() : this(DefaultDebounce)
    {
    }

    internal NetworkChangeMonitor(TimeSpan debounce)
    {
        _debounce = debounce;
        _timer = new Timer(_ => Raise(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Schedule();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Schedule();

    /// <summary>Every notification pushes the deadline out again, so the event fires once per burst.</summary>
    private void Schedule()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        try
        {
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check and the call.
        }
    }

    private void Raise()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        try
        {
            AddressesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // A subscriber's failure must not escape onto the timer thread and end the process.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _timer.Dispose();
    }
}
