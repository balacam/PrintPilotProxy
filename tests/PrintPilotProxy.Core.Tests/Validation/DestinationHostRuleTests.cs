using FluentAssertions;
using PrintPilotProxy.Core.Validation;
using Xunit;

namespace PrintPilotProxy.Core.Tests.Validation;

/// <summary>PX-05: entries of Security.AllowedDestinationHosts and how a requested host is matched against them.</summary>
public class DestinationHostRuleTests
{
    private static bool Allowed(string entry, string requestedHost)
    {
        DestinationHostRule.TryCreate(entry, out var rule, out var error).Should().BeTrue(error);
        var (host, address) = DestinationHostRule.NormalizeRequestedHost(requestedHost);
        return rule!.Matches(host, address);
    }

    [Theory]
    [InlineData("smtp.office365.com", "smtp.office365.com", true)]
    [InlineData("smtp.office365.com", "SMTP.Office365.COM", true)]
    [InlineData("SMTP.office365.com", "smtp.office365.com", true)]
    [InlineData("smtp.office365.com", "smtp.office365.com.", true)]   // trailing dot of a fully qualified name
    [InlineData("smtp.office365.com.", "smtp.office365.com", true)]
    [InlineData("smtp.office365.com", "evil-smtp.office365.com", false)]
    [InlineData("smtp.office365.com", "smtp.office365.com.evil.example", false)]
    [InlineData("smtp.office365.com", "office365.com", false)]
    [InlineData("localhost", "localhost", true)]
    public void ExactName(string entry, string requested, bool expected)
        => Allowed(entry, requested).Should().Be(expected);

    [Theory]
    [InlineData("*.example.com", "mail.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", "MAIL.EXAMPLE.COM", true)]
    [InlineData("*.example.com", "example.com", false)]       // subdomains only, not the apex
    [InlineData("*.example.com", "badexample.com", false)]    // not a suffix match on the label
    [InlineData("*.example.com", "example.com.evil.test", false)]
    public void Wildcard(string entry, string requested, bool expected)
        => Allowed(entry, requested).Should().Be(expected);

    [Theory]
    [InlineData("203.0.113.10", "203.0.113.10", true)]
    [InlineData("203.0.113.10", "203.0.113.11", false)]
    [InlineData("203.0.113.0/24", "203.0.113.200", true)]
    [InlineData("203.0.113.0/24", "203.0.114.1", false)]
    [InlineData("2001:db8::/32", "[2001:db8::25]", true)]     // CONNECT [v6]:port, as the URI reports it
    [InlineData("2001:db8::25", "[2001:db8::25]", true)]
    [InlineData("[2001:db8::25]", "2001:db8::25", true)]
    [InlineData("203.0.113.10", "::ffff:203.0.113.10", true)] // IPv4-mapped literal, same rule as the client ACL
    public void IpAndCidr_MatchLiteralIpRequests(string entry, string requested, bool expected)
        => Allowed(entry, requested).Should().Be(expected);

    [Theory]
    [InlineData("203.0.113.10", "mail.example.com")]
    [InlineData("0.0.0.0/0", "mail.example.com")]  // even "everything": a name is never resolved to be compared
    [InlineData("mail.example.com", "203.0.113.10")]
    [InlineData("*.example.com", "203.0.113.10")]
    public void NamesAndAddresses_NeverMatchEachOther(string entry, string requested)
        => Allowed(entry, requested).Should().BeFalse();

    [Fact]
    public void InternationalisedName_IsComparedInPunycode()
    {
        // System.Uri.IdnHost gives the punycode form for the requested host; the entry is brought to the same form.
        Allowed("bücher.example", "xn--bcher-kva.example").Should().BeTrue();
        Allowed("*.bücher.example", "mail.xn--bcher-kva.example").Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("*example.com")]
    [InlineData("mail.*.example.com")]
    [InlineData("*.*.example.com")]
    [InlineData("exa mple.com")]
    [InlineData("http://example.com")]
    [InlineData("example.com:443")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/abc")]
    [InlineData("-leading-hyphen.example.com")]
    public void TryCreate_RejectsInvalidEntries(string? entry)
    {
        DestinationHostRule.TryCreate(entry, out var rule, out var error).Should().BeFalse();
        rule.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }
}
