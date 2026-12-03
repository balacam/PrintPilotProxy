using System;
using System.IO;
using System.Text;

namespace PrintPilotProxy.App.Services;

/// <summary>
/// Persistent diagnostic logger recording GUI navigation, View/ViewModel creation,
/// DI resolution, XAML parsing line numbers, and IPC initialization events to ProgramData log files.
/// </summary>
public static class DiagnosticLogger
{
    private const string LogFileName = "app_navigation_debug.log";
    private static readonly object _lock = new();
    private static string? _logFilePath;
    private static string? _logDirectoryOverride;

    /// <summary>
    /// Extra lines for a toolkit-specific exception (the WPF app adds XAML line numbers of a XamlParseException). The
    /// logger itself knows no UI toolkit.
    /// </summary>
    public static Func<Exception, string?>? ExceptionDetails { get; set; }

    /// <summary>
    /// Sends the log to another folder. Tests call this before anything logs, so a test run never creates the
    /// product's ProgramData folder. The WPF app never calls it; the desktop app sends its log to a per-user folder,
    /// because on Linux and macOS the service's log folder is not writable for the person running the app.
    /// </summary>
    public static void UseLogDirectory(string directory)
    {
        lock (_lock)
        {
            _logDirectoryOverride = directory;
            _logFilePath = null;
        }
    }

    public static string LogFilePath
    {
        get
        {
            lock (_lock)
            {
                if (_logFilePath == null)
                {
                    // The platform's log folder (C:\ProgramData\PrintPilotProxy\logs on Windows, as before).
                    var dir = _logDirectoryOverride
                              ?? PrintPilotProxy.Infrastructure.InfrastructureServiceExtensions.CreatePathProvider().LogDirectory;
                    if (!Directory.Exists(dir))
                    {
                        try { Directory.CreateDirectory(dir); } catch { }
                    }
                    _logFilePath = Path.Combine(dir, LogFileName);
                }
                return _logFilePath;
            }
        }
    }

    public static void Log(string message)
    {
        var line = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fffZ}] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        Console.WriteLine(line);

        lock (_lock)
        {
            try
            {
                File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                try
                {
                    var fallback = Path.Combine(Path.GetTempPath(), "PrintPilotProxy_nav.log");
                    File.AppendAllText(fallback, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }
    }

    public static void LogException(string context, Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"EXCEPTION in [{context}]:");
        sb.AppendLine($"  Type: {ex.GetType().FullName}");
        sb.AppendLine($"  Message: {ex.Message}");

        var baseEx = ex.GetBaseException();
        if (baseEx != null && baseEx != ex)
        {
            sb.AppendLine($"  BaseExceptionType: {baseEx.GetType().FullName}");
            sb.AppendLine($"  BaseExceptionMessage: {baseEx.Message}");
        }

        AppendDetails(sb, ex, "  ");

        if (ex.InnerException != null)
        {
            sb.AppendLine($"  InnerType: {ex.InnerException.GetType().FullName}");
            sb.AppendLine($"  InnerMessage: {ex.InnerException.Message}");
            AppendDetails(sb, ex.InnerException, "  Inner");
        }

        sb.AppendLine($"  StackTrace:\n{ex.StackTrace}");
        Log(sb.ToString());
    }

    private static void AppendDetails(StringBuilder sb, Exception ex, string prefix)
    {
        string? details;
        try
        {
            details = ExceptionDetails?.Invoke(ex);
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(details))
        {
            return;
        }

        foreach (var line in details.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            sb.AppendLine(prefix + line.TrimEnd('\r'));
        }
    }
}
