using System.Text;
using Org.BouncyCastle.Bcpg.OpenPgp;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

public sealed class PgpHelperTests
{
    [Fact]
    public void ParseSecretKeyRing_Armored_ReturnsRing()
    {
        PgpSecretKeyRing ring = PgpHelper.ParseSecretKeyRing(TestKeys.User.SecretArmored);
        Assert.NotNull(ring);
        Assert.NotEmpty(ring.GetSecretKeys());
    }

    [Fact]
    public void ParseSecretKeyRing_Binary_ReturnsRing()
    {
        PgpSecretKeyRing original = TestKeys.User.SecretRing;
        byte[] binary = original.GetEncoded();
        PgpSecretKeyRing ring = PgpHelper.ParseSecretKeyRing(binary);
        Assert.NotNull(ring);
        Assert.Equal(original.GetSecretKeys().Count(), ring.GetSecretKeys().Count());
    }

    [Fact]
    public void ParsePublicKeyRing_Armored_ReturnsRing()
    {
        PgpPublicKeyRing ring = PgpHelper.ParsePublicKeyRing(TestKeys.User.PublicArmored);
        Assert.NotNull(ring);
        Assert.NotEmpty(ring.GetPublicKeys());
    }

    [Fact]
    public void ParseSecretKeyRing_InvalidData_ThrowsPgpHelperException()
    {
        Assert.Throws<PgpHelperException>(() => PgpHelper.ParseSecretKeyRing("not a key ring"));
    }

    [Fact]
    public void ParsePublicKeyRing_InvalidData_ThrowsPgpHelperException()
    {
        Assert.Throws<PgpHelperException>(() => PgpHelper.ParsePublicKeyRing("garbage"));
    }

    [Fact]
    public void ExtractPrivateKeys_CorrectPassphrase_ReturnsAllKeys()
    {
        PgpSecretKeyRing ring = PgpHelper.ParseSecretKeyRing(TestKeys.User.SecretArmored);
        using SecretValue passphrase = new(TestKeys.UserPassphrase);
        IList<PgpPrivateKey> keys = PgpHelper.ExtractPrivateKeys(ring, passphrase);
        Assert.Equal(ring.GetSecretKeys().Count(), keys.Count);
    }

    [Fact]
    public void ExtractPrivateKeys_WrongPassphrase_Throws()
    {
        PgpSecretKeyRing ring = PgpHelper.ParseSecretKeyRing(TestKeys.User.SecretArmored);
        using SecretValue wrong = new("wrong-passphrase");
        Assert.Throws<PgpHelperException>(() => PgpHelper.ExtractPrivateKeys(ring, wrong));
    }

    [Fact]
    public void ExtractMasterPrivateKey_CorrectPassphrase_ReturnsKey()
    {
        PgpSecretKeyRing ring = PgpHelper.ParseSecretKeyRing(TestKeys.User.SecretArmored);
        using SecretValue passphrase = new(TestKeys.UserPassphrase);
        PgpPrivateKey key = PgpHelper.ExtractMasterPrivateKey(ring, passphrase);
        Assert.NotNull(key);
        Assert.NotEqual(0L, key.KeyId);
    }

    [Fact]
    public void FindEncryptionKeys_WithSubkey_ReturnsAtLeastOne()
    {
        PgpPublicKeyRing ring = PgpHelper.ParsePublicKeyRing(TestKeys.User.PublicArmored);
        IList<PgpPublicKey> keys = PgpHelper.FindEncryptionKeys(ring);
        Assert.True(keys.Count >= 1);
        Assert.All(keys, k => Assert.True(k.IsEncryptionKey));
    }

    [Fact]
    public void SignAndEncrypt_ThenDecryptAndVerify_RoundTrips()
    {
        string payload = """{"test":"data","number":42}""";
        PgpPrivateKey signingKey = TestKeys.User.MasterPrivateKey;
        PgpPublicKey signerPublicKey = TestKeys.User.MasterPublicKey;
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.Server.PublicRing);

        byte[] encrypted = PgpHelper.SignAndEncrypt(payload, signingKey, signerPublicKey, recipients);
        PgpHelper.PgpDecryptResult result = PgpHelper.DecryptAndVerify(
            encrypted,
            TestKeys.Server.PrivateKeys,
            TestKeys.User.PublicRing);

        Assert.Equal(payload, Encoding.UTF8.GetString(result.Data));
        Assert.True(result.SignatureVerified);
    }

    [Fact]
    public void SignAndEncrypt_NoCompression_RoundTrips()
    {
        string payload = "simple-payload";
        PgpPrivateKey signingKey = TestKeys.User.MasterPrivateKey;
        PgpPublicKey signerPublicKey = TestKeys.User.MasterPublicKey;
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.Server.PublicRing);

        byte[] encrypted = PgpHelper.SignAndEncrypt(payload, signingKey, signerPublicKey, recipients, useOnePass: true, compress: false);
        PgpHelper.PgpDecryptResult result = PgpHelper.DecryptAndVerify(
            encrypted,
            TestKeys.Server.PrivateKeys,
            TestKeys.User.PublicRing);

        Assert.Equal(payload, Encoding.UTF8.GetString(result.Data));
        Assert.True(result.SignatureVerified);
    }

    [Fact]
    public void Encrypt_Only_RoundTrips()
    {
        string payload = """{"secret":"value"}""";
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing);

        byte[] encrypted = PgpHelper.Encrypt(payload, recipients);
        PgpHelper.PgpDecryptResult result = PgpHelper.DecryptAndVerify(encrypted, TestKeys.User.PrivateKeys, null);

        Assert.Equal(payload, Encoding.UTF8.GetString(result.Data));
        Assert.False(result.SignatureVerified);
    }

    [Fact]
    public void DecryptAndVerify_NoPrivateKey_Throws()
    {
        string payload = "test";
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing);
        byte[] encrypted = PgpHelper.Encrypt(payload, recipients);

        Assert.Throws<PgpHelperException>(() =>
            PgpHelper.DecryptAndVerify(encrypted, Array.Empty<PgpPrivateKey>(), null));
    }

    [Fact]
    public void DecryptAndVerify_WrongKey_Throws()
    {
        string payload = "test";
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing);
        byte[] encrypted = PgpHelper.Encrypt(payload, recipients);

        // Server keys cannot decrypt a message encrypted to the user key.
        Assert.Throws<PgpHelperException>(() =>
            PgpHelper.DecryptAndVerify(encrypted, TestKeys.Server.PrivateKeys, null));
    }

    [Fact]
    public void ToArmor_ThenParse_RoundTrips()
    {
        string payload = "armor-test";
        IList<PgpPublicKey> recipients = PgpHelper.FindEncryptionKeys(TestKeys.User.PublicRing);
        byte[] encrypted = PgpHelper.Encrypt(payload, recipients);
        string armored = PgpHelper.ToArmor(encrypted, "PGP MESSAGE");

        Assert.Contains("-----BEGIN PGP MESSAGE-----", armored);
        Assert.Contains("-----END PGP MESSAGE-----", armored);

        PgpHelper.PgpDecryptResult result = PgpHelper.DecryptAndVerify(
            Encoding.UTF8.GetBytes(armored),
            TestKeys.User.PrivateKeys,
            null);
        Assert.Equal(payload, Encoding.UTF8.GetString(result.Data));
    }

    [Fact]
    public void FingerprintHex_Returns40Chars()
    {
        string fingerprint = PgpHelper.FingerprintHex(TestKeys.User.MasterPublicKey);
        Assert.Equal(40, fingerprint.Length);
        Assert.Matches("^[0-9a-f]+$", fingerprint);
    }

    [Fact]
    public void FingerprintsMatch_SameKey_ReturnsTrue()
    {
        string fp1 = PgpHelper.FingerprintHex(TestKeys.User.MasterPublicKey);
        string fp2 = PgpHelper.FingerprintHex(TestKeys.User.MasterPublicKey);
        Assert.True(PgpHelper.FingerprintsMatch(fp1, fp2));
    }

    [Fact]
    public void FingerprintsMatch_DifferentKeys_ReturnsFalse()
    {
        string fp1 = PgpHelper.FingerprintHex(TestKeys.User.MasterPublicKey);
        string fp2 = PgpHelper.FingerprintHex(TestKeys.Server.MasterPublicKey);
        Assert.False(PgpHelper.FingerprintsMatch(fp1, fp2));
    }

    [Fact]
    public void NormalizeFingerprint_StripsSeparators()
    {
        string raw = "AB:CD:EF:12:34:56:78:90";
        string normalized = PgpHelper.NormalizeFingerprint(raw);
        Assert.Equal("abcdef1234567890", normalized);
    }
}