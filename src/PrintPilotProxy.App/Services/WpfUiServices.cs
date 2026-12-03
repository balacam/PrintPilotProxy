using System.Windows;
using PrintPilotProxy.App.Views;
using Clipboard = System.Windows.Clipboard;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace PrintPilotProxy.App.Services;

public sealed class WpfPageViewFactory : IPageViewFactory
{
    public object CreateView(string pageName) => pageName switch
    {
        "Dashboard" => new DashboardPage(),
        "NetworkSettings" => new NetworkSettingsPage(),
        "AllowedClients" => new AllowedClientsPage(),
        "Firewall" => new FirewallPage(),
        "Service" => new ServicePage(),
        "Logs" => new LogsPage(),
        "Diagnostics" => new DiagnosticsPage(),
        "Security" => new SecurityPage(),
        "Language" => new LanguagePage(),
        "About" => new AboutPage(),
        _ => throw new ArgumentOutOfRangeException(nameof(pageName), pageName, null)
    };

    public void AttachViewModel(object view, object viewModel) =>
        ((FrameworkElement)view).DataContext = viewModel;
}

internal sealed class WpfDialogs : IDialogService
{
    public Task ShowMessageAsync(string title, string message, DialogSeverity severity)
    {
        var icon = severity switch
        {
            DialogSeverity.Error => MessageBoxImage.Error,
            DialogSeverity.Warning => MessageBoxImage.Warning,
            _ => MessageBoxImage.Information
        };
        MessageBox.Show(message, title, MessageBoxButton.OK, icon);
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string cancelLabel) =>
        Task.FromResult(MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes);
}

internal sealed class WpfClipboardService : IClipboardService
{
    public Task SetTextAsync(string text)
    {
        Clipboard.SetText(text);
        return Task.CompletedTask;
    }
}
