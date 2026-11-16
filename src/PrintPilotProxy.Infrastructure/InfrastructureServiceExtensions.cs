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
    public static class InfrastructureServiceExtensions
    {
        public static IServiceCollection AddInfrastructureServices(this IServiceCollection services)
        {
            services.AddSingleton<IPlatformPathProvider, WindowsPathProvider>();
            services.AddSingleton<IConfigurationManager, JsonConfigurationManager>();

            services.AddTransient<IPlatformNetworkManager, WindowsNetworkManager>();
            services.AddTransient<IPlatformFirewallManager, WindowsFirewallManager>();
            services.AddTransient<IPlatformServiceManager, WindowsServiceManager>();
            services.AddSingleton<INetworkInterfaceDiscovery, WindowsNetworkDiscovery>();
            services.AddSingleton<INetworkChangeMonitor, NetworkChangeMonitor>();

            services.AddTransient<IDiagnosticsRunner, DiagnosticsRunner>();
            services.AddTransient<IInternetConnectivityTester, InternetConnectivityTester>();
            services.AddTransient<ISecurityAuditor, SecurityAuditor>();
            services.AddSingleton<IDataProtector, DpapiDataProtector>();

            services.AddSingleton<IIpcServer, NamedPipeIpcServer>();
            services.AddSingleton<IIpcClient, NamedPipeIpcClient>();
            services.AddSingleton<IpcSecurityOptions>(sp =>
                IpcSecurityOptions.FromConfiguration(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));
            services.AddSingleton<IIpcSecurityValidator, IpcSecurityValidator>();

            services.AddSingleton<IProxyInstanceProvider, PersistentProxyInstanceProvider>();
            services.AddSingleton<IDiscoveryRateLimiter, DiscoveryRateLimiter>();
            services.AddSingleton<IProxyDiscoveryTransport, UdpBroadcastDiscoveryTransport>();
            services.AddSingleton<IProxyDiscoveryService, ProxyDiscoveryService>();
            services.AddSingleton<IProxyAuthenticator, PrintPilotHmacAuthenticator>();

            return services;
        }
    }
}
