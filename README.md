# dotnet-idempotency-keys

ASP.NET Core middleware and stores for Stripe-style `Idempotency-Key` handling.

## What

A client sends `Idempotency-Key: <unique value>` with a POST (or PATCH). The first request runs normally and
its response is stored. Any retry with the same key gets the stored response replayed byte-for-byte instead of
running the handler again.

| Situation | Result |
|---|---|
| First request with a key | Handler runs, response is cached |
| Retry with same key and same payload | Cached response replayed, `Idempotent-Replayed: true` |
| Same key, different payload / path | `422 Unprocessable Entity` |
| Same key while the first request is still running | `409 Conflict` with `Retry-After: 1` |
| Handler throws, returns 5xx, 408, 425 or 429, or body exceeds the cap | Key released, client may retry |
| Missing key on an endpoint that requires one | `400 Bad Request` |
| Key with control or non-ASCII characters | `400 Bad Request` |

The request fingerprint is a SHA-256 of method, path, query string and raw body.

## Why

Networks fail after the server has done the work but before the client sees the answer. Without idempotency
keys, a retried "create payment" creates two payments. This library gives API teams safe retries with a few
lines of setup, a storage abstraction, and race-safe semantics.

## Install

```bash
dotnet add package DotnetIdempotencyKeys
```

Targets .NET 10.

## Quick start

```csharp
using DotnetIdempotencyKeys;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddIdempotency(o =>
{
    o.Ttl = TimeSpan.FromHours(24);          // how long responses are replayable
    o.InFlightTimeout = TimeSpan.FromMinutes(1);
    o.MaxResponseBodyBytes = 256 * 1024;     // larger responses are not cached
    o.ReplayHeaders.Add("X-Request-Cost");   // extend the header allowlist
});

// Optional: persist keys in SQLite instead of process memory.
builder.Services.AddSqliteIdempotencyStore("Data Source=idempotency.db");

var app = builder.Build();
app.UseIdempotency(); // after routing/auth, before endpoints

app.MapPost("/orders", (Order order) => Results.Created($"/orders/{order.Id}", order))
   .RequireIdempotency();

app.MapPost("/payments", [Idempotent(RequireKey = true)] (Payment p) => Results.Ok(p));

app.Run();
```

For MVC, put `[Idempotent]` on a controller or action.

### Options

| Option | Default | Meaning |
|---|---|---|
| `HeaderName` | `Idempotency-Key` | Request header with the key |
| `ReplayedHeaderName` | `Idempotent-Replayed` | Header added to replays |
| `Ttl` | 24 h | Lifetime of a completed record |
| `InFlightTimeout` | 1 min | After this a stuck in-flight key can be reclaimed |
| `MaxKeyLength` | 255 | Longer keys get 400 |
| `MaxResponseBodyBytes` | 1 MiB | Responses above this are passed through uncached |
| `RequireKey` | false | Global default for missing keys |
| `CacheServerErrors` | false | Cache 5xx responses too |
| `NonCacheableStatusCodes` | 408, 425, 429 | Responses with these codes release the key instead of being cached |
| `FingerprintMode` | `Raw` | `Raw` hashes body bytes as sent; `CanonicalJson` ignores property order and whitespace in `application/json` bodies. Changing it makes retries of keys recorded under the old mode fail with 422 |
| `FingerprintHeaders` | empty | Request headers (e.g. `Content-Type`) included in the fingerprint, matched case-insensitively |
| `Methods` | POST, PATCH | Methods the middleware handles |
| `ReplayHeaders` | Content-Type, Content-Language, Location, ETag, Last-Modified, Cache-Control, Content-Encoding, Vary | Headers stored and replayed |
| `CleanupInterval` | 5 min | Background removal of expired records; zero disables |

Register response compression before `UseIdempotency` (outside it) so the cache stores the identity representation and a retry with a different `Accept-Encoding` is not served a gzip body.

### Stores

- `InMemoryIdempotencyStore` - default, single instance only.
- `SqliteIdempotencyStore` - ADO.NET via Microsoft.Data.Sqlite; schema is created automatically.
  `Data Source=:memory:` is supported for tests.

Implement `IIdempotencyStore` for anything else. `TryBeginAsync` must be atomic: exactly one caller may
receive `BeginOutcome.Started` for a live key.

## Build and test

```bash
dotnet build
dotnet test
```

## Roadmap

- v0.2: Redis and SQL Server stores, per-endpoint TTL and key scoping (per user / tenant), streaming-safe
  capture of large bodies, metrics.
- Later: `IDistributedCache` adapter, gRPC support, OpenAPI annotations for the header.

## License

MIT - see [LICENSE](LICENSE).
