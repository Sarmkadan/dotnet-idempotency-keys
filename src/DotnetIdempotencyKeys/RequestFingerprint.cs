using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace DotnetIdempotencyKeys;

/// <summary>Computes a stable SHA-256 fingerprint of a request's method, path, query and body.</summary>
public static class RequestFingerprint
{
    /// <summary>Fingerprints the given request parts.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="pathAndQuery">Request path including the query string.</param>
    /// <param name="body">Raw request body.</param>
    public static string Compute(string method, string pathAndQuery, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPrefix(hash, method, pathAndQuery);
        hash.AppendData(body);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Fingerprints an HTTP request. The body is buffered and rewound so downstream handlers can still read it.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task<string> ComputeAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPrefix(hash, request.Method, request.Path.ToString() + request.QueryString.ToString());
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        request.Body.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendPrefix(IncrementalHash hash, string method, string pathAndQuery)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(method.ToUpperInvariant()));
        hash.AppendData([0]);
        hash.AppendData(Encoding.UTF8.GetBytes(pathAndQuery));
        hash.AppendData([0]);
    }
}
