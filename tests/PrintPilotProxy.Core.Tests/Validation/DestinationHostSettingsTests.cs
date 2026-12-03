using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Security;
using PrintPilotProxy.Core.Validation;
using Xunit;

namespace PrintPilotProxy.Core.Tests.Validation;

/// <summary>PX-05: validation, audit and restart policy for the optional destination host allow list.</summary>
public class DestinationHostSettingsTests
{
    [Fact]
    public void Defaults_AreOffWithAnEmptyList()
    {
        var security = new SecuritySettings();
        security.DestinationHostRestrictionsEnabled.Should().BeFalse();
        security.AllowedDestinationHosts.Should().BeEmpty();
        ConfigurationValidator.Validate(new ProxyConfiguration()).Should().BeEmpty();
    }

    [Fact]
    public void Validate_EnabledWithoutHosts_IsAnError()
    {
        var config = new ProxyConfiguration();
        config.Security.DestinationHostRestrictionsEnabled = true;

        ConfigurationValidator.Validate(config).Should().Contain(e => e.Contains("no hosts are configured"));
    }

    [Fact]
    public void Validate_ValidEntries_Pass()
    {
        var config = new ProxyConfiguration();
        config.Security.DestinationHostRestrictionsEnabled = true;
        config.Security.AllowedDestinationHosts = new List<string>
        {
            "smtp.office365.com", "*.sendgrid.net", "203.0.113.10", "198.51.100.0/24", "2001:db8::/32"
        };

        ConfigurationValidator.Validate(config).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // checked while off too, so a list prepared in advance cannot hide a dead entry
    public void Validate_InvalidEntry_IsAnError(bool enabled)
    {
        var config = new ProxyConfiguration();
        config.Security.DestinationHostRestrictionsEnabled = enabled;
        config.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com", "*bad*" };

        ConfigurationValidator.Validate(config).Should().ContainSingle(e => e.Contains("'*bad*'"));
    }

    [Fact]
    public void Validate_NullList_IsTreatedAsEmpty()
    {
        var config = new ProxyConfiguration();
        config.Security.AllowedDestinationHosts = null!;

        ConfigurationValidator.Validate(config).Should().BeEmpty();
    }

    [Fact]
    public void Audit_RestrictionOff_IsAnInfoHint()
    {
        var check = new SecurityAuditor().Audit(new ProxyConfiguration()).Checks.Single(c => c.Id == "SEC008");

        check.Level.Should().Be(SecurityLevel.Info);
        check.Message.Should().Be("Sec.Check.Sec008.MsgOff");
        check.Remediation.Should().Be("Sec.Check.Sec008.FixOff");
    }

    [Fact]
    public void Audit_RestrictionOn_IsSecureWithTheEntryCount()
    {
        var config = new ProxyConfiguration();
        config.Security.DestinationHostRestrictionsEnabled = true;
        config.Security.AllowedDestinationHosts = new List<string> { "a.example.com", "b.example.com" };

        var check = new SecurityAuditor().Audit(config).Checks.Single(c => c.Id == "SEC008");

        check.Level.Should().Be(SecurityLevel.Secure);
        check.Passed.Should().BeTrue();
        check.Message.Should().Be("Sec.Check.Sec008.MsgPass");
        check.MessageArgs.Should().Equal("2");
    }

    [Fact]
    public void Audit_RestrictionOff_DoesNotRaiseTheOverallLevel()
    {
        // A locked-down configuration must not turn "Warning" because an optional feature is off.
        var config = new ProxyConfiguration();
        config.ClientAccess.Mode = ClientAccessMode.AllowList;
        config.Security.DestinationPortRestrictionsEnabled = true;
        config.ClientAccess.AllowedClients.Add(new AllowedClient { Name = "PC", IpOrCidr = "192.168.1.10", Enabled = true });

        var audit = new SecurityAuditor().Audit(config);

        audit.OverallLevel.Should().Be(SecurityLevel.Secure);
    }

    [Fact]
    public void ChangingTheHostRestriction_DoesNotRequireAProxyRestart()
    {
        // The engine reads it from the access control list on every request, and the list is refreshed on apply.
        var after = new ProxyConfiguration();
        after.Security.DestinationHostRestrictionsEnabled = true;
        after.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com" };

        ConfigurationRestartPolicy.RequiresProxyRestart(new ProxyConfiguration(), after).Should().BeFalse();
    }
}
