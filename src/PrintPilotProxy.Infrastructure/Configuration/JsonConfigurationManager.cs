using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Infrastructure.Configuration
{
    public class JsonConfigurationManager : IConfigurationManager
    {
        private readonly IPlatformPathProvider _pathProvider;
        private readonly ILogger<JsonConfigurationManager> _logger;
        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);
        private readonly JsonSerializerOptions _jsonOptions;
        // Reason of the last unreadable-file error that was logged (accessed under _semaphore).
        private string? _lastUnreadableReason;
        // File and reason of the last PX-03 fail-closed warning that was logged (accessed under _semaphore).
        private string? _lastFailClosedWarning;

        public JsonConfigurationManager(
            IPlatformPathProvider pathProvider,
            ILogger<JsonConfigurationManager>? logger = null)
        {
            _pathProvider = pathProvider;
            _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<JsonConfigurationManager>.Instance;
            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };
        }

        // Reads accept both numbers and names for enums (the documentation uses names); writes keep the existing numeric form.
        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) }
        };

        /// <summary>Parses the file text; anything that is not a JSON object is reported as an unreadable file.</summary>
        private static JsonDocument ParseDocument(string json, string sourcePath)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw new ConfigurationUnreadableException(sourcePath, ex.Message, ex);
            }

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                var kind = document.RootElement.ValueKind;
                document.Dispose();
                throw new ConfigurationUnreadableException(sourcePath, $"the file holds a JSON {kind.ToString().ToLowerInvariant()}, not an object");
            }

            return document;
        }

        /// <summary>
        /// Turns file text into a configuration: missing sections get their defaults, except that access control fails
        /// closed (PX-03). Used for config.json, backups being restored and imported files alike, because each of them
        /// can end up as the live configuration.
        /// </summary>
        private ProxyConfiguration Deserialize(string json, JsonElement root, string sourcePath)
        {
            ProxyConfiguration config;
            try
            {
                config = JsonSerializer.Deserialize<ProxyConfiguration>(json, ReadOptions)
                         ?? throw new ConfigurationUnreadableException(sourcePath, "the file holds no configuration");
            }
            catch (JsonException ex)
            {
                throw new ConfigurationUnreadableException(sourcePath, ex.Message, ex);
            }

            NormalizeMissingSections(config);
            ApplyFailClosedClientAccess(root, config, sourcePath);
            return config;
        }

        private ProxyConfiguration Deserialize(string json, string sourcePath)
        {
            using var document = ParseDocument(json, sourcePath);
            return Deserialize(json, document.RootElement, sourcePath);
        }

        /// <summary>
        /// PX-03: the model's default client access mode is AllowAll, so a file that lost its <c>clientAccess</c>
        /// section, or its <c>mode</c>, would otherwise open the proxy to every client. Such a file is loaded as
        /// AllowList instead, keeping whatever allowed clients it does list. A file that states AllowAll keeps it.
        /// The check looks at the same property names the deserializer reads (camelCase, case-sensitive), so it agrees
        /// with what was actually read.
        /// </summary>
        private void ApplyFailClosedClientAccess(JsonElement root, ProxyConfiguration config, string sourcePath)
        {
            string? reason = null;
            if (!root.TryGetProperty("clientAccess", out var clientAccess) || clientAccess.ValueKind == JsonValueKind.Null)
            {
                reason = "has no clientAccess section";
            }
            else if (clientAccess.ValueKind == JsonValueKind.Object && !clientAccess.TryGetProperty("mode", out _))
            {
                reason = "has a clientAccess section without a mode";
            }

            if (reason is null)
            {
                if (string.Equals(sourcePath, _pathProvider.ConfigurationFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    _lastFailClosedWarning = null;
                }

                return;
            }

            config.ClientAccess.Mode = ClientAccessMode.AllowList;

            // config.json is loaded every few seconds while the management app is open; say it once per file and reason.
            var key = sourcePath + "|" + reason;
            if (string.Equals(_lastFailClosedWarning, key, StringComparison.Ordinal))
            {
                return;
            }

            _lastFailClosedWarning = key;
            _logger.LogWarning(
                "The configuration file {Path} {Reason}. Client access is treated as AllowList (deny by default) with the {Count} allowed client entries it lists," +
                "instead of the AllowAll default. Set clientAccess.mode explicitly (AllowList or AllowAll) to make this choice yourself.",
                sourcePath, reason, config.ClientAccess.AllowedClients.Count);
        }

        private static void NormalizeMissingSections(ProxyConfiguration config)
        {
            config.Listener ??= new ListenerSettings();
            config.UpstreamProxy ??= new UpstreamProxySettings();
            config.ClientAccess ??= new ClientAccessSettings();
            config.ClientAccess.AllowedClients ??= new List<AllowedClient>();
            config.Security ??= new SecuritySettings();
            config.Security.AllowedDestinationPorts ??= new List<int>();
            config.Logging ??= new LoggingSettings();
            config.Service ??= new ServiceSettings();
            config.Firewall ??= new FirewallSettings();
            config.Language ??= new LanguageSettings();
        }

        public async Task<ProxyConfiguration> LoadAsync(CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                string filePath = _pathProvider.ConfigurationFilePath;
                if (!File.Exists(filePath))
                {
                    _logger.LogInformation("Configuration file not found, creating default.");
                    // A fresh install starts closed: no client is allowed until an administrator adds one.
                    // Existing configuration files are never changed by this.
                    var defaultConfig = new ProxyConfiguration();
                    defaultConfig.ClientAccess.Mode = ClientAccessMode.AllowList;
                    await SaveInternalAsync(defaultConfig, cancellationToken);
                    return defaultConfig;
                }

                string json = await File.ReadAllTextAsync(filePath, cancellationToken);
                using var document = ParseDocument(json, filePath);
                var root = document.RootElement;

                int schemaVersion = 1;
                if (root.TryGetProperty("schemaVersion", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number &&
                    versionElement.TryGetInt32(out var parsedVersion))
                {
                    schemaVersion = parsedVersion;
                }

                // Nothing on this path writes the file (only the schema migration below does), so a fail-closed
                // default applied here is not persisted behind the administrator's back.
                var config = Deserialize(json, root, filePath);
                _lastUnreadableReason = null;

                if (schemaVersion < 2)
                {
                    _logger.LogInformation("Migrating configuration from schema version {Version} to 2.", schemaVersion);

                    // Preserve the exact source document before a migration. This
                    // runs under the same lock as LoadAsync, so another process
                    // cannot replace the configuration between backup and save.
                    _pathProvider.EnsureDirectoriesExist();
                    var preMigrationBackup = Path.Combine(
                        _pathProvider.BackupDirectory,
                        $"config_pre_migration_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.json");
                    File.Copy(filePath, preMigrationBackup, overwrite: false);
                    Platform.PrivateFileAcl.Apply(preMigrationBackup, _logger);
                    
                    if (root.TryGetProperty("listener", out var listenerElement) && listenerElement.ValueKind == JsonValueKind.Object)
                    {
                        if (listenerElement.TryGetProperty("listenAddress", out var listenAddrElement) && listenAddrElement.ValueKind == JsonValueKind.String)
                        {
                            var addr = listenAddrElement.GetString();
                            if (addr == "127.0.0.1")
                            {
                                config.Listener.Mode = ListenerMode.SpecificAddress;
                                config.Listener.ListenAddress = "127.0.0.1";
                            }
                            else if (!string.IsNullOrEmpty(addr))
                            {
                                config.Listener.Mode = ListenerMode.SpecificAddress;
                                config.Listener.ListenAddress = addr;
                            }
                        }
                    }

                    if (root.TryGetProperty("allowedClients", out var clientsElement) && clientsElement.ValueKind == JsonValueKind.Array)
                    {
                        var clients = JsonSerializer.Deserialize<List<AllowedClient>>(clientsElement.GetRawText(), _jsonOptions);
                        if (clients != null && clients.Count > 0)
                        {
                            config.ClientAccess.AllowedClients = clients;
                            config.ClientAccess.Mode = ClientAccessMode.AllowList;
                        }
                        else
                        {
                            config.ClientAccess.Mode = ClientAccessMode.AllowList;
                        }
                    }

                    config.SchemaVersion = 2;
                    await SaveInternalAsync(config, cancellationToken);
                }

                return config;
            }
            catch (ConfigurationUnreadableException ex)
            {
                // Logged without the stack trace: the reason is the parser message, and the caller decides what to do.
                // The management app polls the configuration, so the same unreadable file is reported once, not every
                // few seconds; a different reason is reported again.
                if (!string.Equals(_lastUnreadableReason, ex.Message, StringComparison.Ordinal))
                {
                    _lastUnreadableReason = ex.Message;
                    _logger.LogError("Failed to load configuration. {Reason}", ex.Message);
                }
                else
                {
                    _logger.LogDebug("Failed to load configuration (unchanged). {Reason}", ex.Message);
                }

                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load configuration.");
                throw;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public async Task SaveAsync(ProxyConfiguration configuration, CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                await SaveInternalAsync(configuration, cancellationToken);
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task SaveInternalAsync(ProxyConfiguration configuration, CancellationToken cancellationToken)
        {
            _pathProvider.EnsureDirectoriesExist();
            string json = JsonSerializer.Serialize(configuration, _jsonOptions);
            var configurationPath = _pathProvider.ConfigurationFilePath;

            ClearFileReadOnlyAttribute(configurationPath);

            var tempFilePath = configurationPath + ".tmp";
            ClearFileReadOnlyAttribute(tempFilePath);

            using (var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, System.Text.Encoding.UTF8))
            {
                await writer.WriteAsync(json.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                fs.Flush(flushToDisk: true);
            }

            // The file carries the protected upstream password: keep it to SYSTEM and Administrators.
            Platform.PrivateFileAcl.Apply(tempFilePath, _logger);
            File.Move(tempFilePath, configurationPath, overwrite: true);
            ClearFileReadOnlyAttribute(configurationPath);

            _logger.LogInformation("Configuration saved successfully.");
        }

        public IReadOnlyList<string> Validate(ProxyConfiguration configuration)
        {
            return ConfigurationValidator.Validate(configuration);
        }

        public async Task<string> BackupAsync(CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                _pathProvider.EnsureDirectoriesExist();
                string sourcePath = _pathProvider.ConfigurationFilePath;
                if (!File.Exists(sourcePath))
                {
                    throw new FileNotFoundException("Configuration file not found to backup.");
                }

                // Millisecond resolution plus a uniqueness check: two applies within one second must not overwrite each other's backup.
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                string destPath = Path.Combine(_pathProvider.BackupDirectory, $"config_backup_{stamp}.json");
                for (int attempt = 1; File.Exists(destPath); attempt++)
                {
                    destPath = Path.Combine(_pathProvider.BackupDirectory, $"config_backup_{stamp}_{attempt}.json");
                }

                File.Copy(sourcePath, destPath, overwrite: false);
                ClearFileReadOnlyAttribute(destPath);
                Platform.PrivateFileAcl.Apply(destPath, _logger);
                _logger.LogInformation("Configuration backed up to {Path}", destPath);
                return destPath;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private static void ClearFileReadOnlyAttribute(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    var attributes = File.GetAttributes(filePath);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
                    }
                }
            }
            catch
            {
                // Best-effort attribute clearance
            }
        }

        public async Task<ProxyConfiguration> RestoreAsync(string backupFilePath, CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                if (!File.Exists(backupFilePath))
                {
                    throw new FileNotFoundException($"Backup file not found: {backupFilePath}");
                }

                string json = await File.ReadAllTextAsync(backupFilePath, cancellationToken);
                var config = Deserialize(json, backupFilePath);

                var validationResult = Validate(config);
                if (validationResult.Count > 0)
                {
                    throw new InvalidOperationException($"Backup configuration is invalid: {string.Join(", ", validationResult)}");
                }

                await SaveInternalAsync(config, cancellationToken);
                _logger.LogInformation("Configuration restored successfully from {Path}", backupFilePath);
                return config;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public IReadOnlyList<string> GetBackups()
        {
            _pathProvider.EnsureDirectoriesExist();
            return Directory.GetFiles(_pathProvider.BackupDirectory, "*.json")
                            .OrderByDescending(f => f)
                            .ToList();
        }

        public async Task ExportAsync(string exportPath, CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                string sourcePath = _pathProvider.ConfigurationFilePath;
                if (!File.Exists(sourcePath))
                {
                    throw new FileNotFoundException("Configuration file not found to export.");
                }

                File.Copy(sourcePath, exportPath, overwrite: true);
                _logger.LogInformation("Configuration exported to {Path}", exportPath);
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public async Task<ProxyConfiguration> ImportAsync(string importPath, CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                if (!File.Exists(importPath))
                {
                    throw new FileNotFoundException("Import file not found.");
                }

                string json = await File.ReadAllTextAsync(importPath, cancellationToken);
                var config = Deserialize(json, importPath);
                
                var validationResult = Validate(config);
                if (validationResult.Count > 0)
                {
                    throw new InvalidOperationException($"Imported configuration is invalid: {string.Join(", ", validationResult)}");
                }

                await SaveInternalAsync(config, cancellationToken);
                _logger.LogInformation("Configuration imported from {Path}", importPath);
                return config;
            }
            finally
            {
                _semaphore.Release();
            }
        }
    }
}
