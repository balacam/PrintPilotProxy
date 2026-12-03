using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;
using PrintPilotProxy.Infrastructure.Platform;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Platform;

/// <summary>A fact that only runs on Linux or macOS; on Windows it is reported as skipped.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Needs Linux or macOS (Unix file modes, peer credentials).";
        }
    }
}

public class UnixPathProviderTests
{
    [Fact]
    public void LinuxLayout_UsesEtcVarLibAndVarLog()
    {
        var paths = new UnixPathProvider(UnixPathProvider.Layout.Linux);
        paths.ConfigurationFilePath.Should().Be("/etc/printpilotproxy/config.json");
        paths.DataDirectory.Should().Be("/var/lib/printpilotproxy");
        paths.BackupDirectory.Should().Be("/var/lib/printpilotproxy/backups");
        paths.LogDirectory.Should().Be("/var/log/printpilotproxy");
        ((IPlatformPathProvider)paths).EngineDirectory.Should().Be("/var/lib/printpilotproxy", "engine files are state, not configuration");
        paths.SecretKeyFilePath.Should().Be("/var/lib/printpilotproxy/secret.key");
    }

    [Fact]
    public void MacLayout_UsesLibraryFolders()
    {
        var paths = new UnixPathProvider(UnixPathProvider.Layout.MacOS);
        paths.ConfigurationFilePath.Should().Be("/Library/Application Support/PrintPilotProxy/config.json");
        paths.LogDirectory.Should().Be("/Library/Logs/PrintPilotProxy");
        paths.BackupDirectory.Should().StartWith("/Library/Application Support/PrintPilotProxy");
    }

    [Fact]
    public void RootOverride_PutsEverythingUnderTheRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ppx-root");
        var paths = UnixPathProvider.Create(root, isMacOS: false);
        paths.LayoutKind.Should().Be(UnixPathProvider.Layout.SingleRoot);
        paths.ConfigurationFilePath.Should().Be(Path.Combine(root, "config.json"));
        paths.DataDirectory.Should().Be(Path.Combine(root, "data"));
        paths.BackupDirectory.Should().Be(Path.Combine(root, "backups"));
        paths.LogDirectory.Should().Be(Path.Combine(root, "logs"));
        UnixPathProvider.Create(" ", isMacOS: true).LayoutKind.Should().Be(UnixPathProvider.Layout.MacOS);
    }

    [Fact]
    public void WindowsProvider_KeepsEngineFilesNextToConfiguration()
    {
        // Upgrades must find rootCert.pfx where every earlier release put it.
        IPlatformPathProvider paths = new WindowsPathProvider(@"C:\Temp\ppx-test-never-created");
        paths.EngineDirectory.Should().Be(paths.ConfigurationDirectory);
    }

    [Fact]
    public void EnsureDirectoriesExist_CreatesTheTreeUnderARoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Infrastructure.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new UnixPathProvider(UnixPathProvider.Layout.SingleRoot, root);
            paths.EnsureDirectoriesExist();
            Directory.Exists(paths.DataDirectory).Should().BeTrue();
            Directory.Exists(paths.BackupDirectory).Should().BeTrue();
            Directory.Exists(paths.LogDirectory).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [UnixFact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void EnsureDirectoriesExist_UsesOwnerAndGroupModes()
    {
        var root = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Infrastructure.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new UnixPathProvider(UnixPathProvider.Layout.SingleRoot, root);
            Directory.CreateDirectory(root);
            File.WriteAllText(paths.ConfigurationFilePath, "{}");
            paths.EnsureDirectoriesExist();
            File.GetUnixFileMode(paths.BackupDirectory).Should().Be(UnixFilePermissions.PrivateFolderMode);
            File.GetUnixFileMode(paths.ConfigurationFilePath).Should().Be(UnixFilePermissions.PrivateFileMode);
            (File.GetUnixFileMode(paths.LogDirectory) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)).Should().Be(UnixFileMode.None);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [UnixFact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void PrivateFileAcl_SetsMode0600OnUnix()
    {
        var file = Path.GetTempFileName();
        try
        {
            PrivateFileAcl.Apply(file).Should().BeTrue();
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("/tmp/x.sock", null, false, "/tmp/x.sock")]
    [InlineData(null, "/srv/ppx", false, "/srv/ppx/run/management.sock")]
    [InlineData(null, null, false, "/run/printpilotproxy/management.sock")]
    [InlineData(null, null, true, "/Library/Application Support/PrintPilotProxy/run/management.sock")]
    public void SocketPath_FollowsOverridesThenPlatformDefault(string? socket, string? root, bool mac, string expected)
        => LocalIpcEndpoint.ResolveUnixSocketPath(socket, root, mac).Replace('\\', '/').Should().Be(expected);
}

public class UnmanagedFirewallManagerTests
{
    [Fact]
    public async Task ReportsNotManaged_AndNeverClaimsARule()
    {
        var firewall = new UnmanagedFirewallManager();
        firewall.HasPermission.Should().BeFalse("the service then skips firewall synchronisation");
        (await firewall.CreateRuleAsync(new FirewallRule { Name = "x" })).Should().BeFalse();
        (await firewall.RemoveRuleAsync("x")).Should().BeFalse();

        var status = await firewall.GetStatusAsync(FirewallRuleNames.ManagedRule);
        status.Managed.Should().BeFalse();
        status.RuleExists.Should().BeFalse();
        status.ErrorMessage.Should().Contain("docs/LINUX.md").And.Contain("37421");
        ((IUnmanagedFirewall)firewall).NotManagedReason.Should().Be(status.ErrorMessage);
    }
}

public class ServiceManagerParsingTests
{
    [Fact]
    public void Systemd_ActiveEnabledUnit_IsRunningAndAutomatic()
    {
        var info = SystemdServiceManager.ParseShowOutput("LoadState=loaded\nActiveState=active\nSubState=running\nUnitFileState=enabled\n");
        info.Status.Should().Be(ServiceStatus.Running);
        info.StartupType.Should().Be(ServiceStartupType.Automatic);
    }

    [Fact]
    public void Systemd_MissingUnit_IsNotInstalled()
        => SystemdServiceManager.ParseShowOutput("LoadState=not-found\nActiveState=inactive\nSubState=dead\nUnitFileState=\n")
            .Status.Should().Be(ServiceStatus.NotInstalled);

    [Fact]
    public void Systemd_FailedUnit_IsStoppedWithAHint()
    {
        var info = SystemdServiceManager.ParseShowOutput("LoadState=loaded\nActiveState=failed\nUnitFileState=disabled");
        info.Status.Should().Be(ServiceStatus.Stopped);
        info.StartupType.Should().Be(ServiceStartupType.Manual);
        info.ErrorMessage.Should().Contain("journalctl");
    }

    [Fact]
    public void Systemd_Activating_IsStarting()
        => SystemdServiceManager.ParseShowOutput("LoadState=loaded\nActiveState=activating\nUnitFileState=enabled").Status.Should().Be(ServiceStatus.Starting);

    [Fact]
    public void Launchd_RunningJob()
        => LaunchdServiceManager.ParsePrintOutput(0, "system/com.printpilotproxy.service = {\n\tactive count = 1\n\tstate = running\n}", true)
            .Status.Should().Be(ServiceStatus.Running);

    [Fact]
    public void Launchd_NotLoaded_DependsOnThePlist()
    {
        LaunchdServiceManager.ParsePrintOutput(113, "", plistInstalled: false).Status.Should().Be(ServiceStatus.NotInstalled);
        LaunchdServiceManager.ParsePrintOutput(113, "", plistInstalled: true).Status.Should().Be(ServiceStatus.Stopped);
    }
}
