namespace PrintPilotProxy.Core.Models;

/// <summary>
/// The configuration file exists but cannot be turned into a configuration (not JSON, not a JSON object, or values
/// of the wrong type). Distinct from I/O errors so the service can stay up, keep the proxy closed and let a valid
/// configuration be applied over the management channel, instead of guessing settings.
/// </summary>
public sealed class ConfigurationUnreadableException : Exception
{
    public ConfigurationUnreadableException(string filePath, string reason, Exception? innerException = null)
        : base($"The configuration file {filePath} cannot be read: {reason}", innerException)
    {
        FilePath = filePath;
        Reason = reason;
    }

    /// <summary>The file that could not be read.</summary>
    public string FilePath { get; }

    /// <summary>Why it could not be read (parser message).</summary>
    public string Reason { get; }
}
