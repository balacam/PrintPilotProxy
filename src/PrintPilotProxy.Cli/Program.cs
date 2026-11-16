using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure;
using PrintPilotProxy.Infrastructure.Ipc;
using PrintPilotProxy.Infrastructure.Platform;
using PrintPilotProxy.Proxy;

namespace PrintPilotProxy.Cli;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C ends 'logs tail -f' and long requests cleanly; a second one kills the process.
            if (!cancellation.IsCancellationRequested)
            {
                e.Cancel = true;
                cancellation.Cancel();
            }
        };

        var platform = InfrastructureServiceExtensions.CurrentPlatform;
        var env = new CliEnvironment
        {
            Out = Console.Out,
            Error = Console.Error,
            In = Console.In,
            IsInteractive = !Console.IsInputRedirected && !Console.IsOutputRedirected,
            OutputIsTerminal = !Console.IsOutputRedirected,
            NoColorEnvironment = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")),
            ProgramName = platform == HostPlatform.Windows ? "PrintPilotProxy.Cli" : "printpilotproxy",
            PlatformName = InfrastructureServiceExtensions.PlatformName(platform),
            CreateClient = () => LocalIpcClient.CreateForCurrentPlatform(),
            CreateServiceManager = () => platform switch
            {
                HostPlatform.Windows => new WindowsServiceManager(),
                HostPlatform.MacOS => new LaunchdServiceManager(),
                _ => new SystemdServiceManager()
            },
            CreatePaths = InfrastructureServiceExtensions.CreatePathProvider,
            ReadSecret = ReadSecret,
            Cancellation = cancellation.Token,
            RunStandalone = RunStandaloneAsync
        };

        return await CliApp.RunAsync(args, env);
    }

    /// <summary>Reads a line from the terminal without echoing it.</summary>
    private static string? ReadSecret(string prompt)
    {
        Console.Error.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0) text.Length--;
                continue;
            }

            if (key.Key == ConsoleKey.Escape || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C))
            {
                Console.Error.WriteLine();
                return null;
            }

            if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }

    /// <summary>
    /// The 1.0 developer 'start': an engine on 127.0.0.1:8080 in this console, accepting only 127.0.0.1, with no
    /// configuration file and no service. Kept as 'standalone' because 'start' now drives the installed service.
    /// </summary>
    private static async Task<int> RunStandaloneAsync(CommandContext context)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        });
        services.AddInfrastructureServices();
        services.AddProxyServices();

        await using var serviceProvider = services.BuildServiceProvider();
        var proxyEngine = serviceProvider.GetRequiredService<IProxyEngine>();
        var config = new ProxyConfiguration
        {
            // SpecificAddress is required: with the default Auto mode the engine would ignore ListenAddress and could bind to LAN addresses.
            Listener = new ListenerSettings { Mode = ListenerMode.SpecificAddress, ListenAddress = System.Net.IPAddress.Loopback.ToString(), Port = 8080 },
            Security = new SecuritySettings
            {
                DestinationPortRestrictionsEnabled = true,
                AllowedDestinationPorts = new List<int> { 80, 443 }
            },
            ClientAccess = new ClientAccessSettings
            {
                Mode = ClientAccessMode.AllowList,
                AllowedClients = new List<AllowedClient>
                {
                    new() { IpOrCidr = System.Net.IPAddress.Loopback.ToString(), Enabled = true, Name = "Localhost" }
                }
            }
        };

        serviceProvider.GetRequiredService<IAccessControlList>().Refresh(config);
        await proxyEngine.StartAsync(config, context.Env.Cancellation);
        context.Out.WriteLine($"Proxy running on {config.Listener.ListenAddress}:{config.Listener.Port}. Press Ctrl+C to stop.");
        try
        {
            await Task.Delay(Timeout.Infinite, context.Env.Cancellation);
        }
        catch (OperationCanceledException)
        {
        }

        await proxyEngine.StopAsync();
        return ExitCodes.Success;
    }
}
