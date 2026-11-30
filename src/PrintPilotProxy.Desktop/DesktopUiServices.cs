using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PrintPilotProxy.App.Services;

namespace PrintPilotProxy.Desktop;

internal sealed class DesktopPollingTimer : IPollingTimer
{
    private readonly DispatcherTimer _timer = new();

    public TimeSpan Interval
    {
        get => _timer.Interval;
        set => _timer.Interval = value;
    }

    public event EventHandler? Tick
    {
        add => _timer.Tick += value;
        remove => _timer.Tick -= value;
    }

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public void Dispose() => _timer.Stop();
}

internal sealed class DesktopUiServices(IClassicDesktopStyleApplicationLifetime desktop)
    : IDialogService, IClipboardService
{
    public async Task SetTextAsync(string text)
    {
        var clipboard = desktop.MainWindow?.Clipboard
            ?? throw new InvalidOperationException("The desktop clipboard is unavailable.");
        await clipboard.SetTextAsync(text);
    }

    public Task ShowMessageAsync(string title, string message, DialogSeverity severity) =>
        ShowDialogAsync(title, message, "Common.OK", null);

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string cancelLabel) =>
        ShowDialogAsync(title, message, confirmLabel, cancelLabel, localize: false);

    private Task<bool> ShowDialogAsync(string title, string message, string acceptLabel, string? cancelLabel,
        bool localize = true)
    {
        if (desktop.MainWindow is not { IsVisible: true } owner)
            return Task.FromResult(false);

        var dialog = new Window
        {
            Title = title,
            Width = 490,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var accept = new Button { Content = localize ? DesktopControls.Translate(acceptLabel) : acceptLabel };
        accept.Click += (_, _) => dialog.Close(true);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8 };
        if (cancelLabel is not null)
        {
            var cancel = new Button { Content = cancelLabel, IsDefault = true, IsCancel = true };
            cancel.Click += (_, _) => dialog.Close(false);
            actions.Children.Add(cancel);
        }
        else
        {
            accept.IsDefault = true;
            accept.IsCancel = true;
        }
        actions.Children.Add(accept);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 20,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 260,
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
                },
                actions
            }
        };
        return dialog.ShowDialog<bool>(owner);
    }
}
