using System;
using System.IO;
using PrintPilotProxy.Core.Interfaces;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>
/// File locations on Linux and macOS.
/// <list type="table">
///   <item><term>Linux</term><description>config <c>/etc/printpilotproxy/config.json</c>; state (instance id, backups,
///   secret key, engine files) <c>/var/lib/printpilotproxy</c>; logs <c>/var/log/printpilotproxy</c>. These are the
///   folders the shipped systemd unit creates (ConfigurationDirectory, StateDirectory, LogsDirectory).</description></item>
///   <item><term>macOS</term><description><c>/Library/Application Support/PrintPilotProxy</c> (config.json, and
///   <c>data</c>, <c>backups</c> below it) and <c>/Library/Logs/PrintPilotProxy</c>.</description></item>
///   <item><term>Override</term><description><c>PRINTPILOTPROXY_ROOT</c> puts everything under one folder with the
///   Windows layout (config.json, data, backups, logs, run), for tests and for running the service without root.</description></item>
/// </list>
/// Folders are created owner-and-group only (0750; backups 0700) and files holding secrets are 0600, the Unix
/// counterpart of <see cref="PrivateFileAcl"/>.
/// </summary>
public sealed class UnixPathProvider : IPlatformPathProvider
{
    /// <summary>Environment variable that moves every product folder under one root.</summary>
    public const string RootVariable = "PRINTPILOTPROXY_ROOT";

    public enum Layout
    {
        Linux,
        MacOS,
        /// <summary>Everything under one root (the override).</summary>
        SingleRoot
    }

    private readonly string _dataDirectory;

    public UnixPathProvider(Layout layout, string? root = null)
    {
        LayoutKind = layout;
        switch (layout)
        {
            case Layout.Linux:
                ConfigurationDirectory = "/etc/printpilotproxy";
                _dataDirectory = "/var/lib/printpilotproxy";
                BackupDirectory = "/var/lib/printpilotproxy/backups";
                LogDirectory = "/var/log/printpilotproxy";
                break;
            case Layout.MacOS:
                ConfigurationDirectory = "/Library/Application Support/PrintPilotProxy";
                _dataDirectory = "/Library/Application Support/PrintPilotProxy/data";
                BackupDirectory = "/Library/Application Support/PrintPilotProxy/backups";
                LogDirectory = "/Library/Logs/PrintPilotProxy";
                break;
            default:
                if (string.IsNullOrWhiteSpace(root))
                {
                    throw new ArgumentException("A root folder is required for the single-root layout.", nameof(root));
                }

                ConfigurationDirectory = root;
                _dataDirectory = Path.Combine(root, "data");
                BackupDirectory = Path.Combine(root, "backups");
                LogDirectory = Path.Combine(root, "logs");
                break;
        }
    }

    /// <summary>The provider for this machine: the root override if set, otherwise the platform layout.</summary>
    public static UnixPathProvider ForCurrentPlatform()
        => Create(Environment.GetEnvironmentVariable(RootVariable), OperatingSystem.IsMacOS());

    public static UnixPathProvider Create(string? rootOverride, bool isMacOS)
        => !string.IsNullOrWhiteSpace(rootOverride)
            ? new UnixPathProvider(Layout.SingleRoot, rootOverride)
            : new UnixPathProvider(isMacOS ? Layout.MacOS : Layout.Linux);

    public Layout LayoutKind { get; }
    public string ConfigurationDirectory { get; }
    public string LogDirectory { get; }
    public string DataDirectory => _dataDirectory;
    public string BackupDirectory { get; }
    public string ConfigurationFilePath => Join(ConfigurationDirectory, "config.json");

    /// <summary>The engine library's unused root certificate is runtime state, not configuration.</summary>
    public string EngineDirectory => _dataDirectory;

    /// <summary>The AES-GCM key that protects the upstream proxy password (0600).</summary>
    public string SecretKeyFilePath => Join(_dataDirectory, "secret.key");

    // The fixed layouts are Unix paths whatever OS evaluates them (tests run on Windows too); the root override uses
    // the OS separator because the root is a local path.
    private string Join(string folder, string name) => LayoutKind == Layout.SingleRoot ? Path.Combine(folder, name) : folder + "/" + name;

    public void EnsureDirectoriesExist()
    {
        UnixFilePermissions.EnsureDirectory(ConfigurationDirectory, UnixFilePermissions.SharedFolderMode);
        UnixFilePermissions.EnsureDirectory(DataDirectory, UnixFilePermissions.SharedFolderMode);
        UnixFilePermissions.EnsureDirectory(BackupDirectory, UnixFilePermissions.PrivateFolderMode);
        UnixFilePermissions.EnsureDirectory(LogDirectory, UnixFilePermissions.SharedFolderMode);

        // config.json holds the protected upstream password; group members read the configuration through the
        // management channel, not the file.
        UnixFilePermissions.RestrictFile(ConfigurationFilePath);
    }
}

/// <summary>Unix file modes for product files; every call is a no-op on Windows.</summary>
public static class UnixFilePermissions
{
    /// <summary>0600: owner read/write.</summary>
    public const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>0700: owner only.</summary>
    public const UnixFileMode PrivateFolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>0750: owner, and read for the service group (logs, state).</summary>
    public const UnixFileMode SharedFolderMode = PrivateFolderMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    /// <summary>Creates the folder with <paramref name="mode"/> if it is missing. An existing folder is left alone.</summary>
    public static void EnsureDirectory(string path, UnixFileMode mode)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, mode);
    }

    /// <summary>Sets 0600 on a file or 0700 on a folder. Returns false on Windows or when the file is missing.</summary>
    public static bool RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (Directory.Exists(path))
            {
                File.SetUnixFileMode(path, PrivateFolderMode);
                return true;
            }

            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, PrivateFileMode);
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Not the owner (a management tool run by a group member); the service sets the mode on its next write.
        }

        return false;
    }
}
