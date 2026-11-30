using System;
using System.Threading.Tasks;

namespace PrintPilotProxy.App.Services;

// The few things the shared view models need from a UI toolkit. Each management app implements them once: the WPF
// app with System.Windows, the desktop app with Avalonia. The view models never see either toolkit.

/// <summary>How a message is presented (icon and colour).</summary>
public enum DialogSeverity
{
    Information,
    Warning,
    Error
}

/// <summary>Message boxes and confirmations.</summary>
public interface IDialogService
{
    /// <summary>Shows a message with a single close button. Completes when it is closed (WPF: before it returns).</summary>
    Task ShowMessageAsync(string title, string message, DialogSeverity severity);

    /// <summary>Asks a yes/no question; true only when the operator chose <paramref name="confirmLabel"/>.</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string cancelLabel);
}

/// <summary>The system clipboard.</summary>
public interface IClipboardService
{
    Task SetTextAsync(string text);
}

/// <summary>
/// Creates the view of a page. The main view model decides which page and view model to show; the view itself is a
/// WPF UserControl or an Avalonia UserControl, which only the app knows how to create.
/// </summary>
public interface IPageViewFactory
{
    /// <summary>Creates the view for a canonical page name ("Dashboard", "NetworkSettings", ...). Throws if it cannot.</summary>
    object CreateView(string pageName);

    /// <summary>Connects the view to its view model (sets the data context).</summary>
    void AttachViewModel(object view, object viewModel);
}
