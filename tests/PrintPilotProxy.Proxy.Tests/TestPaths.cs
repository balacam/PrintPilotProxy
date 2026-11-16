using System;
using System.IO;
using PrintPilotProxy.Core.Interfaces;

namespace PrintPilotProxy.Proxy.Tests;

/// <summary>
/// A path provider rooted in a per-run temporary folder. The engine writes its root certificate file on every start;
/// without this the tests would create C:\ProgramData\PrintPilotProxy on the machine running them.
/// </summary>
internal sealed class TestPaths : IPlatformPathProvider
{
    public static TestPaths Provider { get; } = new();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Proxy.Tests", Guid.NewGuid().ToString("N"));

    private TestPaths()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        };
    }

    public string ConfigurationDirectory => _root;
    public string LogDirectory => Path.Combine(_root, "logs");
    public string DataDirectory => Path.Combine(_root, "data");
    public string BackupDirectory => Path.Combine(_root, "backups");
    public string ConfigurationFilePath => Path.Combine(_root, "config.json");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(BackupDirectory);
    }
}
