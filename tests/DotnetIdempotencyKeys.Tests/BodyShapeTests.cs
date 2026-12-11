using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DotnetIdempotencyKeys.Tests;

public abstract class BodyShapeTestsBase
{
    protected abstract TestFactory CreateFactory(Action<IdempotencyOptions>? options = null);

    private const int LargeBodyBytes = 200 * 1024;

    [Fact]
    public async Task ChunkedBody_HandlerReceivesFullBody()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var sent = Encoding.UTF8.GetBytes("""{"a":1,"b":"chunked"}""");

        var response = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sent, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    [Fact]
    public async Task ChunkedBody_RetryReplays_SideEffectOnce()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var sent = Encoding.UTF8.GetBytes("""{"a":1,"b":"chunked"}""");

        var first = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));
        var second = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(sent, await first.Content.ReadAsByteArrayAsync());
        Assert.Equal(sent, await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    [Fact]
    public async Task EmptyBody_WithKey_Works_AndRetryReplays()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();

        var first = await client.SendAsync(NonSeekablePost("/echo", "k1", []));
        var second = await client.SendAsync(NonSeekablePost("/echo", "k1", []));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Empty(await first.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    [Fact]
    public async Task LargeBody_200KB_HandlerReceivesAllBytes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var sent = DeterministicBytes(LargeBodyBytes);

        var response = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));
        var echoed = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sent.Length, echoed.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(sent)), Convert.ToHexString(SHA256.HashData(echoed)));
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    [Fact]
    public async Task LargeBody_200KB_RetryReplaysExactBytes()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var sent = DeterministicBytes(LargeBodyBytes);

        await client.SendAsync(NonSeekablePost("/echo", "k1", sent));
        var second = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));

        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(sent, await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    [Fact]
    public async Task ChunkedAndContentLengthVariants_SameBytes_SameFingerprint()
    {
        using var factory = CreateFactory();
        var client = factory.CreateClient();
        var sent = Encoding.UTF8.GetBytes("""{"a":1,"b":"same"}""");

        var chunked = await client.SendAsync(NonSeekablePost("/echo", "k1", sent));
        var withLength = new HttpRequestMessage(HttpMethod.Post, "/echo")
        {
            Content = new ByteArrayContent(sent),
        };
        withLength.Headers.Add("Idempotency-Key", "k1");
        var second = await client.SendAsync(withLength);

        Assert.Equal(HttpStatusCode.OK, chunked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(sent, await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, factory.Effects.Get("echo"));
    }

    private static HttpRequestMessage NonSeekablePost(string path, string key, byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StreamContent(new NonSeekableStream(body)),
        };
        request.Content.Headers.ContentType = new("application/octet-stream");
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private static byte[] DeterministicBytes(int length)
    {
        // xorshift64 with a fixed seed: pseudo-random content that is identical on every run.
        var bytes = new byte[length];
        var state = 0x9E3779B97F4A7C15UL;
        for (var i = 0; i < bytes.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            bytes[i] = (byte)state;
        }

        return bytes;
    }

    /// <summary>Hides Length and Seek so the request body arrives with unknown length, as a chunked upload does.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

public sealed class InMemoryBodyShapeTests : BodyShapeTestsBase
{
    protected override TestFactory CreateFactory(Action<IdempotencyOptions>? options = null) =>
        TestFactory.InMemory(options);
}

public sealed class SqliteBodyShapeTests : BodyShapeTestsBase
{
    protected override TestFactory CreateFactory(Action<IdempotencyOptions>? options = null) =>
        TestFactory.Sqlite(options);
}
