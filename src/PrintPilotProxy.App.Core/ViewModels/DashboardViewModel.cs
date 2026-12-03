using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.ViewModels;

public partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly IpcClientService _ipc;
    private readonly StatusPoller _poller;
    private readonly IDisposable _subscription;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onLanguageChanged;

    [ObservableProperty] private string _proxyState = "N/A";
    [ObservableProperty] private string _proxyStateRaw = "Stopped";
    [ObservableProperty] private string _proxyStateBrushKey = "WarningBrush";
    [ObservableProperty] private string _engineName = "N/A";
    [ObservableProperty] private string _engineVersion = "N/A";
    [ObservableProperty] private string _listeningAddress = "N/A";
    [ObservableProperty] private string _proxyPort = "N/A";
    [ObservableProperty] private string _uptimeString = "N/A";
    [ObservableProperty] private string _totalRequests = "N/A";
    [ObservableProperty] private string _totalErrors = "N/A";
    [ObservableProperty] private string _activeConnections = "N/A";
    [ObservableProperty] private string _accessMode = "N/A";
    [ObservableProperty] private string _allowedClientsCount = "N/A";
    [ObservableProperty] private string _allowedPorts = "N/A";
    [ObservableProperty] private bool _isLoading = false;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<ActivityLogEntry> RecentActivities { get; } = new();

    /// <summary>"Service not running", "permission denied", "retrying: reason" or a configuration error.</summary>
    public ServiceHealthViewModel Health { get; } = new();

    private bool _isRefreshing;

    public DashboardViewModel(IpcClientService ipc, StatusPoller poller)
    {
        _ipc = ipc;
        _poller = poller;
        _onLanguageChanged = (_, _) => { Health.Refresh(); _ = RefreshAsync(); };
        LocalizationService.Instance.PropertyChanged += _onLanguageChanged;
        // Status and configuration come from the shared poll (which also polls once now); only the recent requests,
        // which no other page shows, are fetched here.
        _subscription = _poller.Subscribe(ApplySnapshotAsync, includeConfiguration: true);
    }

    /// <summary>Asks the shared poller for a fresh snapshot; every page showing status is updated with it.</summary>
    [RelayCommand]
    private Task RefreshAsync() => _poller.RequestFreshAsync();

    private async Task ApplySnapshotAsync(StatusSnapshot snapshot)
    {
        if (_isRefreshing) return;
        _isRefreshing = true;

        try
        {
            IsLoading = true;
            StatusMessage = string.Empty;
            Health.Apply(snapshot);

            var status = snapshot.Status;
            if (status != null)
            {
                ProxyStateRaw = status.State.ToString();
                ProxyState = LogLocalizer.Localize(status.State.ToString());
                ProxyStateBrushKey = BrushForState(status.State);
                EngineName = status.EngineName;
                EngineVersion = status.EngineVersion;
                ListeningAddress = status.ListeningAddress ?? "N/A";
                ProxyPort = ExtractPort(status.ListeningAddress);
                TotalRequests = status.TotalRequests.ToString("N0");
                TotalErrors = status.TotalErrors.ToString("N0");
                ActiveConnections = status.ActiveConnections.ToString("N0");
                UptimeString = FormatUptime(status.Uptime);
            }
            else
            {
                ProxyStateRaw = "Stopped";
                ProxyState = LocalizationService.Instance["Dash.ServiceUnavailable"];
                ProxyStateBrushKey = "ErrorBrush";
                ListeningAddress = TotalRequests = TotalErrors = ActiveConnections = UptimeString = "N/A";
            }

            var config = snapshot.Configuration;
            if (config != null)
            {
                AccessMode = config.ClientAccess.Mode == ClientAccessMode.AllowAll 
                    ? LocalizationService.Instance["Net.ClientAccessAllowAll"]
                    : LocalizationService.Instance["Net.ClientAccessAllowList"];
                AllowedClientsCount = config.ClientAccess.Mode == ClientAccessMode.AllowAll
                    ? "∞"
                    : config.ClientAccess.AllowedClients.Count.ToString();
                AllowedPorts = config.Security.DestinationPortRestrictionsEnabled
                    ? string.Join(", ", config.Security.AllowedDestinationPorts)
                    : LocalizationService.Instance["Common.AllPorts"];
            }

            // Skipped while the service does not answer: the request would only wait out its connect timeout.
            var requests = status != null
                ? await _ipc.GetRecentRequestsAsync()
                : Array.Empty<ProxyRequestEntry>();
            RecentActivities.Clear();
            foreach (var r in requests)
            {
                RecentActivities.Add(new ActivityLogEntry
                {
                    Time        = r.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    ClientIp    = r.ClientIp,
                    Method      = r.Method,
                    Destination = r.Destination,
                    Status      = r.IsSuccess 
                        ? LocalizationService.Instance["Common.OK"] 
                        : (!string.IsNullOrEmpty(r.ErrorMessage) ? LogLocalizer.Localize(r.ErrorMessage) : LocalizationService.Instance["Common.Error"]),
                    StatusBrushKey = r.IsSuccess ? "SuccessBrush" : "ErrorBrush"
                });
            }
        }
        catch (Exception ex)
        {
            StatusMessage = LocalizationService.Instance.GetFormat("Dash.Msgs.LoadError", ex.Message);
        }
        finally
        {
            IsLoading = false;
            _isRefreshing = false;
        }
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    private static string BrushForState(PrintPilotProxy.Core.Models.ProxyState state) => state switch
    {
        PrintPilotProxy.Core.Models.ProxyState.Running  => "SuccessBrush",
        PrintPilotProxy.Core.Models.ProxyState.Stopped  => "ErrorBrush",
        PrintPilotProxy.Core.Models.ProxyState.Faulted  => "ErrorBrush",
        _                                               => "WarningBrush"
    };

    private static string ExtractPort(string? address)
    {
        if (string.IsNullOrEmpty(address)) return "N/A";
        var idx = address.LastIndexOf(':');
        return idx >= 0 ? address[(idx + 1)..] : "N/A";
    }

    private static string FormatUptime(TimeSpan? uptime)
    {
        if (!uptime.HasValue) return "N/A";
        var u = uptime.Value;
        return $"{(int)u.TotalHours:D2}:{u.Minutes:D2}:{u.Seconds:D2}";
    }

    public void Dispose()
    {
        _subscription.Dispose();
        LocalizationService.Instance.PropertyChanged -= _onLanguageChanged;
    }
}

public class ActivityLogEntry
{
    public string Time { get; set; } = string.Empty;
    public string ClientIp { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusBrushKey { get; set; } = "TextBrush";
}
