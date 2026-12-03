using System;
using System.Diagnostics;
using System.IO;

namespace PrintPilotProxy.App.Services;

/// <summary>Opens folders and web pages with the desktop's own handler.</summary>
public interface IShellService
{
    /// <summary>Opens a folder in the file manager. Throws when it cannot be started.</summary>
    void OpenFolder(string path);

}

/// <summary>
/// Explorer on Windows (as the WPF app always did), <c>open</c> on macOS and <c>xdg-open</c> on Linux desktops. Not tied
/// to a UI toolkit, so both management apps use this one implementation.
/// </summary>
public sealed class ShellService : IShellService
{
    public void OpenFolder(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException(path);
        }

        var program = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        var info = new ProcessStartInfo(program) { UseShellExecute = false };
        // ArgumentList quotes for us; a path with spaces stays one argument.
        info.ArgumentList.Add(Path.GetFullPath(path));
        Process.Start(info)?.Dispose();
    }
}
