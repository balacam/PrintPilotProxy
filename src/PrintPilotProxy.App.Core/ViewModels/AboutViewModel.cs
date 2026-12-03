using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Infrastructure;

namespace PrintPilotProxy.App.ViewModels;

public partial class AboutViewModel : ObservableObject
{
    private readonly IClipboardService? _clipboard;
    private readonly IPlatformPathProvider _paths;
    private readonly IShellService _shell;

    [ObservableProperty]
    private string _appName = "PrintPilotProxy";

    [ObservableProperty]
    private string _version = "0.5.0";

    [ObservableProperty]
    private string _informationalVersion = "0.5.0";

    [ObservableProperty]
    private string _frameworkDescription = ".NET 10.0";

    [ObservableProperty]
    private string _osDescription = string.Empty;

    [ObservableProperty]
    private string _architecture = string.Empty;

    [ObservableProperty]
    private string _installPath = string.Empty;

    [ObservableProperty]
    private string _processId = string.Empty;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _statusIsError;

    public AboutViewModel(IClipboardService? clipboard = null, IPlatformPathProvider? paths = null,
        IShellService? shell = null)
    {
        _clipboard = clipboard;
        _paths = paths ?? InfrastructureServiceExtensions.CreatePathProvider();
        _shell = shell ?? new ShellService();
        InitializeSystemInformation();
    }

    private void InitializeSystemInformation()
    {
        var assembly = typeof(AboutViewModel).Assembly;
        var version = assembly.GetName().Version;
        Version = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.5.0";

        var infoVerAttr = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        InformationalVersion = infoVerAttr?.InformationalVersion ?? Version;

        FrameworkDescription = RuntimeInformation.FrameworkDescription;
        OsDescription = RuntimeInformation.OSDescription;
        Architecture = $"{RuntimeInformation.ProcessArchitecture} ({(Environment.Is64BitProcess ? "64-bit" : "32-bit")})";
        InstallPath = AppContext.BaseDirectory;
        ProcessId = Environment.ProcessId.ToString();
    }

    [RelayCommand]
    private async Task CopySystemInfoAsync()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Application: {AppName}");
            sb.AppendLine($"Version: {Version} ({InformationalVersion})");
            sb.AppendLine($"Runtime: {FrameworkDescription}");
            sb.AppendLine($"Operating System: {OsDescription}");
            sb.AppendLine($"Architecture: {Architecture}");
            sb.AppendLine($"Install Directory: {InstallPath}");
            sb.AppendLine($"Process ID: {ProcessId}");
            sb.AppendLine($"CLR Version: {Environment.Version}");

            if (_clipboard is null)
                throw new InvalidOperationException("No clipboard is available.");
            await _clipboard.SetTextAsync(sb.ToString());

            StatusIsError = false;
            StatusMessage = LocalizationService.Instance["About.SysInfoCopied"];

            await Task.Delay(3000);
            if (StatusMessage == LocalizationService.Instance["About.SysInfoCopied"])
            {
                StatusMessage = null;
            }
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenLogsDirectory() => OpenDirectory(_paths.LogDirectory);

    [RelayCommand]
    private void OpenConfigDirectory() => OpenDirectory(_paths.ConfigurationDirectory);

    private void OpenDirectory(string directory)
    {
        try
        {
            _shell.OpenFolder(directory);
            StatusMessage = null;
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusMessage = ex.Message;
        }
    }
}
