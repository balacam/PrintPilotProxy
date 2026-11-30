using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Platform;
using PrintPilotProxy.Infrastructure.Security;
using Xunit;

namespace PrintPilotProxy.Service.Tests;

/// <summary>The management commands added for the command-line tool: backups, restore, upstream proxy, firewall off Windows.</summary>
public class ManagementCommandTests
{
    [Fact]
    public async Task Status_ReportsDiscoveryAndPlatform()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        var status = await h.StatusAsync();
        status.DiscoveryPort.Should().Be(37421);
        status.DiscoveryRunning.Should().NotBeNull();
        status.Platform.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task BackupThenList_ShowsTheNewBackupByName()
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();

        var backup = await h.SendAsync(IpcMessageTypes.BackupConfiguration);
        backup.Type.Should().Be(IpcMessageTypes.Success);

        var list = await h.SendAsync(IpcMessageTypes.GetBackups);
        list.Type.Should().Be(IpcMessageTypes.BackupsResponse);
        var backups = JsonSerializer.Deserialize<ConfigurationBackupInfo[]>(list.Payload!, WorkerHarness.Json)!;
        backups.Should().ContainSingle();
        backup.Payload.Should().Contain(backups[0].Name);
        backups[0].Name.Should().NotContain(Path.DirectorySeparatorChar.ToString(), "clients see names, not service paths");
    }

    [Fact]
    public async Task Restore_AppliesTheBackupThroughTheNormalApplyPath()
    {
        await using var h = new WorkerHarness();
        var original = WorkerHarness.ValidConfiguration();
        await h.SaveConfigAsync(original);
        await h.StartAsync();
        await h.SendAsync(IpcMessageTypes.BackupConfiguration);
        var name = JsonSerializer.Deserialize<ConfigurationBackupInfo[]>((await h.SendAsync(IpcMessageTypes.GetBackups)).Payload!, WorkerHarness.Json)![0].Name;

        var changed = WorkerHarness.ValidConfiguration();
        changed.Security.AllowedDestinationPorts.Add(2525);
        (await h.SendAsync(IpcMessageTypes.UpdateConfiguration, changed)).Type.Should().Be(IpcMessageTypes.Success);

        var restore = await h.SendAsync(IpcMessageTypes.RestoreConfiguration, name);
        restore.Type.Should().Be(IpcMessageTypes.Success, restore.Payload);
        (await h.ConfigManager.LoadAsync()).Security.AllowedDestinationPorts.Should().NotContain(2525);
    }

    [Theory]
    [InlineData("../config.json")]
    [InlineData("/etc/passwd")]
    [InlineData("config.json")]
    [InlineData("")]
    public async Task Restore_RefusesAnythingButAListedBackupName(string payload)
    {
        await using var h = new WorkerHarness();
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        (await h.SendAsync(IpcMessageTypes.RestoreConfiguration, payload)).Type.Should().Be(IpcMessageTypes.Error);
    }

    [Fact]
    public async Task UpdateUpstreamProxy_ProtectsThePasswordInTheService_AndKeepsItLater()
    {
        var keyFolder = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Service.Tests", System.Guid.NewGuid().ToString("N"));
        var protector = new FileKeyDataProtector(Path.Combine(keyFolder, "secret.key"));
        try
        {
            await using var h = new WorkerHarness(protector, null);
            await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
            await h.StartAsync();

            var set = new UpstreamProxyUpdate { Host = "proxy.corp", Port = 8081, Username = "svc", Password = "s3cret", KeepPassword = false };
            (await h.SendAsync(IpcMessageTypes.UpdateUpstreamProxy, JsonSerializer.Serialize(set, WorkerHarness.Json))).Type.Should().Be(IpcMessageTypes.Success);
            var stored = (await h.ConfigManager.LoadAsync()).UpstreamProxy;
            stored.Mode.Should().Be(UpstreamProxyMode.Manual);
            stored.ProtectedPassword.Should().StartWith(FileKeyDataProtector.Prefix).And.NotContain("s3cret");
            protector.Unprotect(stored.ProtectedPassword!).Should().Be("s3cret");
            File.ReadAllText(h.Paths.ConfigurationFilePath).Should().NotContain("s3cret");

            var keep = new UpstreamProxyUpdate { Host = "proxy2.corp", Port = 8082, KeepPassword = true };
            (await h.SendAsync(IpcMessageTypes.UpdateUpstreamProxy, JsonSerializer.Serialize(keep, WorkerHarness.Json))).Type.Should().Be(IpcMessageTypes.Success);
            var kept = (await h.ConfigManager.LoadAsync()).UpstreamProxy;
            kept.Host.Should().Be("proxy2.corp");
            kept.ProtectedPassword.Should().Be(stored.ProtectedPassword);

            var clear = new UpstreamProxyUpdate { Mode = UpstreamProxyMode.Direct, KeepPassword = false };
            (await h.SendAsync(IpcMessageTypes.UpdateUpstreamProxy, JsonSerializer.Serialize(clear, WorkerHarness.Json))).Type.Should().Be(IpcMessageTypes.Success);
            var cleared = (await h.ConfigManager.LoadAsync()).UpstreamProxy;
            cleared.Mode.Should().Be(UpstreamProxyMode.Direct);
            cleared.ProtectedPassword.Should().BeNullOrEmpty();
        }
        finally
        {
            if (Directory.Exists(keyFolder)) Directory.Delete(keyFolder, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyWithUpstreamPassword_ProtectsThePasswordAndSavesInOneOperation()
    {
        const string password = "test-upstream-password";
        var protector = new Mock<IDataProtector>();
        protector.Setup(p => p.Protect(password)).Returns("encrypted-value");
        await using var h = new WorkerHarness(protector.Object, null);
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();

        var configuration = WorkerHarness.ValidConfiguration();
        configuration.Security.AllowedDestinationPorts.Add(2525);
        configuration.UpstreamProxy = new UpstreamProxySettings { Mode = UpstreamProxyMode.Manual, Host = "proxy.example" };
        var payload = JsonSerializer.Serialize(new { Configuration = configuration, UpstreamPassword = password }, WorkerHarness.Json);
        (await h.SendAsync(IpcMessageTypes.UpdateConfigurationWithUpstreamPassword, payload)).Type
            .Should().Be(IpcMessageTypes.Success);

        var stored = await h.ConfigManager.LoadAsync();
        stored.Security.AllowedDestinationPorts.Should().Contain(2525);
        stored.UpstreamProxy.ProtectedPassword.Should().Be("encrypted-value");
        File.ReadAllText(h.Paths.ConfigurationFilePath).Should().NotContain(password);
    }

    [Fact]
    public async Task ApplyWithUpstreamPassword_ProtectionFailureLeavesTheConfigurationUnchanged()
    {
        var protector = new Mock<IDataProtector>();
        protector.Setup(p => p.Protect(Moq.It.IsAny<string>())).Throws(new System.Security.Cryptography.CryptographicException());
        await using var h = new WorkerHarness(protector.Object, null);
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        var original = File.ReadAllText(h.Paths.ConfigurationFilePath);

        var configuration = WorkerHarness.ValidConfiguration();
        configuration.Security.AllowedDestinationPorts.Add(2525);
        configuration.UpstreamProxy = new UpstreamProxySettings { Mode = UpstreamProxyMode.Manual, Host = "proxy.example" };
        var payload = JsonSerializer.Serialize(new { Configuration = configuration, UpstreamPassword = "replacement" }, WorkerHarness.Json);
        var result = await h.SendAsync(IpcMessageTypes.UpdateConfigurationWithUpstreamPassword, payload);

        result.Type.Should().Be(IpcMessageTypes.Error);
        File.ReadAllText(h.Paths.ConfigurationFilePath).Should().Be(original);
    }

    [Fact]
    public async Task FirewallApplyAndRemove_SayNotManaged_AndChangeNothing()
    {
        await using var h = new WorkerHarness(null, new UnmanagedFirewallManager());
        await h.SaveConfigAsync(WorkerHarness.ValidConfiguration());
        await h.StartAsync();
        var before = File.ReadAllText(h.Paths.ConfigurationFilePath);

        var apply = await h.SendAsync(IpcMessageTypes.ApplyFirewallRule);
        apply.Type.Should().Be(IpcMessageTypes.Error);
        apply.Payload.Should().Contain("does not manage the firewall");
        (await h.SendAsync(IpcMessageTypes.RemoveFirewallRule)).Type.Should().Be(IpcMessageTypes.Error);
        File.ReadAllText(h.Paths.ConfigurationFilePath).Should().Be(before);

        var status = JsonSerializer.Deserialize<FirewallStatus>((await h.SendAsync(IpcMessageTypes.GetFirewallStatus)).Payload!, WorkerHarness.Json)!;
        status.Managed.Should().BeFalse();
    }
}
