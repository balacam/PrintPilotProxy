using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.App.ViewModels;
using PrintPilotProxy.App.Views;
using WF = System.Windows.Forms;

using System.Threading;

namespace PrintPilotProxy.App;

public partial class App : Application
{
    private static Mutex? _mutex;
    private static EventWaitHandle? _eventWaitHandle;
    private readonly CancellationTokenSource _signalStop = new();
    private Task? _signalListener;

    public IServiceProvider Services { get; }

    private MainWindow? _mainWindow;
    private WF.NotifyIcon? _notifyIcon;

    public App()
    {
        DiagnosticLogger.ExceptionDetails = ex => ex is System.Windows.Markup.XamlParseException xaml
            ? $"XAML line {xaml.LineNumber}, position {xaml.LinePosition}"
            : null;
        Services = ConfigureServices();
        this.InitializeComponent();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        const string mutexName = @"Global\PrintPilotProxy_App_SingleInstance_Mutex";
        const string eventName = @"Global\PrintPilotProxy_App_SingleInstance_Event";

        _mutex = new Mutex(true, mutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            // Signal existing instance to show its window
            try
            {
                using var eventHandle = EventWaitHandle.OpenExisting(eventName);
                eventHandle.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        // Listen for signals from future instances attempting to launch
        try
        {
            _eventWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            var signal = _eventWaitHandle;
            var stopped = _signalStop.Token.WaitHandle;
            _signalListener = Task.Run(() =>
            {
                while (WaitHandle.WaitAny(new WaitHandle[] { signal, stopped }) == 0)
                {
                    if (_signalStop.IsCancellationRequested) break;
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
            });
        }
        catch { }

        base.OnStartup(e);

        // Apply saved language preference before showing UI
        try
        {
            var ipc = Services.GetRequiredService<IpcClientService>();
            var config = await ipc.GetConfigurationAsync();
            if (config?.Language?.CultureName != null)
                LocalizationService.Instance.SetCulture(config.Language.CultureName);
        }
        catch { /* Service may not be available yet — use default culture */ }

        InitTrayIcon();
        ShowMainWindow();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _signalStop.Cancel();
        _signalListener?.GetAwaiter().GetResult();
        _eventWaitHandle?.Dispose();
        _signalStop.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        _notifyIcon?.Dispose();
        base.OnExit(e);
    }

    // ─── System tray ─────────────────────────────────────────────────────────

    private void InitTrayIcon()
    {
        var contextMenu = new WF.ContextMenuStrip();

        var miOpen = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.Open"])
        {
            Font = new System.Drawing.Font(contextMenu.Font, System.Drawing.FontStyle.Bold)
        };
        miOpen.Click += (_, _) => Dispatcher.Invoke(ShowMainWindow);
        contextMenu.Items.Add(miOpen);
        contextMenu.Items.Add(new WF.ToolStripSeparator());

        var miStart = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.StartProxy"]);
        miStart.Click += async (_, _) =>
        {
            var ipc = Services.GetRequiredService<IpcClientService>();
            var (ok, msg) = await ipc.StartProxyAsync();
            if (!ok) Dispatcher.Invoke(() =>
                MessageBox.Show(msg, "PrintPilotProxy", MessageBoxButton.OK, MessageBoxImage.Warning));
        };
        contextMenu.Items.Add(miStart);

        var miStop = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.StopProxy"]);
        miStop.Click += async (_, _) =>
        {
            var ipc = Services.GetRequiredService<IpcClientService>();
            var (ok, msg) = await ipc.StopProxyAsync();
            if (!ok) Dispatcher.Invoke(() =>
                MessageBox.Show(msg, "PrintPilotProxy", MessageBoxButton.OK, MessageBoxImage.Warning));
        };
        contextMenu.Items.Add(miStop);

        var miRestart = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.RestartProxy"]);
        miRestart.Click += async (_, _) =>
        {
            var ipc = Services.GetRequiredService<IpcClientService>();
            var (ok, msg) = await ipc.RestartProxyAsync();
            if (!ok) Dispatcher.Invoke(() =>
                MessageBox.Show(msg, "PrintPilotProxy", MessageBoxButton.OK, MessageBoxImage.Warning));
        };
        contextMenu.Items.Add(miRestart);
        contextMenu.Items.Add(new WF.ToolStripSeparator());

        var miDiag = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.Diagnostics"]);
        miDiag.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            (_mainWindow?.DataContext as MainViewModel)?.NavigateCommand.Execute("Diagnostics");
        });
        contextMenu.Items.Add(miDiag);

        var miLogs = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.OpenLogFolder"]);
        miLogs.Click += (_, _) => OpenLogFolder();
        contextMenu.Items.Add(miLogs);
        contextMenu.Items.Add(new WF.ToolStripSeparator());

        var miExit = new WF.ToolStripMenuItem(LocalizationService.Instance["Tray.Exit"]);
        miExit.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            // Closes the WPF GUI only — Windows Service keeps running
            _notifyIcon?.Dispose();
            Shutdown();
        });
        contextMenu.Items.Add(miExit);

        _notifyIcon = new WF.NotifyIcon
        {
            Text    = "PrintPilotProxy",
            ContextMenuStrip = contextMenu,
            Visible = true
        };

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                _notifyIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            }

            if (_notifyIcon.Icon == null)
            {
                var icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app.ico");
                if (File.Exists(icoPath))
                    _notifyIcon.Icon = new System.Drawing.Icon(icoPath);
            }
        }
        catch { /* Icon not critical — tray still works */ }

        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
    }

    // ─── Window ───────────────────────────────────────────────────────────────

    internal void ShowMainWindow()
    {
        if (_mainWindow == null || !_mainWindow.IsLoaded)
        {
            _mainWindow = Services.GetRequiredService<MainWindow>();
            _mainWindow.Closing += (_, args) =>
            {
                args.Cancel = true;   // hide to tray instead of closing
                _mainWindow.Hide();
            };
        }
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Maximized;
        }
        _mainWindow.Activate();
    }

    private static void OpenLogFolder()
    {
        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PrintPilotProxy", "logs");
        if (!Directory.Exists(logDir))
            Directory.CreateDirectory(logDir);
        Process.Start("explorer.exe", logDir);
    }

    // ─── DI ──────────────────────────────────────────────────────────────────

    internal static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(typeof(ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        PrintPilotProxy.Infrastructure.InfrastructureServiceExtensions.AddInfrastructureServices(services);
        services.AddSingleton<IpcClientService>();
        // One status poll for the whole app (see StatusPoller). Created with the main view model on the UI thread,
        // which is where its dispatcher timer ticks.
        services.AddTransient<IPollingTimer, DispatcherPollingTimer>();
        services.AddSingleton<IPageViewFactory, WpfPageViewFactory>();
        services.AddSingleton<IDialogService, WpfDialogs>();
        services.AddSingleton<IClipboardService, WpfClipboardService>();
        services.AddSingleton<IShellService, ShellService>();
        services.AddSingleton<StatusPoller>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<NetworkSettingsViewModel>();
        services.AddTransient<ProxySettingsViewModel>();
        services.AddTransient<AllowedClientsViewModel>();
        services.AddTransient<FirewallViewModel>();
        services.AddTransient<ServiceViewModel>();
        services.AddTransient<LogsViewModel>();
        services.AddTransient<DiagnosticsViewModel>();
        services.AddTransient<LanguageViewModel>();
        services.AddTransient<SecurityViewModel>();
        services.AddTransient<AboutViewModel>();
        return services.BuildServiceProvider();
    }
}
