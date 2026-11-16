using System;
using System.Windows.Threading;

namespace PrintPilotProxy.App.Services;

/// <summary>
/// <see cref="IPollingTimer"/> on a WPF <see cref="DispatcherTimer"/>: ticks arrive on the UI thread that created it,
/// which is where the view models update their bound properties.
/// </summary>
public sealed class DispatcherPollingTimer : IPollingTimer
{
    private readonly DispatcherTimer _timer = new();

    public DispatcherPollingTimer()
    {
        _timer.Tick += OnTick;
    }

    public TimeSpan Interval
    {
        get => _timer.Interval;
        set => _timer.Interval = value;
    }

    public event EventHandler? Tick;

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
    }

    private void OnTick(object? sender, EventArgs e) => Tick?.Invoke(this, e);
}
