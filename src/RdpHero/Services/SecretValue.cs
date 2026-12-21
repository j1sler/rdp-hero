using System.Text;

namespace RdpHero.Services;

/// <summary>
/// Holds a secret (password, passphrase, key material) in memory only.
/// The value is stored as bytes so it can be zeroed on dispose, and
/// ToString() is redacted so it can never leak through string
/// interpolation or logging by accident.
/// </summary>
public sealed class SecretValue : IDisposable
{
    private byte[]? _data;
    private bool _disposed;

    public SecretValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _data = Encoding.UTF8.GetBytes(value);
    }

    // Borrowed by SSH.NET and OpenPGP. Dispose clears the same buffer.
    internal byte[] Utf8Bytes => _data ?? throw new ObjectDisposedException(nameof(SecretValue));

    private SecretValue(byte[] data) => _data = data;

    public bool HasValue => _data != null;

    /// <summary>Independent copy; disposing one does not clear the other.</summary>
    public SecretValue Copy()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new SecretValue(_data == null ? [] : (byte[])_data.Clone());
    }

    /// <summary>Returns the secret. Callers must not store or log the result.</summary>
    public string Expose()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_data == null)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(_data);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_data != null)
        {
            Array.Clear(_data, 0, _data.Length);
            _data = null;
        }
        GC.SuppressFinalize(this);
    }

    public override string ToString() => "[redacted]";
}