using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Configuration;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Configuration;

/// <summary>
/// PX-03: a configuration file that lost its access control must not open the proxy, and an unreadable file is
/// reported as such (task: a corrupt config.json must be repairable).
/// </summary>
public sealed class FailClosedLoadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"failclosed_{Guid.NewGuid():N}");
    private readonly string _configPath;
    private readonly string _backups;
    private readonly CapturingLogger _log = new();
    private readonly JsonConfigurationManager _manager;

    public FailClosedLoadingTests()
    {
        _configPath = Path.Combine(_root, "config.json");
        _backups = Path.Combine(_root, "backups");
        Directory.CreateDirectory(_backups);
        var paths = new Mock<IPlatformPathProvider>();
        paths.Setup(p => p.ConfigurationFilePath).Returns(_configPath);
        paths.Setup(p => p.BackupDirectory).Returns(_backups);
        _manager = new JsonConfigurationManager(paths.Object, _log);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<ProxyConfiguration> LoadAsync(string json)
    {
        await File.WriteAllTextAsync(_configPath, json);
        return await _manager.LoadAsync();
    }

    [Fact]
    public async Task MissingClientAccessSection_LoadsAsAllowList_WithAWarning_AndLeavesTheFileAlone()
    {
        const string json = "{\"schemaVersion\":2,\"listener\":{\"mode\":0,\"port\":3128}}";

        var config = await LoadAsync(json);

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        config.ClientAccess.AllowedClients.Should().BeEmpty();
        _log.Warnings.Should().ContainSingle(w => w.Contains("has no clientAccess section") && w.Contains("AllowList"));
        (await File.ReadAllTextAsync(_configPath)).Should().Be(json, "the fail-closed default is not written back");
    }

    [Fact]
    public async Task NullClientAccessSection_LoadsAsAllowList()
    {
        var config = await LoadAsync("{\"schemaVersion\":2,\"clientAccess\":null}");

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
    }

    [Fact]
    public async Task ClientAccessWithoutMode_LoadsAsAllowList_KeepingItsClients()
    {
        var config = await LoadAsync(
            "{\"schemaVersion\":2,\"clientAccess\":{\"allowedClients\":[{\"name\":\"PC\",\"ipOrCidr\":\"192.168.1.10\",\"enabled\":true}]}}");

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        config.ClientAccess.AllowedClients.Should().ContainSingle(c => c.IpOrCidr == "192.168.1.10");
        _log.Warnings.Should().ContainSingle(w => w.Contains("without a mode") && w.Contains("1 allowed client"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"allowAll\"")]
    [InlineData("\"AllowAll\"")]
    public async Task ExplicitAllowAll_IsKept(string mode)
    {
        var config = await LoadAsync($"{{\"schemaVersion\":2,\"clientAccess\":{{\"mode\":{mode}}}}}");

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowAll);
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"allowList\"")]
    public async Task ExplicitAllowList_IsKept(string mode)
    {
        var config = await LoadAsync($"{{\"schemaVersion\":2,\"clientAccess\":{{\"mode\":{mode}}}}}");

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingSecuritySection_KeepsPortRestrictionsWithTheDefaultPorts()
    {
        var config = await LoadAsync("{\"schemaVersion\":2,\"clientAccess\":{\"mode\":1}}");

        config.Security.DestinationPortRestrictionsEnabled.Should().BeTrue();
        config.Security.AllowedDestinationPorts.Should().Equal(80, 443, 587, 465);
        config.Security.DestinationHostRestrictionsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task SecuritySectionWithoutTheSwitch_KeepsPortRestrictionsOn()
    {
        var config = await LoadAsync("{\"schemaVersion\":2,\"clientAccess\":{\"mode\":1},\"security\":{\"requireAuthentication\":false}}");

        config.Security.DestinationPortRestrictionsEnabled.Should().BeTrue();
        config.Security.AllowedDestinationPorts.Should().Equal(80, 443, 587, 465);
    }

    [Fact]
    public async Task RepeatedLoads_WarnOnce()
    {
        await File.WriteAllTextAsync(_configPath, "{\"schemaVersion\":2}");

        for (var i = 0; i < 5; i++)
        {
            await _manager.LoadAsync();
        }

        _log.Warnings.Should().HaveCount(1, "the management app reloads the file every few seconds");
    }

    [Fact]
    public async Task A102File_LoadsTheSameAsBefore()
    {
        // The shape 1.0.2 writes: every section present, enums as numbers.
        var written = new ProxyConfiguration();
        written.ClientAccess.Mode = ClientAccessMode.AllowList;
        written.ClientAccess.AllowedClients.Add(new AllowedClient { Name = "PC", IpOrCidr = "192.168.1.10" });
        await _manager.SaveAsync(written);
        var json = await File.ReadAllTextAsync(_configPath);
        json.Should().Contain("\"clientAccess\"");

        var config = await _manager.LoadAsync();

        config.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        config.ClientAccess.AllowedClients.Should().ContainSingle();
        config.Security.DestinationHostRestrictionsEnabled.Should().BeFalse();
        config.Security.AllowedDestinationHosts.Should().BeEmpty();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task DestinationHostFields_RoundTripThroughTheFile()
    {
        var written = new ProxyConfiguration();
        written.ClientAccess.Mode = ClientAccessMode.AllowList;
        written.Security.DestinationHostRestrictionsEnabled = true;
        written.Security.AllowedDestinationHosts = new List<string> { "smtp.office365.com", "*.sendgrid.net" };
        await _manager.SaveAsync(written);

        (await File.ReadAllTextAsync(_configPath)).Should().Contain("\"destinationHostRestrictionsEnabled\": true")
            .And.Contain("\"allowedDestinationHosts\"");
        var config = await _manager.LoadAsync();

        config.Security.DestinationHostRestrictionsEnabled.Should().BeTrue();
        config.Security.AllowedDestinationHosts.Should().Equal("smtp.office365.com", "*.sendgrid.net");
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{\"schemaVersion\":2,\"clientAccess\":{\"mode\":null}}")]
    [InlineData("{\"schemaVersion\":2,\"listener\":{\"port\":\"not a number\"}}")]
    [InlineData("{\"schemaVersion\":2,\"clientAccess\":\"allowAll\"}")]
    public async Task UnreadableFile_ThrowsConfigurationUnreadable_AndIsNotChanged(string content)
    {
        await File.WriteAllTextAsync(_configPath, content);

        var act = () => _manager.LoadAsync();

        var thrown = await act.Should().ThrowAsync<ConfigurationUnreadableException>();
        thrown.Which.FilePath.Should().Be(_configPath);
        (await File.ReadAllTextAsync(_configPath)).Should().Be(content);
    }

    [Fact]
    public async Task UnreadableFile_IsLoggedOncePerReason()
    {
        await File.WriteAllTextAsync(_configPath, "{ broken");

        for (var i = 0; i < 4; i++)
        {
            await FluentActions.Awaiting(() => _manager.LoadAsync()).Should().ThrowAsync<ConfigurationUnreadableException>();
        }

        _log.Errors.Should().HaveCount(1);
    }

    [Fact]
    public async Task UnreadableFile_CanBeBackedUpAndReplaced()
    {
        // What the service does when a valid configuration arrives over the management channel.
        const string corrupt = "{ \"schemaVersion\": 2, broken";
        await File.WriteAllTextAsync(_configPath, corrupt);

        var backup = await _manager.BackupAsync();
        var replacement = new ProxyConfiguration();
        replacement.ClientAccess.Mode = ClientAccessMode.AllowList;
        await _manager.SaveAsync(replacement);

        (await File.ReadAllTextAsync(backup)).Should().Be(corrupt, "the unreadable file is preserved byte for byte");
        (await _manager.LoadAsync()).ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
    }

    [Fact]
    public async Task RestoringABackupWithoutClientAccess_FailsClosedToo()
    {
        var backup = Path.Combine(_backups, "old.json");
        await File.WriteAllTextAsync(backup, "{\"schemaVersion\":2}");

        var restored = await _manager.RestoreAsync(backup);

        restored.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        (await _manager.LoadAsync()).ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
    }

    private sealed class CapturingLogger : ILogger<JsonConfigurationManager>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<string> Warnings => Messages(LogLevel.Warning);
        public IReadOnlyList<string> Errors => Messages(LogLevel.Error);

        private IReadOnlyList<string> Messages(LogLevel level)
        {
            lock (_entries) return _entries.Where(e => e.Level == level).Select(e => e.Message).ToList();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
