using System;
using System.IO;
using FluentAssertions;
using PrintPilotProxy.Infrastructure.Platform;
using PrintPilotProxy.Infrastructure.Security;
using PrintPilotProxy.Infrastructure.Tests.Platform;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Security;

public sealed class FileKeyDataProtectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PrintPilotProxy.Infrastructure.Tests", Guid.NewGuid().ToString("N"));
    private string KeyPath => Path.Combine(_root, "data", "secret.key");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void RoundTrip_WithPrefixAndNoPlainText()
    {
        var protector = new FileKeyDataProtector(KeyPath);
        var stored = protector.Protect("pässwörd-123");
        stored.Should().StartWith(FileKeyDataProtector.Prefix);
        stored.Should().NotContain("pässwörd");
        protector.Unprotect(stored).Should().Be("pässwörd-123");
        File.ReadAllBytes(KeyPath).Should().HaveCount(32);
    }

    [Fact]
    public void SameKeyFile_IsReusedByANewInstance()
    {
        var stored = new FileKeyDataProtector(KeyPath).Protect("secret");
        new FileKeyDataProtector(KeyPath).Unprotect(stored).Should().Be("secret");
    }

    [Fact]
    public void EachProtect_UsesAFreshNonce()
    {
        var protector = new FileKeyDataProtector(KeyPath);
        protector.Protect("same").Should().NotBe(protector.Protect("same"));
    }

    [Fact]
    public void TamperedValue_GivesAnEmptyPassword()
    {
        var protector = new FileKeyDataProtector(KeyPath);
        var stored = protector.Protect("secret");
        var blob = Convert.FromBase64String(stored[FileKeyDataProtector.Prefix.Length..]);
        blob[^1] ^= 0x01;
        protector.Unprotect(FileKeyDataProtector.Prefix + Convert.ToBase64String(blob)).Should().BeEmpty();
        protector.Unprotect(FileKeyDataProtector.Prefix + "not base64!").Should().BeEmpty();
    }

    [Fact]
    public void ValueFromAnotherKey_GivesAnEmptyPassword()
    {
        var stored = new FileKeyDataProtector(KeyPath).Protect("secret");
        var otherKey = Path.Combine(_root, "other", "secret.key");
        new FileKeyDataProtector(otherKey).Unprotect(stored).Should().BeEmpty();
    }

    [Fact]
    public void DpapiOrPlainValue_IsNotDecryptedButRecognised()
    {
        var protector = new FileKeyDataProtector(KeyPath);
        protector.Unprotect("AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA").Should().BeEmpty();
        File.Exists(KeyPath).Should().BeFalse("a value without the prefix needs no key");
    }

    [Fact]
    public void Empty_StaysEmpty()
    {
        var protector = new FileKeyDataProtector(KeyPath);
        protector.Protect(string.Empty).Should().BeEmpty();
        protector.Unprotect(string.Empty).Should().BeEmpty();
    }

    [UnixFact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void KeyFile_IsOwnerOnly()
    {
        new FileKeyDataProtector(KeyPath).Protect("x");
        File.GetUnixFileMode(KeyPath).Should().Be(UnixFilePermissions.PrivateFileMode);
    }
}
