using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.ViewModels;

public partial class FirewallViewModel : ObservableObject, IDisposable
{
    private const int DiscoveryPort = 37421;
    private const string ClientNetworkPlaceholder = "'<client-network>'";

    private readonly IpcClientService _ipc;
    private readonly IClipboardService? _clipboard;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onLanguageChanged;

    [ObservableProperty] private string _ruleStatus = "Unknown";
    [ObservableProperty] private bool _ruleExists = false;
    [ObservableProperty] private string _ruleName = "N/A";
    [ObservableProperty] private string _rulePort = "N/A";
    [ObservableProperty] private string _ruleProtocol = "TCP";
    [ObservableProperty] private string _ruleDirection = "Inbound";
    [ObservableProperty] private string _ruleScope = "N/A";

    /// <summary>
    /// False when the service reported that it does not manage the operating-system firewall (Linux, macOS). The page
    /// then explains the manual steps instead of offering create/remove. A Windows service, and an older service,
    /// report nothing, which means managed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotManaged))]
    private bool _isManaged = OperatingSystem.IsWindows();

    [ObservableProperty] private string _notManagedText = string.Empty;

    /// <summary>Example commands for ufw and firewalld with this listener port and the allowed client networks.</summary>
    [ObservableProperty] private string _manualCommands = string.Empty;

    [ObservableProperty] private bool _isBusy = false;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _statusIsError = false;

    public bool IsNotManaged => !IsManaged;

    public FirewallViewModel(IpcClientService ipc, IClipboardService? clipboard = null)
    {
        _ipc = ipc;
        _clipboard = clipboard;
        _onLanguageChanged = (_, _) => _ = LoadAsync();
        LocalizationService.Instance.PropertyChanged += _onLanguageChanged;
        _ = LoadAsync();
    }

    /// <summary>Stops reloading on language changes once the page is left (the main view model disposes it).</summary>
    public void Dispose() => LocalizationService.Instance.PropertyChanged -= _onLanguageChanged;

    [RelayCommand]
    private async Task LoadAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;

            var config = await _ipc.GetConfigurationAsync();
            if (config != null)
            {
                RuleName = FirewallRuleNames.ManagedRule;
                RulePort = config.Listener.Port.ToString();
            }

            var status = await _ipc.GetFirewallStatusAsync();
            if (status != null)
            {
                IsManaged = status.Managed != false;
                RuleExists = status.RuleExists;
                RuleStatus = !IsManaged
                    ? LocalizationService.Instance["Fw.NotManagedBadge"]
                    : status.RuleExists ? LocalizationService.Instance["Fw.RuleExists"] : LocalizationService.Instance["Fw.RuleNotFound"];

                if (!IsManaged)
                {
                    var port = config?.Listener.Port ?? 3128;
                    NotManagedText = LocalizationService.Instance.GetFormat("Fw.NotManagedText", port, DiscoveryPort);
                    if (OperatingSystem.IsLinux())
                        ManualCommands = BuildManualCommands(port, config);
                }

                if (status.CurrentRule != null)
                {
                    RuleName = status.CurrentRule.Name;
                    RuleProtocol = status.CurrentRule.Protocol;
                    RuleDirection = status.CurrentRule.Direction;
                    RulePort = string.Equals(status.CurrentRule.Protocol, "Any", StringComparison.OrdinalIgnoreCase) || status.CurrentRule.Port == 0
                        ? LocalizationService.Instance["Common.All"] ?? "Any"
                        : status.CurrentRule.Port.ToString();
                    RuleScope = status.CurrentRule.LocalAddresses.Count > 0
                        ? string.Join(", ", status.CurrentRule.LocalAddresses)
                        : LocalizationService.Instance["Common.All"];
                }
            }
            else
            {
                RuleStatus = LocalizationService.Instance["Fw.ServiceUnavailable"];
            }
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Fw.Msgs.LoadError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyRuleAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;
            var (success, message) = await _ipc.ApplyFirewallRuleAsync();
            SetStatus(success ? LocalizationService.Instance["Fw.Msgs.Applied"] : LocalizationService.Instance.GetFormat("Fw.Msgs.Failed", message), !success);
            if (success) await LoadAsync();
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Fw.Msgs.Error", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RemoveRuleAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;
            var (success, message) = await _ipc.RemoveFirewallRuleAsync();
            SetStatus(success ? LocalizationService.Instance["Fw.Msgs.Removed"] : LocalizationService.Instance.GetFormat("Fw.Msgs.Failed", message), !success);
            if (success) await LoadAsync();
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Fw.Msgs.Error", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyManualCommandsAsync()
    {
        if (string.IsNullOrEmpty(ManualCommands))
        {
            return;
        }

        try
        {
            if (_clipboard is null)
            {
                throw new InvalidOperationException("No clipboard is available.");
            }

            await _clipboard.SetTextAsync(ManualCommands);
            SetStatus(LocalizationService.Instance["Fw.Msgs.CommandsCopied"], isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Logs.Msgs.CopyFailed", ex.Message), isError: true);
        }
    }

    /// <summary>
    /// The commands docs/LINUX.md lists, filled in with this listener port and the enabled allowed clients (or a
    /// placeholder in allow-all mode). Shell commands are not translated.
    /// </summary>
    internal static string BuildManualCommands(int listenerPort, ProxyConfiguration? config)
    {
        var sources = config?.ClientAccess.Mode == ClientAccessMode.AllowList
            ? config.ClientAccess.AllowedClients.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.IpOrCidr))
                .Select(c => c.IpOrCidr.Trim())
                .Where(source => source.All(c => char.IsAsciiHexDigit(c) || c is '.' or ':' or '/'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        if (sources.Count == 0)
        {
            sources.Add(ClientNetworkPlaceholder);
        }

        var sb = new StringBuilder();
        sb.AppendLine("# ufw (Ubuntu, Debian)");
        foreach (var source in sources)
        {
            sb.AppendLine($"sudo ufw allow from {source} to any port {listenerPort} proto tcp");
            sb.AppendLine($"sudo ufw allow from {source} to any port {DiscoveryPort} proto udp");
        }

        sb.AppendLine();
        sb.AppendLine("# firewalld (RHEL, Rocky, Alma, Fedora, SUSE)");
        sb.AppendLine("sudo firewall-cmd --permanent --new-zone=printpilot");
        foreach (var source in sources)
        {
            sb.AppendLine($"sudo firewall-cmd --permanent --zone=printpilot --add-source={source}");
        }

        sb.AppendLine($"sudo firewall-cmd --permanent --zone=printpilot --add-port={listenerPort}/tcp --add-port={DiscoveryPort}/udp");
        sb.Append("sudo firewall-cmd --reload");
        return sb.ToString();
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}
