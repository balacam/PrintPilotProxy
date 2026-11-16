using System.Net;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Core.Validation;

/// <summary>
/// Turns the listener settings into the addresses the proxy binds. The engine (when it binds and rebinds) and the
/// service (when it checks that the port is free before a start) both use this, so the check always covers exactly
/// the addresses that will be bound.
/// </summary>
public sealed class ListenerAddressResolver
{
    private readonly INetworkInterfaceDiscovery _discovery;

    public ListenerAddressResolver(INetworkInterfaceDiscovery discovery)
    {
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
    }

    /// <summary>
    /// Resolves the addresses for <paramref name="listener"/>. Throws <see cref="InvalidOperationException"/> when the
    /// settings cannot be bound (invalid or foreign address, missing adapter name). When <paramref name="requireAddress"/>
    /// is true, an <see cref="ListenerMode.Auto"/> or <see cref="ListenerMode.SpecificAdapter"/> listener that has no
    /// usable address throws as well; a rebind after an address change passes false and gets an empty list instead.
    /// </summary>
    public async Task<List<IPAddress>> ResolveAsync(ListenerSettings listener, bool requireAddress = true)
    {
        ArgumentNullException.ThrowIfNull(listener);
        switch (listener.Mode)
        {
            case ListenerMode.Auto:
            {
                var addresses = (await _discovery.GetUsablePrivateIpAddressesAsync())?.Distinct().ToList() ?? new List<IPAddress>();
                if (addresses.Count == 0 && requireAddress)
                {
                    throw new InvalidOperationException("Automatic listener mode could not find a usable local network address.");
                }

                return addresses;
            }

            case ListenerMode.SpecificAddress:
            {
                if (!IPAddress.TryParse(listener.ListenAddress, out var address))
                {
                    throw new InvalidOperationException("The configured listener address is not a valid IP address.");
                }

                if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                {
                    throw new InvalidOperationException("Use AllInterfaces mode to bind to every address.");
                }

                var interfaces = await _discovery.GetInterfacesAsync();
                var isAssigned = IPAddress.IsLoopback(address) || ParseAddresses(interfaces.SelectMany(i => i.Addresses))
                    .Any(local => local.Equals(address));
                if (!isAssigned)
                {
                    throw new InvalidOperationException("The configured listener address is not assigned to this computer.");
                }

                return new List<IPAddress> { address };
            }

            case ListenerMode.SpecificAdapter:
            {
                if (string.IsNullOrWhiteSpace(listener.AdapterName))
                {
                    throw new InvalidOperationException("A network adapter must be selected for SpecificAdapter mode.");
                }

                // Every usable address on the adapter is bound, as in Auto mode. Binding only the first one could
                // leave the proxy on an IPv6 address alone, because Windows often lists IPv6 first, and IPv4 clients
                // would then be unable to connect.
                var adapter = (await _discovery.GetInterfacesAsync())
                    .FirstOrDefault(i => string.Equals(i.Name, listener.AdapterName, StringComparison.OrdinalIgnoreCase));
                var addresses = ParseAddresses(adapter?.Addresses ?? new List<string>()).Distinct().ToList();
                if (addresses.Count == 0 && requireAddress)
                {
                    throw new InvalidOperationException("The selected network adapter has no usable assigned IP address.");
                }

                return addresses;
            }

            case ListenerMode.AllInterfaces:
                return new List<IPAddress> { IPAddress.Any };

            default:
                throw new InvalidOperationException("Unsupported listener mode.");
        }
    }

    private static IEnumerable<IPAddress> ParseAddresses(IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            if (IPAddress.TryParse(value, out var address))
            {
                yield return address;
            }
        }
    }
}
