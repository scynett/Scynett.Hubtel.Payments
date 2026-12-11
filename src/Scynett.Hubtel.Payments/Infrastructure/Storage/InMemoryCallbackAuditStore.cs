using System.Collections.Concurrent;

using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

namespace Scynett.Hubtel.Payments.Infrastructure.Storage;

/// <summary>
/// In-memory <see cref="ICallbackAuditStore"/> for development, tests and single-instance deployments
/// that can tolerate losing idempotency state on restart.
/// </summary>
/// <remarks>
/// State lives in this process only: it is lost on restart and is not shared between instances, so
/// behind a load balancer two instances can each process the same callback. Use a durable store
/// (for example the PostgreSQL package) in production. Entries are dropped after
/// <see cref="Retention"/> so the store does not grow without bound.
/// </remarks>
public sealed class InMemoryCallbackAuditStore : ICallbackAuditStore
{
    /// <summary>How long a claim is honoured before it is considered abandoned.</summary>
    public static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long a processed entry is kept for de-duplication.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private const int SweepEvery = 256;

    private sealed class AuditEntry
    {
        public bool IsProcessing { get; set; }
        public DateTimeOffset ClaimedAtUtc { get; set; }
        public DateTimeOffset LastTouchedUtc { get; set; }
        public ReceiveMoneyCallbackResult? Result { get; set; }
    }

    private readonly ConcurrentDictionary<string, AuditEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;
    private int _operations;

    public InMemoryCallbackAuditStore()
        : this(TimeProvider.System)
    {
    }

    public InMemoryCallbackAuditStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task<CallbackAuditStartResult> TryStartAsync(
        string transactionId,
        string payloadHash,
        string rawPayload,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        SweepOccasionally(now);

        var entry = _entries.GetOrAdd(transactionId, _ => new AuditEntry());

        lock (entry)
        {
            entry.LastTouchedUtc = now;

            if (entry.Result is { IsFinal: true })
            {
                return Task.FromResult(new CallbackAuditStartResult(false, entry.Result));
            }

            if (entry.IsProcessing && now - entry.ClaimedAtUtc < ClaimTimeout)
            {
                return Task.FromResult(new CallbackAuditStartResult(false, null));
            }

            entry.IsProcessing = true;
            entry.ClaimedAtUtc = now;
        }

        return Task.FromResult(new CallbackAuditStartResult(true, null));
    }

    public Task SaveResultAsync(
        string transactionId,
        ReceiveMoneyCallbackResult result,
        bool isSuccess,
        string responseCode,
        DateTimeOffset processedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var entry = _entries.GetOrAdd(transactionId, _ => new AuditEntry());

        lock (entry)
        {
            entry.IsProcessing = false;
            entry.Result = result;
            entry.LastTouchedUtc = _timeProvider.GetUtcNow();
        }

        return Task.CompletedTask;
    }

    public Task MarkFailureAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (_entries.TryGetValue(transactionId, out var entry))
        {
            lock (entry)
            {
                entry.IsProcessing = false;
            }
        }

        return Task.CompletedTask;
    }

    private void SweepOccasionally(DateTimeOffset now)
    {
        if (Interlocked.Increment(ref _operations) % SweepEvery != 0)
            return;

        foreach (var (key, entry) in _entries)
        {
            bool expired;
            lock (entry)
            {
                expired = now - entry.LastTouchedUtc > Retention
                    && !(entry.IsProcessing && now - entry.ClaimedAtUtc < ClaimTimeout);
            }

            if (expired)
                _entries.TryRemove(key, out _);
        }
    }
}
