using System.Collections.Generic;
using System.Net;
using System.Text.Json.Serialization;

namespace PrintPilotProxy.Core.Models;

public class DiscoveredNetworkInterface
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InterfaceType { get; set; } = string.Empty;
    public bool IsPrivate { get; set; }
    public bool IsOperational { get; set; }
    public List<string> Addresses { get; set; } = new();

    /// <summary>
    /// OS IPv6 interface index (zone/scope ID), when IPv6 is enabled on this adapter.
    /// Used by LAN discovery to match incoming link-local IPv6 requests to the receiving interface.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ipv6InterfaceIndex { get; set; }
}
