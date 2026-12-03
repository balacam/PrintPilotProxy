using System;
using System.IO;
using System.Runtime.CompilerServices;
using PrintPilotProxy.App.Services;

namespace PrintPilotProxy.App.Tests;

/// <summary>
/// Runs once when the test assembly loads, before any test. Navigation tests make the app write its diagnostic log;
/// without this the log would go to the real C:\ProgramData\PrintPilotProxy folder of the machine running the tests.
/// </summary>
internal static class TestEnvironment
{
    public static string RootDirectory { get; } = Path.Combine(
        Path.GetTempPath(), "PrintPilotProxy.App.Tests", Guid.NewGuid().ToString("N"));

    // CA2255 targets reusable libraries; a test assembly is exactly where an assembly-wide setup hook belongs.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        DiagnosticLogger.UseLogDirectory(Path.Combine(RootDirectory, "logs"));
    }
}
