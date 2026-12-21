using System.IO;
using System.Text;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Utilities.IO;

namespace RdpHero.Services.Passbolt;

/// <summary>
/// OpenPGP helpers built on BouncyCastle: key-ring parsing (armored or binary),
/// private-key extraction, sign+encrypt message construction and a recursive
/// decrypt/verify walker. All failures surface as <see cref="PgpHelperException"/>.
/// </summary>
public static class PgpHelper
{
    /// <summary>Guard against hostile deeply nested messages.</summary>
    private const int MaxDepth = 8;

    // Whole-message limits, so a small compressed message cannot expand without end.
    private const int MaxPackets = 64;
    private const long MaxExpandedBytes = 16 * 1024 * 1024;

    /// <summary>Passbolt may report SHA-1 (40 hex) or SHA-256 (64 hex) fingerprints.</summary>
    private const int Sha1FingerprintLength = 40;

    private const uint Crc24Initial = 0xB704CE;
    private const uint Crc24Polynomial = 0x864CFB;

    /// <summary>Result of a successful decrypt walk.</summary>
    /// <param name="Data">The literal-data payload (the decrypted secret/challenge JSON).</param>
    /// <param name="SignatureVerified">True when a signature was cryptographically verified.</param>
    public sealed record PgpDecryptResult(byte[] Data, bool SignatureVerified);

    // ---------------------------------------------------------------- parsing

    public static PgpSecretKeyRing ParseSecretKeyRing(string armoredOrText)
    {
        ArgumentNullException.ThrowIfNull(armoredOrText);
        return ParseSecretKeyRing(Encoding.UTF8.GetBytes(armoredOrText));
    }

    public static PgpSecretKeyRing ParseSecretKeyRing(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            return new PgpSecretKeyRing(ToDecodedStream(data));
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("The file is not a valid OpenPGP secret key ring.", ex);
        }
    }

    public static PgpPublicKeyRing ParsePublicKeyRing(string armoredOrText)
    {
        ArgumentNullException.ThrowIfNull(armoredOrText);
        return ParsePublicKeyRing(Encoding.UTF8.GetBytes(armoredOrText));
    }

    public static PgpPublicKeyRing ParsePublicKeyRing(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            return new PgpPublicKeyRing(ToDecodedStream(data));
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("The file is not a valid OpenPGP public key ring.", ex);
        }
    }

    // A primary fingerprint covers only the primary packet. Validate each
    // subkey binding before using any server subkey as a recipient or signer.
    public static void CheckServerSubkeys(PgpPublicKeyRing ring)
    {
        var primary = ring.GetPublicKey();
        foreach (var key in ring.GetPublicKeys().Skip(1))
        {
            bool bound = key.GetSignaturesOfType(PgpSignature.SubkeyBinding).Any(signature =>
            {
                signature.InitVerify(primary);
                return signature.VerifyCertification(primary, key);
            });
            if (!bound) throw new PassboltSecurityException("Unverified Passbolt server subkey.");
        }
    }

    // ------------------------------------------------------- key extraction

    /// <summary>
    /// Extracts every private key that decrypts with the given passphrase.
    /// Keys that fail (e.g. revoked subkeys) are skipped; throws only when
    /// nothing could be extracted at all (typically a wrong passphrase).
    /// </summary>
    public static IList<PgpPrivateKey> ExtractPrivateKeys(PgpSecretKeyRing ring, SecretValue passphrase)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(passphrase);

        char[] chars = Encoding.UTF8.GetChars(passphrase.Utf8Bytes);
        try
        {
            var keys = new List<PgpPrivateKey>();
            foreach (PgpSecretKey secretKey in ring.GetSecretKeys())
            {
                try
                {
                    keys.Add(secretKey.ExtractPrivateKeyUtf8(chars));
                }
                catch (Exception ex) when (ex is PgpException or IOException)
                {
                    // Skip individual keys that do not open with this passphrase.
                }
            }

            if (keys.Count == 0)
            {
                throw new PgpHelperException("Could not decrypt any private key — wrong passphrase?");
            }

            return keys;
        }
        finally
        {
            Array.Clear(chars, 0, chars.Length);
        }
    }

    /// <summary>Extracts the master-key private entry (used for signing).</summary>
    public static PgpPrivateKey ExtractMasterPrivateKey(PgpSecretKeyRing ring, SecretValue passphrase)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(passphrase);

        PgpSecretKey? master = null;
        foreach (PgpSecretKey secretKey in ring.GetSecretKeys())
        {
            if (secretKey.IsMasterKey)
            {
                master = secretKey;
                break;
            }
        }

        master ??= ring.GetSecretKey();

        char[] chars = Encoding.UTF8.GetChars(passphrase.Utf8Bytes);
        try
        {
            return master.ExtractPrivateKeyUtf8(chars);
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("Could not decrypt the master private key — wrong passphrase?", ex);
        }
        finally
        {
            Array.Clear(chars, 0, chars.Length);
        }
    }

    // ------------------------------------------------------- recipient lookup

    public static IList<PgpPublicKey> FindEncryptionKeys(PgpSecretKeyRing ring) =>
        FindEncryptionKeys(ring.GetPublicKeys());

    public static IList<PgpPublicKey> FindEncryptionKeys(PgpPublicKeyRing ring) =>
        FindEncryptionKeys(ring.GetPublicKeys());

    public static IList<PgpPublicKey> FindEncryptionKeys(IEnumerable<PgpPublicKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        List<PgpPublicKey> result = keys.Where(k => k.IsEncryptionKey).ToList();
        if (result.Count == 0)
        {
            throw new PgpHelperException("The key ring contains no encryption subkey.");
        }

        return result;
    }

    // ------------------------------------------------- message construction

    /// <summary>
    /// Builds SEIPD(AES-128 + MDC){ COMPRESSED{ OPS, LITERAL, SIGNATURE } },
    /// signed with <paramref name="signingKey"/> and encrypted to every recipient.
    /// Returns the raw (unarmored) packet stream.
    /// </summary>
    public static byte[] SignAndEncrypt(
        string json,
        PgpPrivateKey signingKey,
        PgpPublicKey signerPublicKey,
        IList<PgpPublicKey> recipients,
        bool useOnePass = true,
        bool compress = true)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(signingKey);
        ArgumentNullException.ThrowIfNull(signerPublicKey);
        ArgumentNullException.ThrowIfNull(recipients);
        if (recipients.Count == 0)
        {
            throw new PgpHelperException("No encryption recipients given.");
        }

        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] inner = BuildSignedContent(payload, signingKey, signerPublicKey, useOnePass, compress);
        return EncryptBytes(inner, recipients);
    }

    /// <summary>Encryption-only variant (no signature), optionally compressed.</summary>
    public static byte[] Encrypt(string json, IList<PgpPublicKey> recipients, bool compress = false)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(recipients);
        if (recipients.Count == 0)
        {
            throw new PgpHelperException("No encryption recipients given.");
        }

        byte[] payload = Encoding.UTF8.GetBytes(json);
        using var buffer = new MemoryStream();
        Stream content = compress
            ? new PgpCompressedDataGenerator(CompressionAlgorithmTag.Zip).Open(buffer)
            : buffer;
        using (var literal = new PgpLiteralDataGenerator().Open(content, PgpLiteralData.Binary,
                   PgpLiteralData.Console, payload.Length, DateTime.UtcNow))
        {
            literal.Write(payload);
        }

        if (compress) content.Dispose();
        return EncryptBytes(buffer.ToArray(), recipients);
    }

    private static byte[] BuildSignedContent(
        byte[] payload,
        PgpPrivateKey signingKey,
        PgpPublicKey signerPublicKey,
        bool useOnePass,
        bool compress)
    {
        var signatureGenerator = new PgpSignatureGenerator(signerPublicKey.Algorithm, HashAlgorithmTag.Sha256);
        signatureGenerator.InitSign(PgpSignature.BinaryDocument, signingKey);

        var buffer = new MemoryStream();
        Stream content = buffer;
        if (compress)
        {
            var compressor = new PgpCompressedDataGenerator(CompressionAlgorithmTag.Zip);
            content = compressor.Open(buffer);
        }

        if (useOnePass)
        {
            signatureGenerator.GenerateOnePassVersion(false).Encode(content);
        }

        var literalGenerator = new PgpLiteralDataGenerator();

        // Closing the literal stream does NOT close `content` (documented BC behaviour),
        // so the signature packet can still be appended afterwards.
        using (Stream literal = literalGenerator.Open(
                   content,
                   PgpLiteralData.Binary,
                   PgpLiteralData.Console,
                   payload.Length,
                   DateTime.UtcNow))
        {
            literal.Write(payload, 0, payload.Length);
        }

        signatureGenerator.Update(payload, 0, payload.Length);
        signatureGenerator.Generate().Encode(content);

        if (compress)
        {
            // Finishes the zlib stream and writes the partial-length header of the
            // compressed packet (WrappedGeneratorStream.Dispose calls generator.Close).
            content.Close();
        }

        return buffer.ToArray();
    }

    private static byte[] EncryptBytes(byte[] inner, IList<PgpPublicKey> recipients)
    {
        var output = new MemoryStream();
        var generator = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes128, withIntegrityPacket: true);
        foreach (PgpPublicKey recipient in recipients)
        {
            generator.AddMethod(recipient);
        }

        // The exact inner length is required: BC then writes a fixed-length SEIPD
        // header that other OpenPGP implementations (openpgp-php) can parse.
        using (Stream encrypted = generator.Open(output, inner.Length))
        {
            encrypted.Write(inner, 0, inner.Length);
        }

        return output.ToArray();
    }

    // ------------------------------------------------------ message parsing

    /// <summary>
    /// Recursively decrypts and parses an OpenPGP message (armored or binary),
    /// returning the literal-data payload. When <paramref name="verificationRing"/>
    /// is supplied, signatures are cryptographically verified against it and a
    /// failure throws; without a ring, signature verification is skipped.
    /// </summary>
    public static PgpDecryptResult DecryptAndVerify(
        byte[] data,
        IList<PgpPrivateKey> privateKeys,
        PgpPublicKeyRing? verificationRing)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(privateKeys);
        if (privateKeys.Count == 0)
        {
            throw new PgpHelperException("No private keys given for decryption.");
        }

        PgpObjectFactory factory;
        try
        {
            factory = new PgpObjectFactory(ToDecodedStream(data));
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("Not a valid OpenPGP message.", ex);
        }

        var state = new DecryptState();
        if (NextObject(factory) is not PgpEncryptedDataList encrypted)
        {
            throw new PgpHelperException("Expected an encrypted OpenPGP message.");
        }
        DecryptLayer(encrypted, privateKeys, verificationRing, 1, state);

        if (state.Data == null)
        {
            throw new PgpHelperException("The OpenPGP message contained no literal data.");
        }

        return new PgpDecryptResult(state.Data, state.SignatureVerified);
    }

    private sealed class DecryptState
    {
        public byte[]? Data;
        public PgpOnePassSignature? PendingOps;
        public bool OpsArmed;
        public bool SignatureVerified;
        public int Packets;
        public long ExpandedBytes;
    }

    /// <summary>Counts decompressed bytes against the message's shared budget.</summary>
    private sealed class BudgetStream(Stream inner, DecryptState state) : Org.BouncyCastle.Utilities.IO.BaseInputStream
    {
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int ReadByte()
        {
            int value = inner.ReadByte();
            if (value >= 0) Count(1);
            return value;
        }

        private int Count(int read)
        {
            state.ExpandedBytes += read;
            return state.ExpandedBytes <= MaxExpandedBytes ? read : throw new IOException("The OpenPGP payload is too large.");
        }
    }

    private static void WalkObjects(
        PgpObjectFactory factory,
        IList<PgpPrivateKey> privateKeys,
        PgpPublicKeyRing? verificationRing,
        int depth,
        DecryptState state)
    {
        if (depth > MaxDepth)
        {
            throw new PgpHelperException("OpenPGP message is nested too deeply.");
        }

        PgpObject? obj;
        while ((obj = NextObject(factory)) != null)
        {
            if (++state.Packets > MaxPackets)
                throw new PgpHelperException("The OpenPGP message has too many packets.");
            switch (obj)
            {
                case PgpEncryptedDataList encryptedList:
                    DecryptLayer(encryptedList, privateKeys, verificationRing, depth, state);
                    break;

                case PgpCompressedData compressed:
                {
                    Stream inner;
                    try
                    {
                        inner = compressed.GetDataStream();
                    }
                    catch (Exception ex) when (ex is PgpException or IOException)
                    {
                        throw new PgpHelperException("Failed to decompress the OpenPGP payload.", ex);
                    }

                    WalkObjects(new PgpObjectFactory(new BudgetStream(inner, state)), privateKeys, verificationRing, depth + 1, state);
                    break;
                }

                case PgpOnePassSignatureList opsList:
                {
                    if (opsList.Count == 0)
                    {
                        break;
                    }

                    PgpOnePassSignature ops = opsList[0];
                    if (verificationRing != null)
                    {
                        PgpPublicKey signer = ResolveKey(verificationRing, ops.KeyId);
                        ops.InitVerify(signer);
                        state.OpsArmed = true;
                    }

                    state.PendingOps = ops;
                    break;
                }

                case PgpLiteralData literal:
                {
                    if (state.Data != null)
                    {
                        throw new PgpHelperException("Unexpected additional literal data packet.");
                    }

                    byte[] payload;
                    try
                    {
                        Stream dataStream = literal.GetInputStream();
                        payload = Streams.ReadAllLimited(dataStream, 4 * 1024 * 1024);
                    }
                    catch (Exception ex) when (ex is PgpException or IOException)
                    {
                        throw new PgpHelperException("Failed to read the literal data packet.", ex);
                    }

                    state.Data = payload;
                    if (state.OpsArmed && state.PendingOps != null)
                    {
                        state.PendingOps.Update(payload, 0, payload.Length);
                    }

                    break;
                }

                case PgpSignatureList signatureList:
                    VerifySignatures(signatureList, verificationRing, state);
                    break;

                // PgpMarker, keys, trust info and anything else: ignore.
            }
        }
    }

    private static PgpObject? NextObject(PgpObjectFactory factory)
    {
        try
        {
            return factory.NextPgpObject();
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("Failed to parse the OpenPGP message.", ex);
        }
    }

    private static void DecryptLayer(
        PgpEncryptedDataList encryptedList,
        IList<PgpPrivateKey> privateKeys,
        PgpPublicKeyRing? verificationRing,
        int depth,
        DecryptState state)
    {
        PgpPublicKeyEncryptedData? target = null;
        PgpPrivateKey? targetKey = null;
        bool sawPassphraseProtected = false;

        // Bouncy Castle returns all recipient packets as one object: count each of them.
        state.Packets += encryptedList.Count;
        if (state.Packets > MaxPackets)
            throw new PgpHelperException("The OpenPGP message has too many packets.");

        for (int i = 0; i < encryptedList.Count; i++)
        {
            PgpEncryptedData enc = encryptedList[i];
            if (enc is PgpPbeEncryptedData)
            {
                sawPassphraseProtected = true;
                continue;
            }

            if (enc is not PgpPublicKeyEncryptedData pked)
            {
                continue;
            }

            foreach (PgpPrivateKey priv in privateKeys)
            {
                if (pked.KeyId != priv.KeyId)
                {
                    continue;
                }

                target = pked;
                targetKey = priv;
                break;
            }

            if (target != null)
            {
                break;
            }
        }

        if (target == null || targetKey == null)
        {
            throw new PgpHelperException(sawPassphraseProtected
                ? "The message is passphrase-protected (PBE); only public-key encryption is supported."
                : "None of the imported private keys can decrypt this message.");
        }

        Stream clear;
        try
        {
            clear = target.GetDataStream(targetKey);
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException("Failed to decrypt the OpenPGP layer.", ex);
        }

        WalkObjects(new PgpObjectFactory(clear), privateKeys, verificationRing, depth + 1, state);

        // MDC check: Verify() must be called on the same instance whose
        // GetDataStream was used, after the payload has been consumed.
        if (!target.IsIntegrityProtected() || !target.Verify())
        {
            throw new PgpHelperException("MDC integrity check failed — the encrypted payload does not match its hash.");
        }
    }

    private static void VerifySignatures(
        PgpSignatureList signatureList,
        PgpPublicKeyRing? verificationRing,
        DecryptState state)
    {
        if (signatureList.Count == 0)
        {
            return;
        }

        PgpSignature sig = signatureList[0];

        if (state.OpsArmed && state.PendingOps != null)
        {
            if (!state.PendingOps.Verify(sig))
            {
                throw new PgpHelperException("Signature verification failed — the message was not signed by the expected key, or it was modified.");
            }

            state.SignatureVerified = true;
            return;
        }

        if (state.PendingOps != null)
        {
            // Signature present but no verification ring supplied: policy is to skip.
            return;
        }

        // Standalone signature packet (no one-pass): verify against the data read so far.
        if (verificationRing == null || state.Data == null)
        {
            return;
        }

        PgpPublicKey signer = ResolveKey(verificationRing, sig.KeyId);
        sig.InitVerify(signer);
        sig.Update(state.Data, 0, state.Data.Length);
        if (!sig.Verify())
        {
            throw new PgpHelperException("Signature verification failed.");
        }

        state.SignatureVerified = true;
    }

    private static PgpPublicKey ResolveKey(PgpPublicKeyRing ring, long keyId)
    {
        try
        {
            return ring.GetPublicKey(keyId) ?? throw new PgpHelperException("Unknown signing key.");
        }
        catch (Exception ex) when (ex is PgpException or IOException)
        {
            throw new PgpHelperException($"The signing key (KeyId {keyId:X16}) is not in the verification ring.", ex);
        }
    }

    // ------------------------------------------------------------ fingerprints

    public static string FingerprintHex(PgpPublicKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        byte[] fingerprint = key.GetFingerprint();
        var sb = new StringBuilder(fingerprint.Length * 2);
        foreach (byte b in fingerprint)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }

    /// <summary>Strips separators (colons, spaces) and lowercases; keeps hex digits only.</summary>
    public static string NormalizeFingerprint(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);

        var sb = new StringBuilder(fingerprint.Length);
        foreach (char c in fingerprint)
        {
            if (Uri.IsHexDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Compares two fingerprints leniently: both must be non-empty and equal after
    /// normalization. Passbolt may report SHA-1 (40 hex) or SHA-256 (64 hex), so
    /// no length is enforced here.
    /// </summary>
    public static bool FingerprintsMatch(string a, string b)
    {
        string normalizedA = NormalizeFingerprint(a);
        string normalizedB = NormalizeFingerprint(b);
        return normalizedA.Length > 0 && normalizedA == normalizedB;
    }

    // ------------------------------------------------------------------ armor

    /// <summary>Applies ASCII armor (RFC 4880 §6) with a CRC24 checksum line.</summary>
    public static string ToArmor(byte[] data, string label)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrEmpty(label);

        string base64 = Convert.ToBase64String(data);
        uint crc = Crc24(data);

        var sb = new StringBuilder(base64.Length + 160);
        sb.Append("-----BEGIN ").Append(label).Append("-----").Append('\n');
        sb.Append("Version: RdpHero").Append('\n');
        sb.Append('\n');
        for (int i = 0; i < base64.Length; i += 64)
        {
            int length = Math.Min(64, base64.Length - i);
            sb.Append(base64, i, length).Append('\n');
        }

        sb.Append('=');
        sb.Append(Convert.ToBase64String(new[]
        {
            (byte)(crc >> 16),
            (byte)(crc >> 8),
            (byte)crc,
        }));
        sb.Append('\n');
        sb.Append("-----END ").Append(label).Append("-----").Append('\n');
        return sb.ToString();
    }

    public static uint Crc24(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        uint crc = Crc24Initial;
        foreach (byte b in data)
        {
            crc ^= (uint)b << 16;
            for (int i = 0; i < 8; i++)
            {
                crc <<= 1;
                if ((crc & 0x1000000) != 0)
                {
                    crc ^= Crc24Polynomial;
                }
            }
        }

        return crc & 0xFFFFFF;
    }

    private static Stream ToDecodedStream(byte[] data)
    {
        if (LooksArmored(data))
        {
            return new ArmoredInputStream(new MemoryStream(data));
        }

        return new MemoryStream(data);
    }

    private static bool LooksArmored(byte[] data)
    {
        int limit = Math.Min(data.Length, 1024);
        string head = Encoding.Latin1.GetString(data, 0, limit);
        return head.Contains("-----BEGIN", StringComparison.Ordinal);
    }
}