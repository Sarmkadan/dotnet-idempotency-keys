using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotnetIdempotencyKeys.Tests;

public sealed class LogRedactionTests
{
    private const string Secret = "secret-user@example.com";
    private const string Middleware = "DotnetIdempotencyKeys.IdempotencyMiddleware";

    [Fact]
    public async Task Mismatch_Log_DoesNotContainRawKey()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = CreateFactory(provider);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", Secret, """{"a":1}"""));
        var second = await client.SendAsync(Http.Post("/orders", Secret, """{"a":2}"""));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);

        var entries = provider.Entries.Where(e => e.Level == LogLevel.Warning && e.Category == Middleware).ToList();
        Assert.Single(entries);
        Assert.Contains("sha256:", entries[0].Message);
        AssertNoRawKey(provider);
    }

    [Fact]
    public async Task Replay_Log_DoesNotContainRawKey()
    {
        var provider = new CapturingLoggerProvider();
        using var factory = CreateFactory(provider);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Http.Post("/orders", Secret, """{"a":1}"""));
        var second = await client.SendAsync(Http.Post("/orders", Secret, """{"a":1}"""));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        var entries = provider.Entries.Where(e => e.Level == LogLevel.Debug && e.Category == Middleware).ToList();
        Assert.Single(entries);
        Assert.Contains("sha256:", entries[0].Message);
        AssertNoRawKey(provider);
    }

    [Fact]
    public void KeyLogToken_IsDeterministicAndFixedLength()
    {
        var token = KeyLogToken.From(Secret);

        Assert.Equal(token, KeyLogToken.From(Secret));
        Assert.Equal(15, token.Length);
        Assert.StartsWith("sha256:", token);
        Assert.Matches("^sha256:[0-9a-f]{8}$", token);
        Assert.NotEqual(token, KeyLogToken.From(Secret + "x"));
        Assert.NotEqual(KeyLogToken.From("a"), KeyLogToken.From("b"));
    }

    [Fact]
    public void KeyLogToken_ControlCharactersAreNotEchoed()
    {
        var token = KeyLogToken.From("secret-\nFORGED LINE\u001b[31m");

        Assert.Equal(15, token.Length);
        Assert.DoesNotContain('\n', token);
        Assert.DoesNotContain('\u001b', token);
        Assert.DoesNotContain("FORGED", token);
    }

    private static TestFactory CreateFactory(CapturingLoggerProvider provider) =>
        new(s => s.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(provider)));

    private static void AssertNoRawKey(CapturingLoggerProvider provider)
    {
        foreach (var entry in provider.Entries)
        {
            Assert.DoesNotContain("secret", entry.Message);
            Assert.DoesNotContain("example.com", entry.Message);
            Assert.DoesNotContain('\n', entry.Message);
            foreach (var value in entry.StateValues)
            {
                Assert.DoesNotContain("secret", value);
                Assert.DoesNotContain("example.com", value);
            }
        }
    }

    private sealed record LogEntry(string Category, LogLevel Level, string Message, IReadOnlyList<string> StateValues);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return _entries.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void Dispose()
        {
        }

        internal void Add(LogEntry entry)
        {
            lock (_entries)
            {
                _entries.Add(entry);
            }
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var values = new List<string>();
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        values.Add(pair.Value?.ToString() ?? string.Empty);
                    }
                }

                owner.Add(new LogEntry(category, logLevel, formatter(state, exception), values));
            }
        }
    }
}
