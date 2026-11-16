namespace PrintPilotProxy.Core.Interfaces;

/// <summary>
/// Reports that the machine's IP addresses may have changed (DHCP renewal, adapter plugged in or out, Wi-Fi joined).
/// The event carries no detail on purpose: listeners re-read the addresses they care about, so a platform
/// implementation only has to say "look again". Implementations debounce bursts of operating-system notifications
/// into one event.
/// </summary>
public interface INetworkChangeMonitor : IDisposable
{
    /// <summary>Raised on a background thread after address changes settle.</summary>
    event EventHandler? AddressesChanged;
}
