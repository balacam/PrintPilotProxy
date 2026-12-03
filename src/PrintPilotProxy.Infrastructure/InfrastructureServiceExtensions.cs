using Microsoft.Extensions.DependencyInjection;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Security;
using PrintPilotProxy.Infrastructure.Configuration;
using PrintPilotProxy.Infrastructure.Diagnostics;
using PrintPilotProxy.Infrastructure.Discovery;
using PrintPilotProxy.Infrastructure.Ipc;
using PrintPilotProxy.Infrastructure.Platform;
using PrintPilotProxy.Infrastructure.Security;

namespace PrintPilotProxy.Infrastructure
{
    /// <summary>The operating systems the platform layer has an implementation set for.</summary>
    public enum HostPlatform
    {
        Windows,
        Linux,
        MacOS
    }

    public static class InfrastructureServiceExtensions
    {
        /// <summary>The platform this process runs on. Anything that is neither Windows nor macOS is treated as Linux.</summary>
        public static HostPlatform CurrentPlatform =>
            OperatingSystem.IsWindows() ? HostPlatform.Windows :
            OperatingSystem.IsMacOS() ? HostPlatform.MacOS : HostPlatform.Linux;

        /// <summary>Display name of <see cref="CurrentPlatform"/>.</summary>
        public static string PlatformName(HostPlatform platform) => platform switch
        {
            HostPlatform.Windows => "Windows",
            HostPlatform.MacOS => "macOS",
            _ => "Linux"
        };

        /// <summary>The path provider for this machine (the one the host registers), for code that runs before DI.</summary>
        public static IPlatformPathProvider CreatePathProvider()
            => CurrentPlatform == HostPlatform.Windows ? new WindowsPathProvider() : UnixPathProvider.ForCurrentPlatform();

        public static IServiceCollection AddInfrastructureServices(this IServiceCollection services)
            => services.AddInfrastructureServices(CurrentPlatform);

        /// <summary>
        /// Registers the platform-neutral services plus one platform set, chosen at run time so that the same Service and
        /// CLI source builds for win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64. The Windows set is exactly what
        /// every earlier release registered.
        /// </summary>
        public static IServiceCollection AddInfrastructureServices(this IServiceCollection services, HostPlatform platform)
        {
            switch (platform)
            {
                case HostPlatform.Windows:
                    services.AddSingleton<IPlatformPathProvider, WindowsPathProvider>();
                    services.AddTransient<IPlatformFirewallManager, WindowsFirewallManager>();
                    services.AddTransient<IPlatformServiceManager, WindowsServiceManager>();
                    services.AddSingleton<IDataProtector, DpapiDataProtector>();
                    services.AddSingleton<IIpcServer, NamedPipeIpcServer>();
                    services.AddSingleton<IIpcClient, NamedPipeIpcClient>();
                    break;
                default:
                    services.AddSingleton<IPlatformPathProvider>(_ => UnixPathProvider.ForCurrentPlatform());
                    services.AddTransient<IPlatformFirewallManager, UnmanagedFirewallManager>();
                    if (platform == HostPlatform.MacOS)
                    {
                        services.AddTransient<IPlatformServiceManager, LaunchdServiceManager>();
                    }
                    else
                    {
                        services.AddTransient<IPlatformServiceManager, SystemdServiceManager>();
                    }

                    services.AddSingleton<IDataProtector>(sp => new FileKeyDataProtector(
                        sp.GetRequiredService<IPlatformPathProvider>(),
                        sp.GetService<Microsoft.Extensions.Logging.ILogger<FileKeyDataProtector>>()));
                    services.AddSingleton<IIpcServer>(sp => new UnixSocketIpcServer(
                        sp.GetService<Microsoft.Extensions.Logging.ILogger<UnixSocketIpcServer>>()));
                    services.AddSingleton<IIpcClient, UnixSocketIpcClient>();
                    break;
            }

            services.AddSingleton<IConfigurationManager, JsonConfigurationManager>();
            services.AddTransient<IPlatformNetworkManager, WindowsNetworkManager>();
            services.AddSingleton<INetworkInterfaceDiscovery, NetworkInterfaceDiscovery>();
            services.AddSingleton<INetworkChangeMonitor, NetworkChangeMonitor>();

            services.AddTransient<IDiagnosticsRunner, DiagnosticsRunner>();
            services.AddTransient<IInternetConnectivityTester, InternetConnectivityTester>();
            services.AddTransient<ISecurityAuditor, SecurityAuditor>();

            services.AddSingleton<IpcSecurityOptions>(sp =>
                IpcSecurityOptions.FromConfiguration(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));
            services.AddSingleton<IIpcSecurityValidator, IpcSecurityValidator>();

            services.AddSingleton<IProxyInstanceProvider, PersistentProxyInstanceProvider>();
            services.AddSingleton<IDiscoveryRateLimiter, DiscoveryRateLimiter>();
            services.AddSingleton<IProxyDiscoveryService, ProxyDiscoveryService>();
            services.AddSingleton<IProxyDiscoveryTransport, UdpBroadcastDiscoveryTransport>();
            services.AddSingleton<IProxyAuthenticator, PrintPilotHmacAuthenticator>();

            return services;
        }
    }
}
