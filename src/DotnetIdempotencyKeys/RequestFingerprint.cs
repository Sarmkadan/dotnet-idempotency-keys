using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    /// The path is <see cref="HttpRequest.PathBase"/> + <see cref="HttpRequest.Path"/> + query, so the same route
    /// under different base paths gets different fingerprints. The body is hashed from the start of the stream,
    /// even when an earlier middleware has already read it to the end.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task<string> ComputeAsync(HttpRequest request, CancellationToken cancellationToken = default) =>
        ComputeAsync(request, FingerprintMode.Raw, [], cancellationToken);

    /// <summary>
    /// Fingerprints an HTTP request using the configured body mode and header allowlist.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="mode">How the body is canonicalised.</param>
    /// <param name="headerNames">Request headers to include, matched case-insensitively.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static async Task<string> ComputeAsync(
        HttpRequest request,
        FingerprintMode mode,
        IEnumerable<string> headerNames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.EnableBuffering();
        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendPrefix(hash, request.Method, request.PathBase.ToString() + request.Path.ToString() + request.QueryString.ToString());
        AppendHeaders(hash, request.Headers, headerNames);

        if (mode == FingerprintMode.CanonicalJson && IsJson(request.ContentType))
        {
            using var buffered = new MemoryStream();
            await request.Body.CopyToAsync(buffered, cancellationToken);
            request.Body.Position = 0;
            var body = buffered.ToArray();
            var canonical = TryCanonicalize(body);
            hash.AppendData(canonical ?? body);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            hash.AppendData(chunk, 0, read);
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

    private static void AppendHeaders(IncrementalHash hash, IHeaderDictionary headers, IEnumerable<string> headerNames)
    {
        // Sorted so the order of the configured set does not affect the fingerprint.
        foreach (var name in headerNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(name.ToLowerInvariant()));
            hash.AppendData([0]);
            hash.AppendData(Encoding.UTF8.GetBytes(string.Join(",", headers[name].ToArray())));
            hash.AppendData([0]);
        }
    }

    private static bool IsJson(string? contentType)
    {
        var mediaType = contentType?.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the canonical UTF-8 JSON for <paramref name="body"/>, or <c>null</c> when it is not valid JSON.
    /// Object properties are sorted ordinally, whitespace is dropped, and numbers keep their original spelling.
    /// </summary>
    private static byte[]? TryCanonicalize(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var output = new ArrayBufferWriter<byte>(body.Length);
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = false }))
            {
                WriteCanonical(writer, document.RootElement);
            }

            return output.WrittenSpan.ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText());
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}
