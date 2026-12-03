using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using PrintPilotProxy.Core.Interfaces;

namespace PrintPilotProxy.Infrastructure.Platform
{
    public class WindowsPathProvider : IPlatformPathProvider
    {
        /// <summary>
        /// The product folder under CommonApplicationData (<c>C:\ProgramData\PrintPilotProxy</c> on a standard
        /// install). The MSI creates the same folder from <c>CommonAppDataFolder</c>, so both always agree.
        /// </summary>
        public static string DefaultBaseDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "PrintPilotProxy");

        private readonly string _baseDir;

        public WindowsPathProvider() : this(DefaultBaseDirectory)
        {
        }

        /// <summary>Uses another root, so tests can keep every product file inside a temporary folder.</summary>
        public WindowsPathProvider(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                throw new ArgumentException("A base directory is required.", nameof(baseDirectory));
            }

            _baseDir = baseDirectory;
        }

        public string ConfigurationDirectory => _baseDir;
        public string LogDirectory => Path.Combine(_baseDir, "logs");
        public string DataDirectory => Path.Combine(_baseDir, "data");
        public string BackupDirectory => Path.Combine(_baseDir, "backups");
        public string ConfigurationFilePath => Path.Combine(ConfigurationDirectory, "config.json");

        public void EnsureDirectoriesExist()
        {
            EnsureDirectoryWithPermissions(ConfigurationDirectory);
            EnsureDirectoryWithPermissions(LogDirectory);
            EnsureDirectoryWithPermissions(DataDirectory);
            if (!Directory.Exists(BackupDirectory))
            {
                Directory.CreateDirectory(BackupDirectory);
            }

            EnsureFileNotReadOnly(ConfigurationFilePath);
            EnsureSecretsPrivate();
        }

        private static int _secretsRestricted;

        /// <summary>
        /// The configuration file and the backup folder hold the protected upstream password. Once per process they are
        /// limited to SYSTEM and Administrators, which also removes any legacy broad grant on them.
        /// </summary>
        private void EnsureSecretsPrivate()
        {
            if (System.Threading.Interlocked.Exchange(ref _secretsRestricted, 1) == 1)
            {
                return;
            }

            PrivateFileAcl.Apply(BackupDirectory);
            PrivateFileAcl.Apply(ConfigurationFilePath);
        }

        private static void EnsureDirectoryWithPermissions(string path)
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var directoryInfo = new DirectoryInfo(path);
                    var directorySecurity = directoryInfo.GetAccessControl();

                    var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                    var rule = new FileSystemAccessRule(
                        usersSid,
                        FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow);

                    // Replace the broad legacy Users rule; the service writes via SYSTEM/admin rights.
                    directorySecurity.SetAccessRule(rule);
                    directoryInfo.SetAccessControl(directorySecurity);
                }
                catch
                {
                    // Ignore ACL setting errors if process lacks permission to modify security descriptor
                }
            }
        }

        private static void EnsureFileNotReadOnly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                    }
                }
            }
            catch
            {
                // Best-effort attribute clearance
            }
        }
    }
}
