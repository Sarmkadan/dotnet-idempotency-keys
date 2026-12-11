using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DotnetIdempotencyKeys.Tests;

public class CaptureStreamTests
{
    private static readonly byte[] Source = Enumerable.Range(0, 30).Select(i => (byte)i).ToArray();
    private static readonly byte[] Expected = Source[10..20];

    public static IEnumerable<object[]> WriteOverloads() =>
    [
        ["byte[]"],
        ["span"],
        ["async-array"],
        ["async-memory"],
    ];

    [Theory]
    [MemberData(nameof(WriteOverloads))]
    public async Task AllWriteOverloads_ForwardAndCapture(string overload)
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 64);

        switch (overload)
        {
            case "byte[]":
                capture.Write(Source, 10, 10);
                break;
            case "span":
                capture.Write(Source.AsSpan(10, 10));
                break;
            case "async-array":
                // The array overload is the one under test, so CA1835 does not apply here.
#pragma warning disable CA1835
                await capture.WriteAsync(Source, 10, 10, CancellationToken.None);
#pragma warning restore CA1835
                break;
            case "async-memory":
                await capture.WriteAsync(Source.AsMemory(10, 10), CancellationToken.None);
                break;
            default:
                throw new InvalidOperationException(overload);
        }

        Assert.Equal(Expected, inner.ToArray());
        Assert.Equal(Expected, capture.Captured);
        Assert.False(capture.Overflowed);
    }

    [Fact]
    public void WriteByte_IsForwardedAndCaptured()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 8);

        capture.WriteByte(0xAB);

        Assert.Equal(new byte[] { 0xAB }, inner.ToArray());
        Assert.Equal(new byte[] { 0xAB }, capture.Captured);
    }

    [Fact]
    public void ExactlyAtLimit_IsCapturedAndNotOverflowed()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 16);

        capture.Write(Source, 0, 8);
        capture.Write(Source, 8, 8);

        Assert.False(capture.Overflowed);
        Assert.Equal(Source[..16], capture.Captured);
        Assert.Equal(Source[..16], inner.ToArray());
    }

    [Fact]
    public void OneByteOverLimit_OverflowsAndClearsCapture()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 16);

        capture.Write(Source, 0, 8);
        capture.Write(Source, 8, 9);

        Assert.True(capture.Overflowed);
        Assert.Empty(capture.Captured);
        Assert.Equal(17, inner.Length);
    }

    [Fact]
    public void WritesAfterOverflow_AreStillForwarded()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 4);

        capture.Write(Source, 0, 5);
        capture.Write(Source, 5, 5);
        capture.WriteByte(0xFF);

        Assert.True(capture.Overflowed);
        Assert.Empty(capture.Captured);
        Assert.Equal(11, inner.Length);
        Assert.Equal(Source[..10].Append((byte)0xFF).ToArray(), inner.ToArray());
    }

    [Fact]
    public void LimitZero_NoWrites_IsEmptyAndNotOverflowed()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 0);

        Assert.False(capture.Overflowed);
        Assert.Empty(capture.Captured);
        Assert.Empty(inner.ToArray());
    }

    [Fact]
    public void LimitZero_ZeroLengthWrite_DoesNotOverflow()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 0);

        capture.Write(Source, 0, 0);

        Assert.False(capture.Overflowed);
        Assert.Empty(capture.Captured);
    }

    [Fact]
    public void LimitZero_OneByte_Overflows()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 0);

        capture.WriteByte(1);

        Assert.True(capture.Overflowed);
        Assert.Empty(capture.Captured);
        Assert.Equal(new byte[] { 1 }, inner.ToArray());
    }

    [Fact]
    public async Task Flush_And_FlushAsync_AreForwarded()
    {
        var inner = new CountingStream();
        using var capture = new CaptureStream(inner, limit: 8);

        capture.Flush();
        await capture.FlushAsync(CancellationToken.None);

        Assert.Equal(1, inner.FlushCount);
        Assert.Equal(1, inner.FlushAsyncCount);
    }

    [Fact]
    public void Capabilities_AreWriteOnly()
    {
        using var capture = new CaptureStream(new MemoryStream(), limit: 8);

        Assert.True(capture.CanWrite);
        Assert.False(capture.CanRead);
        Assert.False(capture.CanSeek);
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Seek")]
    [InlineData("SetLength")]
    [InlineData("Length")]
    [InlineData("Position-get")]
    [InlineData("Position-set")]
    public void UnsupportedMembers_Throw(string member)
    {
        using var capture = new CaptureStream(new MemoryStream(), limit: 8);

        Assert.Throws<NotSupportedException>(() =>
        {
            switch (member)
            {
                case "Read":
                    // Read must throw before any byte count is returned, so CA2022 does not apply.
#pragma warning disable CA2022
                    capture.Read(new byte[1], 0, 1);
#pragma warning restore CA2022
                    break;
                case "Seek":
                    capture.Seek(0, SeekOrigin.Begin);
                    break;
                case "SetLength":
                    capture.SetLength(0);
                    break;
                case "Length":
                    _ = capture.Length;
                    break;
                case "Position-get":
                    _ = capture.Position;
                    break;
                case "Position-set":
                    capture.Position = 0;
                    break;
                default:
                    throw new InvalidOperationException(member);
            }
        });
    }

    [Fact]
    public void Dispose_DoesNotDisposeInner()
    {
        var inner = new MemoryStream();
        var capture = new CaptureStream(inner, limit: 8);

        capture.Dispose();
        inner.WriteByte(1);

        Assert.Equal(new byte[] { 1 }, inner.ToArray());
    }

    [Fact]
    public void Captured_ReturnsIndependentCopy()
    {
        var inner = new MemoryStream();
        using var capture = new CaptureStream(inner, limit: 8);
        capture.Write(Source, 0, 4);

        var first = capture.Captured;
        first[0] = 0xEE;
        var second = capture.Captured;

        Assert.Equal(Source[..4], second);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int FlushCount { get; private set; }

        public int FlushAsyncCount { get; private set; }

        public override void Flush()
        {
            FlushCount++;
            base.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            // Not calling base: MemoryStream.FlushAsync routes back into the virtual Flush and would double-count.
            FlushAsyncCount++;
            return Task.CompletedTask;
        }
    }
}
