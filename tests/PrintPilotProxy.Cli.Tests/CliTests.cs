using System.Text.Json;
using FluentAssertions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Ipc;
using Xunit;

namespace PrintPilotProxy.Cli.Tests;

public class HelpTests
{
    public static IEnumerable<object[]> CommandNames => Commands.All.Select(c => new object[] { c.Name });

    [Fact]
    public async Task NoArguments_ShowsTopLevelHelp_WithEveryCommandAndTheExitCodes()
    {
        var run = await Cli.RunAsync(new FakeIpcClient());
        run.ExitCode.Should().Be(ExitCodes.Success);
        foreach (var command in Commands.All)
        {
            run.Out.Should().Contain($"  {command.Name} ").And.Contain(command.Summary);
        }

        run.Out.Should().Contain("Exit codes:");
        foreach (var (code, meaning) in ExitCodes.All)
        {
            run.Out.Should().Contain($"{code}  {meaning}");
        }
    }

    [Fact]
    public void EveryCommand_HasASummaryAndAnExample_AndUniqueNames()
    {
        Commands.All.Select(c => c.Name).Should().OnlyHaveUniqueItems();
        foreach (var command in Commands.All)
        {
            command.Summary.Should().NotBeNullOrWhiteSpace(command.Name);
            command.Examples.Should().NotBeEmpty(command.Name);
            foreach (var example in command.Examples.Where(e => !e.StartsWith("$ ")))
            {
                example.Should().StartWith(command.Name.Split(' ')[0], $"the example of '{command.Name}' should use it");
            }
        }
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public async Task HelpCommand_AndDashDashHelp_AndDashH_ShowTheSameCommandHelp(string name)
    {
        var help = await Cli.RunAsync(new FakeIpcClient(), new[] { "help" }.Concat(name.Split(' ')).ToArray());
        var dashdash = await Cli.RunAsync(new FakeIpcClient(), name.Split(' ').Append("--help").ToArray());
        var dashh = await Cli.RunAsync(new FakeIpcClient(), name.Split(' ').Append("-h").ToArray());

        help.ExitCode.Should().Be(0);
        help.Out.Should().StartWith($"printpilotproxy {name} - ").And.Contain("Usage: printpilotproxy " + name).And.Contain("Example");
        dashdash.Out.Should().Be(help.Out);
        dashh.Out.Should().Be(help.Out);
    }

    [Fact]
    public async Task CommandHelp_ListsOptions()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "help", "listener", "set");
        run.Out.Should().Contain("--mode <auto|address|adapter|all>").And.Contain("--yes");
    }

    [Fact]
    public async Task GroupHelp_ListsTheSubcommands()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "help", "clients");
        run.ExitCode.Should().Be(0);
        run.Out.Should().Contain("clients add").And.Contain("clients remove");
    }

    [Fact]
    public async Task HelpText_IsAscii_EnglishOnly()
    {
        var run = await Cli.RunAsync(new FakeIpcClient());
        run.Out.All(c => c < 128).Should().BeTrue("CLI output is English only and not localized");
    }
}

public class UsageErrorTests
{
    [Fact]
    public async Task UnknownCommand_SuggestsTheClosest_AndExitsWithUsage()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "stauts");
        run.ExitCode.Should().Be(ExitCodes.Usage);
        run.Error.Should().Contain("Unknown command 'stauts'").And.Contain("Did you mean: printpilotproxy status");
    }

    [Fact]
    public async Task GroupWithoutSubcommand_IsAUsageError()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "ports");
        run.ExitCode.Should().Be(ExitCodes.Usage);
        run.Error.Should().Contain("needs a subcommand").And.Contain("ports add");
    }

    [Fact]
    public async Task UnknownOption_ShowsTheUsage()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "clients", "add", "10.0.0.1", "--nmae", "x");
        run.ExitCode.Should().Be(ExitCodes.Usage);
        run.Error.Should().Contain("Unknown option '--nmae'").And.Contain("Usage: printpilotproxy clients add <ip-or-cidr>");
    }

    [Fact]
    public async Task MissingArgument_ShowsTheUsage()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "clients", "add");
        run.ExitCode.Should().Be(ExitCodes.Usage);
        run.Error.Should().Contain("takes 1 argument(s), got 0").And.Contain("Usage:");
    }

    [Fact]
    public async Task JsonOnACommandWithoutJson_IsAUsageError()
        => (await Cli.RunAsync(new FakeIpcClient(), "start", "--json")).ExitCode.Should().Be(ExitCodes.Usage);

    [Fact]
    public async Task InvalidAddress_IsAValidationFailure_AndNothingIsSent()
    {
        var client = new FakeIpcClient();
        var run = await Cli.RunAsync(client, "clients", "add", "999.1.1.1");
        run.ExitCode.Should().Be(ExitCodes.ValidationFailed);
        client.Mutations.Should().BeEmpty();
    }

    [Fact]
    public async Task OldValidateAlias_StillWorks()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, JsonSerializer.Serialize(FakeIpcClient.DefaultConfiguration(), CommandContext.WireJson));
            var run = await Cli.RunAsync(new FakeIpcClient(), "validate", file);
            run.ExitCode.Should().Be(0);
            run.Out.Should().Contain("Configuration is valid.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ValidateFile_ReportsErrors_WithExitCode5()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "{\"listener\":{\"port\":0},\"clientAccess\":{\"mode\":\"AllowList\"}}");
            var run = await Cli.RunAsync(new FakeIpcClient(), "config", "validate", file);
            run.ExitCode.Should().Be(ExitCodes.ValidationFailed);
            File.WriteAllText(file, "not json");
            (await Cli.RunAsync(new FakeIpcClient(), "config", "validate", file)).ExitCode.Should().Be(ExitCodes.ValidationFailed);
        }
        finally
        {
            File.Delete(file);
        }
    }
}

public class ServiceReachabilityTests
{
    [Fact]
    public async Task ServiceNotRunning_Exit3_WithAStartHint()
    {
        var run = await Cli.RunAsync(new FakeIpcClient { ConnectFailure = IpcConnectFailure.NotRunning }, "status");
        run.ExitCode.Should().Be(ExitCodes.ServiceUnavailable);
        run.Error.Should().Contain("not reachable").And.Contain("systemctl start printpilotproxy");
    }

    [Fact]
    public async Task SocketPermissionDenied_Exit4_WithSudoAndGroupHint()
    {
        var run = await Cli.RunAsync(new FakeIpcClient { ConnectFailure = IpcConnectFailure.PermissionDenied }, "status");
        run.ExitCode.Should().Be(ExitCodes.PermissionDenied);
        run.Error.Should().Contain("sudo").And.Contain("usermod -aG printpilotproxy");
    }

    [Fact]
    public async Task ServiceRefusesAsAccessDenied_Exit4()
    {
        var client = new FakeIpcClient
        {
            Override = m => m.Type == IpcMessageTypes.StartProxy
                ? new IpcMessage { Type = IpcMessageTypes.Error, Payload = "Access denied: User 'uid 1001' (uid=1001) is not authorized to invoke privileged command 'StartProxy'." }
                : null
        };
        var run = await Cli.RunAsync(client, "start");
        run.ExitCode.Should().Be(ExitCodes.PermissionDenied);
        run.Error.Should().Contain("Access denied");
    }

    [Fact]
    public async Task ServiceError_Exit1()
    {
        var client = new FakeIpcClient { Override = m => m.Type == IpcMessageTypes.RestartProxy ? new IpcMessage { Type = IpcMessageTypes.Error, Payload = "port in use" } : null };
        var run = await Cli.RunAsync(client, "restart");
        run.ExitCode.Should().Be(ExitCodes.Failed);
        run.Error.Should().Contain("port in use");
    }
}

public class ConfirmationTests
{
    [Fact]
    public async Task Stop_NonInteractiveWithoutYes_IsRefused_AndNothingIsSent()
    {
        var client = new FakeIpcClient();
        var run = await Cli.RunAsync(client, "stop");
        run.ExitCode.Should().Be(ExitCodes.NotConfirmed);
        run.Error.Should().Contain("--yes");
        client.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Stop_WithYes_Runs()
    {
        var client = new FakeIpcClient();
        (await Cli.RunAsync(client, "stop", "--yes")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "stop", "-y")).ExitCode.Should().Be(0);
        client.Sent.Count(m => m.Type == IpcMessageTypes.StopProxy).Should().Be(2);
    }

    [Fact]
    public async Task Stop_Interactive_AsksAndHonoursTheAnswer()
    {
        var client = new FakeIpcClient();
        var declined = await Cli.RunAsync(Cli.Environment(client, interactive: true, input: "n\n"), "stop");
        declined.ExitCode.Should().Be(ExitCodes.NotConfirmed);
        declined.Out.Should().Contain("Continue? [y/N]");
        client.Sent.Should().BeEmpty();

        var accepted = await Cli.RunAsync(Cli.Environment(client, interactive: true, input: "y\n"), "stop");
        accepted.ExitCode.Should().Be(0);
        client.Sent.Should().ContainSingle(m => m.Type == IpcMessageTypes.StopProxy);
    }

    [Fact]
    public async Task RemovingTheLastClient_NeedsConfirmation()
    {
        var client = new FakeIpcClient();
        var run = await Cli.RunAsync(client, "clients", "remove", "192.168.1.10");
        run.ExitCode.Should().Be(ExitCodes.NotConfirmed);
        run.Error.Should().Contain("refuses every client");
        client.Mutations.Should().BeEmpty();

        (await Cli.RunAsync(client, "clients", "remove", "192.168.1.10", "--yes")).ExitCode.Should().Be(0);
        client.Configuration.ClientAccess.AllowedClients.Should().BeEmpty();
    }

    [Fact]
    public async Task RemovingOneOfSeveralClients_NeedsNoConfirmation()
    {
        var client = new FakeIpcClient();
        client.Configuration.ClientAccess.AllowedClients.Add(new AllowedClient { Name = "PC2", IpOrCidr = "192.168.1.11", Enabled = true });
        (await Cli.RunAsync(client, "clients", "remove", "192.168.1.11")).ExitCode.Should().Be(0);
    }

    [Theory]
    [InlineData("access", "mode", "allow-all")]
    [InlineData("listener", "set", "--port", "3129")]
    [InlineData("config", "restore", "config_backup_1.json")]
    public async Task DisruptiveChanges_NeedYes(params string[] args)
    {
        var client = new FakeIpcClient();
        (await Cli.RunAsync(client, args)).ExitCode.Should().Be(ExitCodes.NotConfirmed);
        client.Mutations.Should().BeEmpty();
        (await Cli.RunAsync(client, args.Append("--yes").ToArray())).ExitCode.Should().Be(0);
        client.Mutations.Should().NotBeEmpty();
    }
}

public class ConfigurationCommandTests
{
    [Fact]
    public async Task ClientsAdd_SendsTheWholeConfiguration_KeepingTheMaskedPassword()
    {
        var client = new FakeIpcClient();
        var run = await Cli.RunAsync(client, "clients", "add", "10.20.0.0/24", "--name", "Ward 3");
        run.ExitCode.Should().Be(0, run.Error);
        var update = client.Sent.Single(m => m.Type == IpcMessageTypes.UpdateConfiguration);
        using var document = JsonDocument.Parse(update.Payload!);
        document.RootElement.GetProperty("clientAccess").GetProperty("mode").GetInt32().Should().Be((int)ClientAccessMode.AllowList,
            "the service refuses a payload without clientAccess.mode");
        document.RootElement.GetProperty("upstreamProxy").GetProperty("protectedPassword").GetString().Should().Be(ConfigurationSecrets.UnchangedSentinel);
        client.Configuration.ClientAccess.AllowedClients.Should().Contain(c => c.IpOrCidr == "10.20.0.0/24" && c.Name == "Ward 3" && c.Enabled);
    }

    [Fact]
    public async Task ClientsDisableAndEnable_ById()
    {
        var client = new FakeIpcClient();
        client.Configuration.ClientAccess.AllowedClients.Add(new AllowedClient { Id = "c2", Name = "PC2", IpOrCidr = "192.168.1.11", Enabled = true });
        (await Cli.RunAsync(client, "clients", "disable", "c2")).ExitCode.Should().Be(0);
        client.Configuration.ClientAccess.AllowedClients.Single(c => c.Id == "c2").Enabled.Should().BeFalse();
        (await Cli.RunAsync(client, "clients", "enable", "192.168.1.11")).ExitCode.Should().Be(0);
        client.Configuration.ClientAccess.AllowedClients.Single(c => c.Id == "c2").Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task PortsAndHostsAndAuthAndLogLevel_ChangeTheirSettings()
    {
        var client = new FakeIpcClient();
        (await Cli.RunAsync(client, "ports", "add", "25")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "ports", "remove", "80")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "hosts", "add", "*.sendgrid.net")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "hosts", "restrict", "on")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "auth", "on")).ExitCode.Should().Be(0);
        (await Cli.RunAsync(client, "logs", "level", "debug")).ExitCode.Should().Be(0);

        var c = client.Configuration;
        c.Security.AllowedDestinationPorts.Should().Contain(25).And.NotContain(80);
        c.Security.AllowedDestinationHosts.Should().Contain("*.sendgrid.net");
        c.Security.DestinationHostRestrictionsEnabled.Should().BeTrue();
        c.Security.RequireAuthentication.Should().BeTrue();
        c.Logging.MinimumLevel.Should().Be("Debug");
    }

    [Fact]
    public async Task ListenerSet_AdapterModeNeedsAnAdapter()
    {
        var client = new FakeIpcClient();
        (await Cli.RunAsync(client, "listener", "set", "--mode", "adapter", "--yes")).ExitCode.Should().Be(ExitCodes.Usage);
        (await Cli.RunAsync(client, "listener", "set", "--mode", "adapter", "--adapter", "eth0", "--yes")).ExitCode.Should().Be(0);
        client.Configuration.Listener.Mode.Should().Be(ListenerMode.SpecificAdapter);
        client.Configuration.Listener.AdapterName.Should().Be("eth0");
    }

    [Fact]
    public async Task ConfigExportThenImport_RoundTrips_WithoutTheSecret()
    {
        var client = new FakeIpcClient();
        var file = Path.Combine(Path.GetTempPath(), "ppx-cli-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            (await Cli.RunAsync(client, "config", "export", file)).ExitCode.Should().Be(0);
            File.ReadAllText(file).Should().Contain(ConfigurationSecrets.UnchangedSentinel);
            (await Cli.RunAsync(client, "config", "export", file)).ExitCode.Should().Be(ExitCodes.Usage, "an existing file needs --force");

            (await Cli.RunAsync(client, "config", "import", file)).ExitCode.Should().Be(ExitCodes.NotConfirmed);
            (await Cli.RunAsync(client, "config", "import", file, "--yes")).ExitCode.Should().Be(0);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ConfigImport_WithoutMode_FailsClosedToAllowList_AndIgnoresAForeignCiphertext()
    {
        var client = new FakeIpcClient();
        var file = Path.Combine(Path.GetTempPath(), "ppx-cli-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, "{\"listener\":{\"port\":3128},\"upstreamProxy\":{\"protectedPassword\":\"AQAAANCM\"}}");
            var run = await Cli.RunAsync(client, "config", "import", file, "--yes");
            run.ExitCode.Should().Be(0, run.Error);
            run.Out.Should().Contain("AllowList");
            var payload = client.Sent.Single(m => m.Type == IpcMessageTypes.UpdateConfiguration).Payload!;
            payload.Should().Contain(ConfigurationSecrets.UnchangedSentinel).And.NotContain("AQAAANCM");
            client.Configuration.ClientAccess.Mode.Should().Be(ClientAccessMode.AllowList);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ConfigRestore_RefusesAPath()
        => (await Cli.RunAsync(new FakeIpcClient(), "config", "restore", "../etc/passwd", "--yes")).ExitCode.Should().Be(ExitCodes.Usage);
}

public class UpstreamPasswordTests
{
    [Theory]
    [InlineData("--password=hunter2")]
    [InlineData("--password", "hunter2")]
    public async Task PasswordOnTheCommandLine_IsNeverAccepted(params string[] passwordArgs)
    {
        var client = new FakeIpcClient();
        var run = await Cli.RunAsync(client, new[] { "upstream", "set", "--host", "proxy.corp" }.Concat(passwordArgs).ToArray());
        run.ExitCode.Should().Be(ExitCodes.Usage);
        run.Error.Should().Contain("never accepted");
        client.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task PasswordStdin_IsSentToTheServiceToProtect()
    {
        var client = new FakeIpcClient();
        var env = Cli.Environment(client, input: "s3cret\n");
        var run = await Cli.RunAsync(env, "upstream", "set", "--host", "proxy.corp", "--port", "8081", "--user", "svc", "--password-stdin");
        run.ExitCode.Should().Be(0, run.Error);
        var update = JsonSerializer.Deserialize<UpstreamProxyUpdate>(client.Sent.Single(m => m.Type == IpcMessageTypes.UpdateUpstreamProxy).Payload!, CommandContext.WireJson)!;
        update.Host.Should().Be("proxy.corp");
        update.Port.Should().Be(8081);
        update.Username.Should().Be("svc");
        update.Password.Should().Be("s3cret");
        update.KeepPassword.Should().BeFalse();
        run.Out.Should().NotContain("s3cret");
    }

    [Fact]
    public async Task PasswordPrompt_AsksTwice_WithoutEcho()
    {
        var client = new FakeIpcClient();
        var prompts = new List<string>();
        var env = Cli.Environment(client, interactive: true, secret: p => { prompts.Add(p); return "pw"; });
        (await Cli.RunAsync(env, "upstream", "set", "--host", "proxy.corp", "--password")).ExitCode.Should().Be(0);
        prompts.Should().HaveCount(2);
        env.Out.ToString().Should().NotContain("pw\n");
    }

    [Fact]
    public async Task PasswordPrompt_InAScript_IsRefused()
        => (await Cli.RunAsync(new FakeIpcClient(), "upstream", "set", "--host", "proxy.corp", "--password")).ExitCode.Should().Be(ExitCodes.Usage);

    [Fact]
    public async Task WithoutPasswordOptions_TheStoredPasswordIsKept()
    {
        var client = new FakeIpcClient();
        (await Cli.RunAsync(client, "upstream", "set", "--host", "proxy.corp")).ExitCode.Should().Be(0);
        var update = JsonSerializer.Deserialize<UpstreamProxyUpdate>(client.Sent.Single(m => m.Type == IpcMessageTypes.UpdateUpstreamProxy).Payload!, CommandContext.WireJson)!;
        update.KeepPassword.Should().BeTrue();
        update.Password.Should().BeNull();
    }
}

public class OutputTests
{
    [Theory]
    [InlineData("status")]
    [InlineData("config", "show")]
    [InlineData("config", "backups")]
    [InlineData("clients", "list")]
    [InlineData("listener", "show")]
    [InlineData("interfaces")]
    [InlineData("ports", "list")]
    [InlineData("hosts", "list")]
    [InlineData("auth", "status")]
    [InlineData("upstream", "show")]
    [InlineData("requests")]
    [InlineData("diagnostics")]
    [InlineData("audit")]
    [InlineData("firewall", "status")]
    [InlineData("service", "status")]
    [InlineData("version")]
    public async Task JsonOutput_IsOneValidJsonDocument(params string[] args)
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), args.Append("--json").ToArray());
        run.ExitCode.Should().BeOneOf(0, ExitCodes.ValidationFailed);
        var act = () => JsonDocument.Parse(run.Out);
        act.Should().NotThrow(run.Out);
        run.Out.Should().NotContain("\u001b[", "JSON is never coloured");
    }

    [Fact]
    public async Task StatusJson_HasTheDocumentedShape()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "status", "--json");
        using var document = JsonDocument.Parse(run.Out);
        var root = document.RootElement;
        root.GetProperty("state").GetString().Should().Be("running");
        root.GetProperty("listeningAddress").GetString().Should().Be("192.168.1.5:3128");
        root.GetProperty("desiredRunning").GetBoolean().Should().BeTrue();
        root.GetProperty("discoveryRunning").GetBoolean().Should().BeTrue();
        root.GetProperty("discoveryPort").GetInt32().Should().Be(37421);
    }

    [Fact]
    public async Task UpstreamShowJson_NeverContainsTheProtectedValue()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "upstream", "show", "--json");
        run.Out.Should().Contain("\"passwordSet\": true").And.NotContain("protectedPassword");
    }

    [Fact]
    public async Task HumanStatus_IsAlignedPairs_WithoutColourWhenNotATerminal()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "status");
        run.Out.Should().Contain("Engine:").And.Contain("Running").And.Contain("listening on 37421");
        run.Out.Should().NotContain("\u001b[");
    }

    [Fact]
    public async Task Colour_IsUsedOnATerminal_UnlessNoColor()
    {
        var client = new FakeIpcClient();
        var tty = Cli.Environment(client);
        tty = new CliEnvironment
        {
            Out = new StringWriter(), Error = new StringWriter(), OutputIsTerminal = true, CreateClient = tty.CreateClient,
            CreateServiceManager = tty.CreateServiceManager, CreatePaths = tty.CreatePaths
        };
        (await Cli.RunAsync(tty, "status")).Out.Should().Contain("\u001b[32mRunning");

        var noColor = new CliEnvironment
        {
            Out = new StringWriter(), Error = new StringWriter(), OutputIsTerminal = true, NoColorEnvironment = true,
            CreateClient = tty.CreateClient, CreateServiceManager = tty.CreateServiceManager, CreatePaths = tty.CreatePaths
        };
        (await Cli.RunAsync(noColor, "status")).Out.Should().NotContain("\u001b[");
        (await Cli.RunAsync(new CliEnvironment
        {
            Out = new StringWriter(), Error = new StringWriter(), OutputIsTerminal = true,
            CreateClient = tty.CreateClient, CreateServiceManager = tty.CreateServiceManager, CreatePaths = tty.CreatePaths
        }, "status", "--no-color")).Out.Should().NotContain("\u001b[");
    }

    [Fact]
    public async Task Audit_UsesEnglishTexts_NotResourceKeys()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "audit");
        run.Out.Should().NotContain("Sec.Check.").And.Contain("SEC002");
    }

    [Fact]
    public void AuditTexts_CoverEveryKeyTheAuditorEmits()
    {
        var configurations = new[]
        {
            FakeIpcClient.DefaultConfiguration(),
            new ProxyConfiguration { Listener = new ListenerSettings { Mode = ListenerMode.AllInterfaces, Port = 0 } }
        };
        configurations[1].Security.DestinationPortRestrictionsEnabled = false;
        configurations[1].Security.DestinationHostRestrictionsEnabled = true;
        foreach (var configuration in configurations)
        {
            foreach (var check in new PrintPilotProxy.Core.Security.SecurityAuditor().Audit(configuration).Checks)
            {
                AuditText.Keys.Should().Contain(check.Message);
                if (check.Remediation is not null) AuditText.Keys.Should().Contain(check.Remediation);
            }
        }
    }

    [Fact]
    public async Task FirewallStatus_ExplainsTheManualSetupWhereNotManaged()
    {
        var run = await Cli.RunAsync(new FakeIpcClient(), "firewall", "status");
        run.ExitCode.Should().Be(0);
        run.Out.Should().Contain("Not managed on this platform").And.Contain("docs/LINUX.md");
    }

    [Fact]
    public async Task LogsTail_PrintsTheLastLinesOfTheNewestLog()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ppx-cli-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllLines(Path.Combine(folder, "service20261115.log"), new[] { "old" });
            File.SetLastWriteTimeUtc(Path.Combine(folder, "service20261115.log"), DateTime.UtcNow.AddDays(-1));
            File.WriteAllLines(Path.Combine(folder, "service20261116.log"), Enumerable.Range(1, 10).Select(i => $"line {i}"));
            var run = await Cli.RunAsync(Cli.Environment(new FakeIpcClient(), logFolder: folder), "logs", "tail", "-n", "3");
            run.ExitCode.Should().Be(0, run.Error);
            run.Out.Should().Be($"line 8{Environment.NewLine}line 9{Environment.NewLine}line 10{Environment.NewLine}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task LogsTail_WithoutLogs_Fails()
        => (await Cli.RunAsync(new FakeIpcClient(), "logs", "tail")).ExitCode.Should().Be(ExitCodes.Failed);

    [Fact]
    public async Task Diagnostics_FailingCheck_Exit1()
    {
        var client = new FakeIpcClient
        {
            Override = m => m.Type == IpcMessageTypes.RunDiagnostics
                ? new IpcMessage { Type = IpcMessageTypes.DiagnosticsResponse, Payload = JsonSerializer.Serialize(new[] { new DiagnosticResult { Name = "Port", Outcome = DiagnosticOutcome.Fail, Message = "in use" } }, CommandContext.WireJson) }
                : null
        };
        (await Cli.RunAsync(client, "diagnostics")).ExitCode.Should().Be(ExitCodes.Failed);
    }
}
