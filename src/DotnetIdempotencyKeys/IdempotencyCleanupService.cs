using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotnetIdempotencyKeys;

/// <summary>Background service that periodically removes expired idempotency records.</summary>
public sealed partial class IdempotencyCleanupService : BackgroundService
{
    private readonly IIdempotencyStore _store;
    private readonly IdempotencyOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdempotencyCleanupService> _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="store">The key store.</param>
    /// <param name="options">The options.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public IdempotencyCleanupService(IIdempotencyStore store, IOptions<IdempotencyOptions> options, TimeProvider time, ILogger<IdempotencyCleanupService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Runs a single cleanup pass and returns the number of removed records.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var removed = await _store.RemoveExpiredAsync(_time.GetUtcNow(), cancellationToken);
        if (removed > 0)
        {
            LogRemoved(_logger, removed);
        }

        return removed;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.CleanupInterval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(_options.CleanupInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Removed {Count} expired idempotency records")]
    private static partial void LogRemoved(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Idempotency cleanup pass failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
