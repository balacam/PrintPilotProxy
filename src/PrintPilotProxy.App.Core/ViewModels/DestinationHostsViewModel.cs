using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.App.ViewModels;

/// <summary>
/// Editor for the destination host allow list (<c>Security.DestinationHostRestrictionsEnabled</c> and
/// <c>Security.AllowedDestinationHosts</c>, PX-05): exact names, <c>*.domain</c> wildcards, IP addresses and CIDR
/// ranges, matched on the host the client asks for. Shown on the desktop app's Security page; the WPF app has no UI
/// for it (its pages send the list back unchanged).
/// </summary>
public partial class DestinationHostsViewModel : ObservableObject
{
    private readonly IpcClientService _ipc;

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private string _newHost = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isLoaded;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _statusIsError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyWarning))]
    private int _hostCount;

    public ObservableCollection<string> Hosts { get; } = new();

    /// <summary>On with no entries refuses every tunnel; the validator rejects it, so the page warns before Apply.</summary>
    public bool ShowEmptyWarning => IsEnabled && HostCount == 0;

    /// <summary>Raised after the service accepted a change, so the security audit can run again.</summary>
    public event EventHandler? Applied;

    public DestinationHostsViewModel(IpcClientService ipc)
    {
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        Hosts.CollectionChanged += (_, _) => HostCount = Hosts.Count;
        _ = LoadAsync();
    }

    partial void OnIsEnabledChanged(bool value) => OnPropertyChanged(nameof(ShowEmptyWarning));

    [RelayCommand]
    private async Task LoadAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;
            var config = await _ipc.GetConfigurationAsync();
            if (config is null)
            {
                IsLoaded = false;
                SetStatus(LocalizationService.Instance["Net.Msgs.LoadFailed"], isError: true);
                return;
            }

            IsEnabled = config.Security.DestinationHostRestrictionsEnabled;
            Hosts.Clear();
            foreach (var host in config.Security.AllowedDestinationHosts ?? new())
            {
                Hosts.Add(host);
            }

            IsLoaded = true;
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.LoadError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void AddHost()
    {
        var entry = (NewHost ?? string.Empty).Trim();
        if (entry.Length == 0)
        {
            return;
        }

        if (!DestinationHostRule.TryCreate(entry, out _, out var error))
        {
            SetStatus(LocalizationService.Instance.GetFormat("Sec.Hosts.Msgs.Invalid", entry, error ?? string.Empty), isError: true);
            return;
        }

        if (Hosts.Any(h => string.Equals(h, entry, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus(LocalizationService.Instance.GetFormat("Sec.Hosts.Msgs.Duplicate", entry), isError: true);
            return;
        }

        Hosts.Add(entry);
        NewHost = string.Empty;
        StatusMessage = string.Empty;
    }

    [RelayCommand]
    private void RemoveHost(string? host)
    {
        if (host is not null && Hosts.Remove(host))
        {
            StatusMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (IsEnabled && Hosts.Count == 0)
        {
            SetStatus(LocalizationService.Instance["Sec.Hosts.Msgs.EmptyList"], isError: true);
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;

            // The whole configuration is read again and sent back, so settings of other pages are kept.
            var config = await _ipc.GetConfigurationAsync();
            if (config is null)
            {
                SetStatus(LocalizationService.Instance["Net.Msgs.ReadConfigFailed"], isError: true);
                return;
            }

            config.Security.DestinationHostRestrictionsEnabled = IsEnabled;
            config.Security.AllowedDestinationHosts = Hosts.ToList();
            config.LastModified = DateTimeOffset.UtcNow;

            var errors = ConfigurationValidator.Validate(config);
            if (errors.Count > 0)
            {
                SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.ApplyFailed", string.Join(" ", errors)), isError: true);
                return;
            }

            var (success, message) = await _ipc.UpdateConfigurationAsync(config);
            if (success)
            {
                SetStatus(LocalizationService.Instance["Sec.Hosts.Msgs.Saved"], isError: false);
                Applied?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.ApplyFailed", message), isError: true);
            }
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.UnexpectedError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}
