using System.Text;

namespace DotnetIdempotencyKeys.Tests;

internal static class Http
{
    public static HttpRequestMessage Post(string path, string? key, string body = "{}", string method = "POST")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }
}
