using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.ViewModels;

public partial class SecurityViewModel : ObservableObject, IDisposable
{
    private readonly IpcClientService _ipc;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onLanguageChanged;
    private readonly EventHandler? _onHostsApplied;

    public ObservableCollection<SecurityCheckItem> Checks { get; } = new();

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _overallStatus = string.Empty;
    [ObservableProperty] private string _overallStatusBrushKey = "TextBrush";

    /// <summary>The destination host allow list editor; null in the WPF app, which registers none.</summary>
    public DestinationHostsViewModel? DestinationHosts { get; }

    public SecurityViewModel(IpcClientService ipc, DestinationHostsViewModel? destinationHosts = null)
    {
        _ipc = ipc;
        DestinationHosts = destinationHosts;
        _onLanguageChanged = (_, _) => _ = RunAuditAsync();
        LocalizationService.Instance.PropertyChanged += _onLanguageChanged;
        if (destinationHosts is not null)
        {
            // The audit includes a destination host check (SEC008); run it again after a change.
            _onHostsApplied = (_, _) => _ = RunAuditAsync();
            destinationHosts.Applied += _onHostsApplied;
        }

        _ = RunAuditAsync();
    }

    /// <summary>Stops re-running the audit on language changes once the page is left (the main view model disposes it).</summary>
    public void Dispose()
    {
        LocalizationService.Instance.PropertyChanged -= _onLanguageChanged;
        if (DestinationHosts is not null && _onHostsApplied is not null)
        {
            DestinationHosts.Applied -= _onHostsApplied;
        }
    }

    [RelayCommand]
    private async Task RunAuditAsync()
    {
        try
        {
            IsBusy = true;
            Checks.Clear();
            OverallStatus = LocalizationService.Instance["Sec.Description"];
            OverallStatusBrushKey = "WarningBrush";

            var audit = await _ipc.GetSecurityAuditAsync();
            if (audit == null)
            {
                OverallStatus = LocalizationService.Instance["Sec.Msgs.AuditFailed"];
                OverallStatusBrushKey = "ErrorBrush";
                return;
            }

            foreach (var check in audit.Checks)
            {
                var pascalId = check.Id.Length >= 4
                    ? char.ToUpper(check.Id[0]) + check.Id[1..3].ToLower() + check.Id[3..]
                    : check.Id;

                var nameKey = $"Sec.Check.{pascalId}.Name";
                var localizedName = LocalizationService.Instance[nameKey];
                if (localizedName == nameKey) localizedName = check.Name;

                var descKey = $"Sec.Check.{pascalId}.Desc";
                var localizedDesc = LocalizationService.Instance[descKey];
                if (localizedDesc == descKey) localizedDesc = check.Description;

                Checks.Add(new SecurityCheckItem
                {
                    Id = check.Id,
                    Name = localizedName,
                    Description = localizedDesc,
                    Passed = check.Passed,
                    Level = check.Level,
                    LevelLabel = check.Level switch
                    {
                        SecurityLevel.Secure  => LocalizationService.Instance["Sec.Level.Secure"],
                        SecurityLevel.Info    => LocalizationService.Instance["Sec.Level.Info"],
                        SecurityLevel.Warning => LocalizationService.Instance["Sec.Level.Warning"],
                        SecurityLevel.Critical => LocalizationService.Instance["Sec.Level.Critical"],
                        _ => check.Level.ToString()
                    },
                    LevelBrushKey = check.Level switch
                    {
                        SecurityLevel.Secure  => "SuccessBrush",
                        SecurityLevel.Info    => "InfoBrush",
                        SecurityLevel.Warning => "WarningBrush",
                        SecurityLevel.Critical => "ErrorBrush",
                        _ => "TextBrush"
                    },
                    Message = check.Message.StartsWith("Sec.Check.") 
                        ? LocalizationService.Instance.GetFormat(check.Message, (object[])check.MessageArgs)
                        : check.Message,
                    Remediation = !string.IsNullOrEmpty(check.Remediation) && check.Remediation.StartsWith("Sec.Check.")
                        ? LocalizationService.Instance[check.Remediation]
                        : (check.Remediation ?? string.Empty)
                });
            }

            OverallStatus = audit.OverallLevel switch
            {
                SecurityLevel.Secure  => LocalizationService.Instance.GetFormat("Sec.Overall", LocalizationService.Instance["Sec.Level.Secure"]),
                SecurityLevel.Info    => LocalizationService.Instance.GetFormat("Sec.Overall", LocalizationService.Instance["Sec.Level.Info"]),
                SecurityLevel.Warning => LocalizationService.Instance.GetFormat("Sec.Overall", LocalizationService.Instance["Sec.Level.Warning"]),
                SecurityLevel.Critical => LocalizationService.Instance.GetFormat("Sec.Overall", LocalizationService.Instance["Sec.Level.Critical"]),
                _ => string.Empty
            };
            OverallStatusBrushKey = audit.OverallLevel switch
            {
                SecurityLevel.Secure  => "SuccessBrush",
                SecurityLevel.Info    => "InfoBrush",
                SecurityLevel.Warning => "WarningBrush",
                SecurityLevel.Critical => "ErrorBrush",
                _ => "TextBrush"
            };
        }
        catch (Exception)
        {
            OverallStatus = LocalizationService.Instance.GetFormat("Sec.Msgs.AuditFailed");
            OverallStatusBrushKey = "ErrorBrush";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public class SecurityCheckItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public SecurityLevel Level { get; set; }
    public string LevelLabel { get; set; } = string.Empty;
    public string LevelBrushKey { get; set; } = "TextBrush";
    public string Message { get; set; } = string.Empty;
    public string Remediation { get; set; } = string.Empty;
}
