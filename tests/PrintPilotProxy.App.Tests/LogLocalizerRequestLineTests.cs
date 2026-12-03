using System.Globalization;
using FluentAssertions;
using PrintPilotProxy.App.Localization;
using Xunit;

namespace PrintPilotProxy.App.Tests;

/// <summary>The Logs page translates the one-line request outcomes the service now writes, reason included.</summary>
public class LogLocalizerRequestLineTests
{
    private static readonly CultureInfo Turkish = new("tr-TR");
    private static readonly CultureInfo German = new("de-DE");

    [Fact]
    public void DeniedLine_IsTranslated_WithItsReason()
    {
        var line = LogLocalizer.Localize("Proxy request denied: 10.9.9.9 CONNECT smtp.example.com:587 - 403: Access denied by ACL", Turkish);

        line.Should().Be("Proxy isteği reddedildi: 10.9.9.9 CONNECT smtp.example.com:587 - 403: Erişim listesi (ACL) tarafından engellendi.");
    }

    [Fact]
    public void DeniedByHost_IsTranslated()
    {
        LogLocalizer.Localize("Proxy request denied: 10.9.9.9 CONNECT intranet:443 - 403: Destination host intranet is not allowed", German)
            .Should().Be("Proxy-Anforderung abgelehnt: 10.9.9.9 CONNECT intranet:443 - 403: Zielhost intranet ist nicht erlaubt.");
    }

    [Fact]
    public void FailedLine_KeepsAnUnknownReasonAsIs()
    {
        LogLocalizer.Localize("Proxy request failed: 192.168.1.10 CONNECT smtp.example.com:587 - 502: Tunnel failed with status: 502", German)
            .Should().Be("Proxy-Anforderung fehlgeschlagen: 192.168.1.10 CONNECT smtp.example.com:587 - 502: Tunnel failed with status: 502");
    }

    [Fact]
    public void ForwardedLine_StillTranslates()
    {
        LogLocalizer.Localize("Proxy request: 192.168.1.10 CONNECT smtp.example.com:587 - 200", Turkish)
            .Should().Be("Proxy isteği: 192.168.1.10 CONNECT smtp.example.com:587 - 200");
    }

    [Fact]
    public void English_IsUnchanged()
    {
        const string line = "Proxy request denied: 10.9.9.9 CONNECT smtp.example.com:587 - 403: Access denied by ACL";
        LogLocalizer.Localize(line, new CultureInfo("en-US")).Should().Be(line);
    }
}
