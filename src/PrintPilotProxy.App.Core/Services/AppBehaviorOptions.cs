namespace PrintPilotProxy.App.Services;

/// <summary>
/// Behaviour the desktop app adds on top of what the WPF app does. The WPF app registers nothing and so gets
/// <see cref="AsReleased"/>: it behaves exactly as released until the product owner decides otherwise (one line in its
/// service registration).
/// </summary>
public sealed class AppBehaviorOptions
{
    /// <summary>The released WPF behaviour: every addition off.</summary>
    public static AppBehaviorOptions AsReleased { get; } = new();

    /// <summary>Ask before applying a new listener port, which disconnects PrintPilot clients still set to the old one.</summary>
    public bool ConfirmListenerPortChange { get; init; }

    /// <summary>Retains the legacy Windows GUI's explicit restart after saving network settings.</summary>
    public bool RestartAfterNetworkApply { get; init; } = true;
}
