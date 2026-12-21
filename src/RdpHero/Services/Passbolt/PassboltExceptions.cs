namespace RdpHero.Services.Passbolt;

/// <summary>Base for all Passbolt-related failures. Never carries secret values.</summary>
public class PassboltException : Exception
{
    public PassboltException(string message) : base(message)
    {
    }

    public PassboltException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>HTTP call to the Passbolt server failed (non-2xx, network, timeout).</summary>
public sealed class PassboltApiException : PassboltException
{
    public PassboltApiException(string message) : base(message)
    {
    }

    public PassboltApiException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>HTTP status code, or 0 when the request never completed.</summary>
    public int StatusCode { get; init; }
}

/// <summary>Configuration is incomplete or invalid (missing server URL, user id, imported key…).</summary>
public sealed class PassboltConfigurationException : PassboltException
{
    public PassboltConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>Security invariant violated: fingerprint mismatch, bad signature, failed integrity check.</summary>
public sealed class PassboltSecurityException : PassboltException
{
    public PassboltSecurityException(string message) : base(message)
    {
    }

    public PassboltSecurityException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>OpenPGP processing failed (bad key file, wrong passphrase, parse error…).</summary>
public sealed class PgpHelperException : PassboltException
{
    public PgpHelperException(string message) : base(message)
    {
    }

    public PgpHelperException(string message, Exception inner) : base(message, inner)
    {
    }
}