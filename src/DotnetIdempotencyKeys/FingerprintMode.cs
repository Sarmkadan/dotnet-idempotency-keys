namespace DotnetIdempotencyKeys;

/// <summary>Selects how the request body is turned into the fingerprint compared on retries.</summary>
public enum FingerprintMode
{
    /// <summary>Hashes the body bytes exactly as sent. Any change in whitespace or property order is a different request.</summary>
    Raw = 0,

    /// <summary>
    /// Hashes a canonical form of <c>application/json</c> bodies: object properties sorted by name, no insignificant
    /// whitespace, array order preserved, numbers kept as written. Other bodies, and <c>application/json</c> bodies
    /// that do not parse, are hashed as <see cref="Raw"/>.
    /// </summary>
    CanonicalJson = 1,
}
