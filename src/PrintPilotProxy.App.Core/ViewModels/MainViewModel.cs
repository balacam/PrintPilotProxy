using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    /// <summary>The pages of the management apps, by canonical name, in navigation order.</summary>
    public static IReadOnlyList<string> PageNames { get; } = new[]
    {
        "Dashboard", "NetworkSettings", "AllowedClients", "Service", "Firewall",
        "Logs", "Diagnostics", "Security", "Language", "About"
    };

    // Route (as a command parameter may spell it) -> canonical page name and its view model. "ProxySettings" and
    // "Settings" are old names of the network settings page.
    private static readonly Dictionary<string, (string PageName, Type ViewModelType)> PageRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dashboard"]       = ("Dashboard",       typeof(DashboardViewModel)),
        ["NetworkSettings"] = ("NetworkSettings", typeof(NetworkSettingsViewModel)),
        ["ProxySettings"]   = ("NetworkSettings", typeof(NetworkSettingsViewModel)),
        ["Settings"]        = ("NetworkSettings", typeof(NetworkSettingsViewModel)),
        ["AllowedClients"]  = ("AllowedClients",  typeof(AllowedClientsViewModel)),
        ["Firewall"]        = ("Firewall",        typeof(FirewallViewModel)),
        ["Service"]         = ("Service",         typeof(ServiceViewModel)),
        ["Logs"]            = ("Logs",            typeof(LogsViewModel)),
        ["Diagnostics"]     = ("Diagnostics",     typeof(DiagnosticsViewModel)),
        ["Security"]        = ("Security",        typeof(SecurityViewModel)),
        ["Language"]        = ("Language",        typeof(LanguageViewModel)),
        ["About"]           = ("About",           typeof(AboutViewModel)),
    };

    private readonly IServiceProvider _serviceProvider;
    private readonly IpcClientService _ipc;
    private readonly StatusPoller _poller;
    private readonly IPageViewFactory _views;
    private readonly IDialogService _dialogs;

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private object? _currentViewModel;
    [ObservableProperty] private string _currentPageName = "Dashboard";
    [ObservableProperty] private string _proxyStatus = "Unknown";
    [ObservableProperty] private string _proxyStatusRaw = "Unknown";
    [ObservableProperty] private string _listenAddress = "N/A";
    [ObservableProperty] private bool _isConnectedToService = false;

    /// <summary>Connection and supervision state of the service, for the shell's status area.</summary>
    public ServiceHealthViewModel Health { get; } = new();

    public MainViewModel(IServiceProvider serviceProvider, IpcClientService ipc, StatusPoller poller,
        IPageViewFactory views, IDialogService dialogs)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _poller = poller ?? throw new ArgumentNullException(nameof(poller));
        _views = views ?? throw new ArgumentNullException(nameof(views));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));

        // A language change re-renders the last snapshot; there is no need to ask the service again.
        LocalizationService.Instance.PropertyChanged += (_, _) =>
        {
            if (_poller.Latest is { } latest) ApplyStatus(latest);
        };

        // The window header shows the engine state from the app-wide poll (one timer for every page). The main view
        // model lives as long as the app, so the subscription is never disposed.
        _ = _poller.Subscribe(snapshot =>
        {
            ApplyStatus(snapshot);
            return Task.CompletedTask;
        });

        // Navigate to Dashboard by default
        Navigate("Dashboard");
    }

    private void ApplyStatus(StatusSnapshot snapshot)
    {
        Health.Apply(snapshot);
        var status = snapshot.Status;
        if (status != null)
        {
            IsConnectedToService = true;
            ProxyStatusRaw = status.State.ToString();
            ProxyStatus = LogLocalizer.Localize(status.State.ToString());
            ListenAddress = status.ListeningAddress ?? "N/A";
        }
        else
        {
            IsConnectedToService = false;
            ProxyStatusRaw = "Stopped";
            ProxyStatus = LocalizationService.Instance["MainWindow.ServiceUnavailable"];
            ListenAddress = LocalizationService.Instance["Common.Na"];
        }
    }

    private void ShowMessage(string message, string title, DialogSeverity severity)
    {
        // WPF shows a modal message box before this returns, as the app always did; Avalonia shows its dialog
        // asynchronously. Navigation does not wait for either.
        _ = _dialogs.ShowMessageAsync(title, message, severity);
    }

    [RelayCommand]
    private void Navigate(string pageName)
    {
        DiagnosticLogger.Log($"[1. Settings Button Clicked / 2. Navigation Command Executed] Requested route: '{pageName}'");

        try
        {
            if (string.IsNullOrWhiteSpace(pageName))
            {
                DiagnosticLogger.Log("[3. Route Invalid] Page name parameter was null or empty.");
                return;
            }

            var requestedName = pageName.Trim();
            DiagnosticLogger.Log($"[3. Requested route]: '{requestedName}'");

            if (!PageRoutes.TryGetValue(requestedName, out var route))
            {
                DiagnosticLogger.Log($"[4. Route Unmapped] Could not resolve page route for '{requestedName}'.");
                ShowMessage($"Navigation target '{requestedName}' is not recognized.", "Navigation Error", DialogSeverity.Warning);
                return;
            }

            var viewModelType = route.ViewModelType;
            DiagnosticLogger.Log($"[4. Normalized route]: '{route.PageName}' | [6. Resolved ViewModel type]: '{viewModelType.FullName}'");

            object view;
            try
            {
                view = _views.CreateView(route.PageName);
                DiagnosticLogger.Log($"[8. View Creation Succeeded] View '{view.GetType().Name}' instantiated.");
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogException($"8. View Creation Failed for '{route.PageName}'", ex);
                ShowMessage($"Failed to instantiate View '{route.PageName}':\n{ex.Message}", "View Instantiation Error", DialogSeverity.Error);
                return;
            }

            object? vm = null;
            try
            {
                vm = _serviceProvider.GetService(viewModelType);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogException($"7. DI Resolution Exception for '{viewModelType.Name}'", ex);
            }

            if (vm != null)
            {
                DiagnosticLogger.Log($"[7. ViewModel resolved through DI]: '{viewModelType.Name}'");
                _views.AttachViewModel(view, vm);
            }
            else
            {
                DiagnosticLogger.Log($"[7. DI Resolution Failed] Could not resolve ViewModel '{viewModelType.Name}' from IServiceProvider.");
                ShowMessage($"Failed to resolve ViewModel '{viewModelType.Name}' from DI service provider.", "DI Error", DialogSeverity.Error);
                return;
            }

            DiagnosticLogger.Log($"[9. IPC Connection Attempted] IsConnected={_ipc.IsConnected}");
            // The page that is left stops polling and stops listening for language changes.
            if (CurrentViewModel is IDisposable disposableVm && !ReferenceEquals(CurrentViewModel, vm))
            {
                try { disposableVm.Dispose(); } catch { }
            }
            CurrentViewModel = vm;
            CurrentPage = view;
            CurrentPageName = route.PageName;
            DiagnosticLogger.Log($"[10. Navigation Complete] CurrentPage set to '{view.GetType().Name}' (CurrentPageName='{CurrentPageName}')");
        }
        catch (Exception ex)
        {
            DiagnosticLogger.LogException($"11-14. Global Navigation Exception for '{pageName}'", ex);
            ShowMessage($"Navigation Error to '{pageName}':\n{ex.Message}\n\nLog file: {DiagnosticLogger.LogFilePath}", "Navigation Failure", DialogSeverity.Error);
        }
    }
}
