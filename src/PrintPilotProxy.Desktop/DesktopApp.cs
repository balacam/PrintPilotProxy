using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Microsoft.Extensions.DependencyInjection;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.App.ViewModels;
using PrintPilotProxy.Infrastructure;

namespace PrintPilotProxy.Desktop;

internal sealed class DesktopApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://PrintPilotProxy.Desktop/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        });
        Styles.Add(new StyleInclude(new Uri("avares://PrintPilotProxy.Desktop/"))
        {
            Source = new Uri("avares://PrintPilotProxy.Desktop/DesktopStyles.axaml")
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var userData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(userData))
                DiagnosticLogger.UseLogDirectory(Path.Combine(userData, "PrintPilotProxy", "logs"));
            LocalizationService.Instance.UseKeyVariants(
                [.. LocalizationService.PlatformKeyVariants(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()), ".Desktop"]);

            var services = new ServiceCollection();
            services.AddInfrastructureServices();
            services.AddSingleton(new AppBehaviorOptions
            {
                ConfirmListenerPortChange = true,
                RestartAfterNetworkApply = false
            });
            services.AddSingleton<IpcClientService>();
            services.AddSingleton<IPollingTimer, DesktopPollingTimer>();
            services.AddSingleton<StatusPoller>();
            services.AddSingleton<IPageViewFactory, DesktopPages>();
            services.AddSingleton(_ => new DesktopUiServices(desktop));
            services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DesktopUiServices>());
            services.AddSingleton<IClipboardService>(sp => sp.GetRequiredService<DesktopUiServices>());
            services.AddSingleton<IShellService, ShellService>();
            services.AddSingleton<MainViewModel>();
            services.AddTransient<DashboardViewModel>();
            services.AddTransient<NetworkSettingsViewModel>();
            services.AddTransient<AllowedClientsViewModel>();
            services.AddTransient<ServiceViewModel>();
            services.AddTransient<FirewallViewModel>();
            services.AddTransient<LogsViewModel>();
            services.AddTransient<DiagnosticsViewModel>();
            services.AddTransient<SecurityViewModel>();
            services.AddTransient<DestinationHostsViewModel>();
            services.AddTransient<LanguageViewModel>();
            services.AddTransient<AboutViewModel>();

            var provider = services.BuildServiceProvider();
            var window = new DesktopWindow();
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                var ipc = provider.GetRequiredService<IpcClientService>();
                var config = await ipc.GetConfigurationAsync();
                // The desktop can be closed while the first IPC request is pending.
                if (!window.IsVisible)
                    return;
                LocalizationService.Instance.SetCulture(config?.Language?.CultureName);
                window.DataContext = provider.GetRequiredService<MainViewModel>();
            };
            desktop.Exit += (_, _) => provider.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
