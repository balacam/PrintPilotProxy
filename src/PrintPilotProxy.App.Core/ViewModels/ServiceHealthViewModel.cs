using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.App.ViewModels;

/// <summary>What is wrong with the service, if anything, in the order an operator has to fix it.</summary>
public enum ServiceHealthKind
{
    /// <summary>No poll has finished yet.</summary>
    Unknown,

    /// <summary>The service answers and the proxy is where the operator wants it.</summary>
    Healthy,

    /// <summary>Nothing answers on the management channel.</summary>
    NotReachable,

    /// <summary>The channel is there, but this account may not use it.</summary>
    PermissionDenied,

    /// <summary>config.json cannot be read; the proxy stays stopped until a valid configuration is applied.</summary>
    ConfigurationError,

    /// <summary>The proxy should run but does not; the service keeps retrying the start.</summary>
    Retrying
}

/// <summary>
/// Turns one status snapshot into the banner the desktop app shows on the dashboard, the service page and the status
/// bar: "service not running", "permission denied", "configuration error" or "retrying: reason". The WPF app does not
/// show it; computing it costs no request, it only reads the snapshot the pages already receive.
/// </summary>
public partial class ServiceHealthViewModel : ObservableObject
{
    private StatusSnapshot? _last;

    [ObservableProperty] private ServiceHealthKind _kind = ServiceHealthKind.Unknown;
    [ObservableProperty] private bool _hasIssue;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _text = string.Empty;

    /// <summary>Re-renders the last snapshot (after a language change).</summary>
    public void Refresh()
    {
        if (_last is not null)
        {
            Apply(_last);
        }
    }

    public void Apply(StatusSnapshot snapshot)
    {
        _last = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        var loc = LocalizationService.Instance;
        var status = snapshot.Status;

        if (status is null)
        {
            if (snapshot.ConnectionState == ServiceConnectionState.PermissionDenied)
            {
                Set(ServiceHealthKind.PermissionDenied, true, loc["Conn.PermissionDenied"], loc["Conn.PermissionDeniedText"]);
            }
            else
            {
                Set(ServiceHealthKind.NotReachable, true, loc["Conn.NotRunning"], loc["Conn.NotRunningText"]);
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(status.ConfigurationError))
        {
            Set(ServiceHealthKind.ConfigurationError, true, loc["Conn.ConfigError"],
                loc.GetFormat("Conn.ConfigErrorText", status.ConfigurationError));
            return;
        }

        if (status.StartRetryPending == true)
        {
            var reason = string.IsNullOrWhiteSpace(status.LastStartError)
                ? loc["Common.Unknown"]
                : LogLocalizer.Localize(status.LastStartError);
            var next = status.NextStartAttempt is { } due
                ? due.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : loc["Conn.NextAttemptSoon"];
            Set(ServiceHealthKind.Retrying, false, loc["Conn.Retrying"],
                loc.GetFormat("Conn.RetryingText", status.FailedStartAttempts ?? 0, reason, next));
            return;
        }

        Set(ServiceHealthKind.Healthy, false, string.Empty, string.Empty);
    }

    private void Set(ServiceHealthKind kind, bool isError, string title, string text)
    {
        Kind = kind;
        IsError = isError;
        Title = title;
        Text = text;
        HasIssue = kind is not (ServiceHealthKind.Healthy or ServiceHealthKind.Unknown);
    }
}
