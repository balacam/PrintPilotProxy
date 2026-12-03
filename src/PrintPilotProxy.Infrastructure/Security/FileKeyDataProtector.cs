using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Infrastructure.Platform;

namespace PrintPilotProxy.Infrastructure.Security;

/// <summary>
/// Protects the upstream proxy password on Linux and macOS, where no machine-scoped secret store exists that a
/// headless daemon can use (DPAPI's role on Windows). A random 256-bit key is created on first use in a file that only
/// the service account can read (0600, in the 0750 state folder); values are AES-256-GCM encrypted with it.
/// <para>
/// Stored form: <c>ppx-aesgcm-v1:</c> + base64(nonce[12] | ciphertext | tag[16]). The prefix tells these values apart
/// from DPAPI blobs (plain base64) and from plain text, so a configuration copied from Windows is recognised instead of
/// being fed to the wrong algorithm.
/// </para>
/// <para>
/// What it protects against: disclosure of config.json or a backup (a copy, an export, a misdirected support bundle).
/// What it does not: anyone who can read the key file (root, the service account) can decrypt, as with any file-based
/// service secret. See docs/SECURITY.md.
/// </para>
/// </summary>
public sealed class FileKeyDataProtector : IDataProtector
{
    public const string Prefix = "ppx-aesgcm-v1:";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("PrintPilotProxy upstream password");

    private readonly string _keyFilePath;
    private readonly ILogger<FileKeyDataProtector> _logger;
    private readonly object _lock = new();
    private byte[]? _key;

    public FileKeyDataProtector(IPlatformPathProvider paths, ILogger<FileKeyDataProtector>? logger = null)
        : this(Path.Combine(paths.DataDirectory, "secret.key"), logger)
    {
    }

    public FileKeyDataProtector(string keyFilePath, ILogger<FileKeyDataProtector>? logger = null)
    {
        _keyFilePath = keyFilePath;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<FileKeyDataProtector>.Instance;
    }

    public string KeyFilePath => _keyFilePath;

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        var key = GetOrCreateKey();
        var plain = Encoding.UTF8.GetBytes(plainText);
        var blob = new byte[NonceSize + plain.Length + TagSize];
        var nonce = blob.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, blob.AsSpan(NonceSize, plain.Length), blob.AsSpan(NonceSize + plain.Length, TagSize), AssociatedData);
        CryptographicOperations.ZeroMemory(plain);
        return Prefix + Convert.ToBase64String(blob);
    }

    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
        {
            return string.Empty;
        }

        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            // Most likely a DPAPI value from a Windows configuration: it cannot be read here, and the password has to be
            // entered again (the same outcome DPAPI gives for a value from another machine).
            _logger.LogWarning("The stored upstream proxy password is not in the {Prefix} format (it may come from a Windows machine) and cannot be read. Set it again.", Prefix);
            return string.Empty;
        }

        try
        {
            var blob = Convert.FromBase64String(protectedText[Prefix.Length..]);
            if (blob.Length < NonceSize + TagSize)
            {
                throw new CryptographicException("The protected value is too short.");
            }

            var cipherLength = blob.Length - NonceSize - TagSize;
            var plain = new byte[cipherLength];
            using var aes = new AesGcm(GetOrCreateKey(), TagSize);
            aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize, cipherLength), blob.AsSpan(NonceSize + cipherLength, TagSize), plain, AssociatedData);
            var text = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return text;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Tampered value, or a key file that was replaced: same answer as DPAPI gives, an empty password.
            _logger.LogWarning(ex, "The stored upstream proxy password could not be decrypted (wrong key or modified value). Returning an empty password.");
            return string.Empty;
        }
    }

    private byte[] GetOrCreateKey()
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return _key;
            }

            if (File.Exists(_keyFilePath))
            {
                var existing = File.ReadAllBytes(_keyFilePath);
                if (existing.Length != KeySize)
                {
                    throw new CryptographicException($"The key file {_keyFilePath} is damaged ({existing.Length} bytes, expected {KeySize}).");
                }

                UnixFilePermissions.RestrictFile(_keyFilePath);
                return _key = existing;
            }

            var key = RandomNumberGenerator.GetBytes(KeySize);
            var folder = Path.GetDirectoryName(_keyFilePath);
            if (!string.IsNullOrEmpty(folder))
            {
                UnixFilePermissions.EnsureDirectory(folder, UnixFilePermissions.SharedFolderMode);
            }

            // CreateNew with the mode set at creation: the key is never readable by anyone else, not even briefly, and
            // two processes racing to create it cannot both succeed.
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFilePermissions.PrivateFileMode;
            }

            try
            {
                using var stream = new FileStream(_keyFilePath, options);
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }
            catch (IOException) when (File.Exists(_keyFilePath))
            {
                // Another process created it first; use that one.
                _key = null;
                return GetOrCreateKeyFromExistingFile();
            }

            _logger.LogInformation("Created the secret key file {Path}.", _keyFilePath);
            return _key = key;
        }
    }

    private byte[] GetOrCreateKeyFromExistingFile()
    {
        var existing = File.ReadAllBytes(_keyFilePath);
        if (existing.Length != KeySize)
        {
            throw new CryptographicException($"The key file {_keyFilePath} is damaged.");
        }

        return _key = existing;
    }
}
