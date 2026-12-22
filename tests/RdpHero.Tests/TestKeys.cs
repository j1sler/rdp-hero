using Org.BouncyCastle.Math;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RdpHero.Services;
using RdpHero.Services.Passbolt;

namespace RdpHero.Tests;

/// <summary>
/// Lazily generated RSA-2048 OpenPGP test keys: a "user" ring (master +
/// encryption subkey) and a "server" ring, both passphrase protected.
/// RSA key generation takes a few seconds per ring, so everything is
/// generated once per test run and cached.
/// </summary>
public static class TestKeys
{
    public const string UserPassphrase = "test-passphrase-0123456789";
    public const string ServerPassphrase = "server-passphrase-9876543210";

    private static readonly Lazy<KeyRing> UserLazy =
        new(() => GenerateKeyRing("RdpHero Test User <user@rdphero.test>", UserPassphrase));

    private static readonly Lazy<KeyRing> ServerLazy =
        new(() => GenerateKeyRing("RdpHero Test Server <server@rdphero.test>", ServerPassphrase));

    public static KeyRing User => UserLazy.Value;

    public static KeyRing Server => ServerLazy.Value;

    public sealed class KeyRing
    {
        private IList<PgpPrivateKey>? _privateKeys;
        private PgpPrivateKey? _masterPrivateKey;

        internal KeyRing(PgpSecretKeyRing secretRing, PgpPublicKeyRing publicRing, string passphrase)
        {
            SecretRing = secretRing;
            PublicRing = publicRing;
            Passphrase = passphrase;
        }

        public PgpSecretKeyRing SecretRing { get; }

        public PgpPublicKeyRing PublicRing { get; }

        public string Passphrase { get; }

        /// <summary>Armored secret key — what a user would export from Passbolt.</summary>
        public string SecretArmored => PgpHelper.ToArmor(SecretRing.GetEncoded(), "PGP SECRET KEY");

        /// <summary>Armored public key — what verify.json reports as keydata.</summary>
        public string PublicArmored => PgpHelper.ToArmor(PublicRing.GetEncoded(), "PGP PUBLIC KEY BLOCK");

        /// <summary>Hex fingerprint of the master public key.</summary>
        public string Fingerprint => PgpHelper.FingerprintHex(PublicRing.GetPublicKey());

        public PgpPublicKey MasterPublicKey => PublicRing.GetPublicKey();

        /// <summary>All private keys that open with the ring passphrase (cached).</summary>
        public IList<PgpPrivateKey> PrivateKeys
        {
            get
            {
                if (_privateKeys == null)
                {
                    using SecretValue secret = new(Passphrase);
                    _privateKeys = PgpHelper.ExtractPrivateKeys(SecretRing, secret);
                }

                return _privateKeys;
            }
        }

        /// <summary>The master private key, used for signing (cached).</summary>
        public PgpPrivateKey MasterPrivateKey
        {
            get
            {
                if (_masterPrivateKey == null)
                {
                    using SecretValue secret = new(Passphrase);
                    _masterPrivateKey = PgpHelper.ExtractMasterPrivateKey(SecretRing, secret);
                }

                return _masterPrivateKey;
            }
        }
    }

    internal static KeyRing Generate(string identity, string passphrase) => GenerateKeyRing(identity, passphrase);

    private static KeyRing GenerateKeyRing(string identity, string passphrase)
    {
        SecureRandom random = new();

        PgpKeyPair masterPair = GenerateRsaKeyPair(random);
        PgpKeyPair subPair = GenerateRsaKeyPair(random);

        var generator = new PgpKeyRingGenerator(
            PgpSignature.PositiveCertification,
            masterPair,
            identity,
            SymmetricKeyAlgorithmTag.Aes128,
            HashAlgorithmTag.Sha256,
            passphrase.ToCharArray(),
            useSha1: false,
            hashedPackets: null,
            unhashedPackets: null,
            random);
        generator.AddSubKey(subPair);

        PgpSecretKeyRing secretRing = generator.GenerateSecretKeyRing();
        PgpPublicKeyRing publicRing = generator.GeneratePublicKeyRing();

        return new KeyRing(secretRing, publicRing, passphrase);
    }

    private static PgpKeyPair GenerateRsaKeyPair(SecureRandom random)
    {
        var generator = new RsaKeyPairGenerator();
        generator.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, 2048, 12));
        AsymmetricCipherKeyPair keyPair = generator.GenerateKeyPair();
        return new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, keyPair, DateTime.UtcNow);
    }
}