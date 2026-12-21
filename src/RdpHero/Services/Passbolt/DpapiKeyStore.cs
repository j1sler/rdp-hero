using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using RdpHero.Services;

namespace RdpHero.Services.Passbolt;

/// <summary>
/// Stores the user's Passbolt private key (armored OpenPGP secret key) in
/// %APPDATA%\RdpHero\passbolt\passbolt-user-key.dpapi, protected with
/// DPAPI (CryptProtectData, CurrentUser scope). The plaintext key material
/// never touches the disk unencrypted, and is zeroed after protection.
/// </summary>
public sealed class DpapiKeyStore
{
    private const int CryptProtectUiForbidden = 0x01;
    private const string KeyDescription = "RdpHero Passbolt user key";

    private readonly string _directory;

    public DpapiKeyStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(ConfigService.AppDataDir, "passbolt");
    }

    /// <summary>Full path of the DPAPI-protected key file.</summary>
    public string KeyFilePath => Path.Combine(_directory, "passbolt-user-key.dpapi");

    public bool Exists => File.Exists(KeyFilePath);

    /// <summary>
    /// Protects <paramref name="keyMaterial"/> (the armored secret key text)
    /// with DPAPI and writes it atomically. The plaintext bytes are zeroed
    /// before returning.
    /// </summary>
    public void Save(SecretValue keyMaterial)
    {
        ArgumentNullException.ThrowIfNull(keyMaterial);

        byte[] plain = keyMaterial.Utf8Bytes.ToArray();
        IntPtr plainPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            plainPtr = Marshal.AllocHGlobal(plain.Length);
            Marshal.Copy(plain, 0, plainPtr, plain.Length);

            var input = new DataBlob { cbData = plain.Length, pbData = plainPtr };
            var entropy = new DataBlob();
            var output = default(DataBlob);

            if (!CryptProtectData(ref input, KeyDescription, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref output))
            {
                throw new PassboltException(
                    $"DPAPI CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            try
            {
                outputPtr = output.pbData;
                byte[] protectedBytes = CopyFromBlob(output);

                Directory.CreateDirectory(_directory);
                string tmpPath = KeyFilePath + ".tmp";
                File.WriteAllBytes(tmpPath, protectedBytes);
                File.Move(tmpPath, KeyFilePath, overwrite: true);
            }
            finally
            {
                if (outputPtr != IntPtr.Zero)
                {
                    LocalFree(outputPtr);
                }
            }
        }
        finally
        {
            if (plainPtr != IntPtr.Zero)
            {
                Array.Clear(plain);
                Marshal.Copy(plain, 0, plainPtr, plain.Length);
                Marshal.FreeHGlobal(plainPtr);
            }

            Array.Clear(plain, 0, plain.Length);
        }
    }

    /// <summary>
    /// Reads and unprotects the key file. Throws <see cref="PassboltConfigurationException"/>
    /// when no key has been imported, and <see cref="PassboltException"/> when the
    /// file cannot be decrypted (wrong user, corrupted file).
    /// </summary>
    public SecretValue Load()
    {
        if (!Exists)
        {
            throw new PassboltConfigurationException(
                "No Passbolt private key has been imported yet. Run the Passbolt setup first.");
        }

        byte[] protectedBytes = File.ReadAllBytes(KeyFilePath);
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            inputPtr = Marshal.AllocHGlobal(protectedBytes.Length);
            Marshal.Copy(protectedBytes, 0, inputPtr, protectedBytes.Length);

            var input = new DataBlob { cbData = protectedBytes.Length, pbData = inputPtr };
            var entropy = new DataBlob();
            var output = default(DataBlob);

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 0, ref output))
            {
                throw new PassboltException(
                    $"DPAPI CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}). " +
                    "The key file was protected by a different Windows user or is corrupted.");
            }

            try
            {
                outputPtr = output.pbData;
                byte[] plain = CopyFromBlob(output);
                try { return new SecretValue(Encoding.UTF8.GetString(plain)); }
                finally
                {
                    Array.Clear(plain);
                    Marshal.Copy(plain, 0, outputPtr, plain.Length);
                }
            }
            finally
            {
                if (outputPtr != IntPtr.Zero)
                {
                    LocalFree(outputPtr);
                }
            }
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            Array.Clear(protectedBytes, 0, protectedBytes.Length);
        }
    }

    /// <summary>Removes the protected key file (no-op when absent).</summary>
    public void Delete()
    {
        if (File.Exists(KeyFilePath))
        {
            File.Delete(KeyFilePath);
        }
    }

    private static byte[] CopyFromBlob(DataBlob blob)
    {
        if (blob.pbData == IntPtr.Zero || blob.cbData <= 0)
        {
            throw new PassboltException("DPAPI returned an empty data blob.");
        }

        var result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}