using System.Security.Cryptography;

namespace Wallet.Core.Security;

/// <summary>
/// The parts of a raw API key once it has been split: the public key id and the secret bytes.
/// </summary>
public readonly record struct ParsedApiKey(Guid KeyId, byte[] Secret);

/// <summary>
/// Builds, parses and hashes raw API keys.
/// </summary>
/// <remarks>
/// A raw key looks like <c>wsk_&lt;key id, 32 hex&gt;_&lt;secret, 64 hex&gt;</c>. The database stores
/// only <c>SHA-256</c> of the 32 raw secret bytes, never the hex text. Hash comparison uses a
/// fixed-time check so the time taken does not reveal how much of a hash matched.
/// </remarks>
public static class ApiKeyFormat
{
    /// <summary>The HTTP header that carries the raw key.</summary>
    public const string HeaderName = "X-Api-Key";

    /// <summary>The text every raw key starts with.</summary>
    public const string Prefix = "wsk_";

    /// <summary>The number of random bytes in a secret.</summary>
    public const int SecretLength = 32;

    private const int KeyIdHexLength = 32;
    private const int SecretHexLength = SecretLength * 2;

    /// <summary>Creates a new random secret.</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretLength);

    /// <summary>Builds the raw key text with lowercase hex.</summary>
    public static string Format(Guid keyId, ReadOnlySpan<byte> secret) =>
        Prefix + keyId.ToString("N") + "_" + Convert.ToHexString(secret).ToLowerInvariant();

    /// <summary>
    /// Splits a raw key into its id and secret. Returns <c>false</c> for any malformed input and never throws.
    /// </summary>
    public static bool TryParse(string? raw, out ParsedApiKey key)
    {
        key = default;

        if (raw is null || !raw.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = raw[Prefix.Length..].Split('_');
        if (parts.Length != 2 || parts[0].Length != KeyIdHexLength || parts[1].Length != SecretHexLength)
        {
            return false;
        }

        if (!IsHex(parts[0]) || !IsHex(parts[1]))
        {
            return false;
        }

        key = new ParsedApiKey(Guid.ParseExact(parts[0], "N"), Convert.FromHexString(parts[1]));
        return true;
    }

    /// <summary>Returns <c>SHA-256</c> of the raw secret bytes.</summary>
    public static byte[] Hash(ReadOnlySpan<byte> secret) => SHA256.HashData(secret);

    /// <summary>Checks a secret against a stored hash in fixed time.</summary>
    public static bool Matches(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> storedHash) =>
        CryptographicOperations.FixedTimeEquals(Hash(secret), storedHash);

    private static bool IsHex(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
