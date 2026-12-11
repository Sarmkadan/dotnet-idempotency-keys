namespace DotnetIdempotencyKeys;

/// <summary>Timestamp arithmetic for expiry and lock deadlines.</summary>
internal static class ExpiryMath
{
    /// <summary>
    /// Returns <paramref name="now"/> plus <paramref name="span"/>, or <see cref="DateTimeOffset.MaxValue"/> when the sum
    /// would fall past it, so an effectively unbounded span such as <see cref="TimeSpan.MaxValue"/> never throws.
    /// </summary>
    public static DateTimeOffset Add(DateTimeOffset now, TimeSpan span) =>
        span > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + span;
}
