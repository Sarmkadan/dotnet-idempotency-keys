using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace DotnetIdempotencyKeys.Tests;

// Seeded property-style checks for RequestFingerprint.Compute and ComputeAsync. Every random input comes from a
// fixed seed, so a failing run reproduces exactly; the assertion message carries the counter-example.
public class FingerprintPropertyTests
{
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private static readonly string Printable = string.Concat(Enumerable.Range(0x20, 0x5F).Select(c => (char)c));

    [Fact]
    public void Compute_Format_Is64LowercaseHex()
    {
        var random = new Random(1001);
        for (var i = 0; i < 200; i++)
        {
            var method = RandomText(random, Letters, 1, 8);
            var path = "/" + RandomText(random, Printable, 0, 40);
            var body = RandomBytes(random, 0, 256);

            var hash = RequestFingerprint.Compute(method, path, body);

            Assert.True(
                Regex.IsMatch(hash, "^[0-9a-f]{64}$"),
                $"Counter-example: method={Quote(method)} path={Quote(path)} body={Convert.ToHexString(body)} hash={hash}");
        }
    }

    [Fact]
    public void Compute_IsDeterministic()
    {
        var random = new Random(1002);
        for (var i = 0; i < 200; i++)
        {
            var method = RandomText(random, Letters, 1, 8);
            var path = "/" + RandomText(random, Printable, 0, 40);
            var body = RandomBytes(random, 0, 256);

            var first = RequestFingerprint.Compute(method, path, body);
            var second = RequestFingerprint.Compute(method, path, body);

            Assert.True(
                first == second,
                $"Counter-example: method={Quote(method)} path={Quote(path)} body={Convert.ToHexString(body)} first={first} second={second}");
        }
    }

    [Fact]
    public void Compute_AnySingleByteFlipInBody_ChangesFingerprint()
    {
        var random = new Random(1003);
        for (var i = 0; i < 300; i++)
        {
            var body = RandomBytes(random, 1, 4096);
            var index = random.Next(body.Length);
            var bit = random.Next(8);
            var flipped = (byte[])body.Clone();
            flipped[index] ^= (byte)(1 << bit);

            var original = RequestFingerprint.Compute("POST", "/p", body);
            var mutated = RequestFingerprint.Compute("POST", "/p", flipped);

            Assert.True(
                original != mutated,
                $"Counter-example: iteration={i} length={body.Length} flippedByte={index} flippedBit={bit} body={Convert.ToHexString(body)}");
        }
    }

    [Fact]
    public void Compute_MovingBoundaryBetweenPathAndBody_ChangesFingerprint()
    {
        var random = new Random(1004);
        for (var n = 0; n < 20; n++)
        {
            var s = RandomText(random, Printable, 2, 40);
            var hashes = new string[s.Length + 1];
            for (var i = 0; i <= s.Length; i++)
            {
                hashes[i] = RequestFingerprint.Compute("POST", s[..i], Encoding.UTF8.GetBytes(s[i..]));
            }

            for (var i = 0; i < hashes.Length; i++)
            {
                for (var j = i + 1; j < hashes.Length; j++)
                {
                    Assert.True(
                        hashes[i] != hashes[j],
                        $"Counter-example: s={Quote(s)} splits {i} and {j} both hash to {hashes[i]}");
                }
            }
        }
    }

    [Fact]
    public void Compute_MovingBoundaryBetweenMethodAndPath_ChangesFingerprint()
    {
        var baseline = RequestFingerprint.Compute("POST", "X/a", "x"u8);

        Assert.NotEqual(baseline, RequestFingerprint.Compute("POSTX", "/a", "x"u8));

        var random = new Random(1005);
        for (var i = 0; i < 100; i++)
        {
            // Uppercase only, so ToUpperInvariant does not merge different splits.
            var text = RandomText(random, "ABCDEFGHIJKLMNOPQRSTUVWXYZ/", 2, 16);
            var first = random.Next(text.Length + 1);
            var second = random.Next(text.Length + 1);
            if (first == second)
            {
                continue;
            }

            var a = RequestFingerprint.Compute(text[..first], text[first..], "x"u8);
            var b = RequestFingerprint.Compute(text[..second], text[second..], "x"u8);

            Assert.True(
                a != b,
                $"Counter-example: text={Quote(text)} splits {first} and {second} both hash to {a}");
        }
    }

    [Fact]
    public void Compute_MethodCasing_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            // In tr-TR, "link".ToUpper() is "LİNK" (dotted capital I), so a culture-sensitive upper-casing would fail here.
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            Assert.Equal(RequestFingerprint.Compute("LINK", "/a", "x"u8), RequestFingerprint.Compute("link", "/a", "x"u8));
            Assert.Equal(RequestFingerprint.Compute("PATCH", "/a", "x"u8), RequestFingerprint.Compute("patch", "/a", "x"u8));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Compute_PathIsCaseSensitive()
    {
        Assert.NotEqual(RequestFingerprint.Compute("POST", "/Orders", "x"u8), RequestFingerprint.Compute("POST", "/orders", "x"u8));
    }

    [Fact]
    public void Compute_NonAsciiPath_IsStable()
    {
        const string path = "/заказы?q=日本";

        var first = RequestFingerprint.Compute("POST", path, "x"u8);
        var second = RequestFingerprint.Compute("POST", path, "x"u8);

        Assert.Equal(first, second);
        Assert.NotEqual(first, RequestFingerprint.Compute("POST", "/заказы?q=日", "x"u8));
    }

    [Fact]
    public async Task ComputeAsync_MatchesCompute_ForChunkedBodies()
    {
        var random = new Random(1006);
        foreach (var size in new[] { 0, 1, 16383, 16384, 16385, 70000 })
        {
            var bytes = RandomBytes(random, size, size);
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/p";
            context.Request.Body = new DribbleStream(bytes, new Random(size));

            var streamed = await RequestFingerprint.ComputeAsync(context.Request, CancellationToken.None);

            Assert.True(
                streamed == RequestFingerprint.Compute("POST", "/p", bytes),
                $"Counter-example: size={size} body={Convert.ToHexString(bytes)} streamed={streamed}");

            using var readBack = new MemoryStream();
            await context.Request.Body.CopyToAsync(readBack);
            Assert.True(
                readBack.ToArray().AsSpan().SequenceEqual(bytes),
                $"Body not rewound after hashing: size={size} readBackLength={readBack.Length}");
        }
    }

    [Fact]
    public async Task ComputeAsync_CancelledToken_Throws()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/p";
        context.Request.Body = new MemoryStream("body"u8.ToArray());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RequestFingerprint.ComputeAsync(context.Request, cts.Token));
    }

    private static string RandomText(Random random, string alphabet, int minLength, int maxLength)
    {
        var length = random.Next(minLength, maxLength + 1);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[random.Next(alphabet.Length)];
        }

        return new string(chars);
    }

    private static byte[] RandomBytes(Random random, int minLength, int maxLength)
    {
        var bytes = new byte[random.Next(minLength, maxLength + 1)];
        random.NextBytes(bytes);
        return bytes;
    }

    private static string Quote(string value) => "\"" + value + "\"";

    /// <summary>A non-seekable read-only stream that returns between 1 and 7 bytes per read.</summary>
    private sealed class DribbleStream : Stream
    {
        private readonly byte[] _data;
        private readonly Random _random;
        private int _position;

        public DribbleStream(byte[] data, Random random)
        {
            _data = data;
            _random = random;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, _random.Next(1, 8)), _data.Length - _position);
            _data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
