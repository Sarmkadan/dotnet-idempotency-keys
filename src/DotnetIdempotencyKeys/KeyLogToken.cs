using System.Security.Cryptography;
using System.Text;

namespace DotnetIdempotencyKeys;

/// <summary>
/// Produces a fixed-width, non-reversible log identifier for a client-supplied idempotency key, so the raw key
/// (which may contain control characters or personal data) is never written to logs.
/// </summary>
internal static class KeyLogToken
{
    /// <summary>Returns <c>sha256:</c> followed by the first 8 lowercase hex characters of the SHA-256 of the UTF-8 key.</summary>
    /// <param name="key">The idempotency key.</param>
    public static string From(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "sha256:" + Convert.ToHexStringLower(hash)[..8];
    }
}
