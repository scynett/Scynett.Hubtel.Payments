using System.Diagnostics.CodeAnalysis;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;
using Scynett.Hubtel.Payments.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Infrastructure.Storage;
using Scynett.Hubtel.Payments.Options;

namespace Scynett.Hubtel.Payments.Infrastructure.BackgroundWorkers;

/// <summary>
/// Resolves pending payments by asking Hubtel's Transaction Status API, for the cases where the callback
/// never arrived or the initiation never got an answer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Behaviour change (payment safety):</b> the worker used to delete a pending entry as soon as it saw a
/// final status and tell nobody, so a payment whose callback was lost was never reported to the
/// application. It now reports every outcome to the registered
/// <see cref="IPendingTransactionResolvedHandler"/>s and removes the entry only after they have all
/// completed. If a handler throws, the entry stays and is reported again on a later poll.
/// </para>
/// </remarks>
internal sealed class PendingTransactionsWorker : BackgroundService
{
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IPendingTransactionsStore? _store;
    private readonly IDirectReceiveMoney? _directReceiveMoney;
    private readonly IReadOnlyList<IPendingTransactionResolvedHandler>? _handlers;
    private readonly IOptions<PendingTransactionsWorkerOptions> _options;
    private readonly ILogger<PendingTransactionsWorker> _logger;
    private readonly TimeProvider _timeProvider;

    // Where the next batch starts when more transactions are due than fit in one batch.
    private int _cursor;

    // Production constructor (used by DI)
    public PendingTransactionsWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<PendingTransactionsWorkerOptions> options,
        ILogger<PendingTransactionsWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _timeProvider = TimeProvider.System;
    }

    // Test constructor
    internal PendingTransactionsWorker(
        IPendingTransactionsStore store,
        IDirectReceiveMoney directReceiveMoney,
        IOptions<PendingTransactionsWorkerOptions> options,
        ILogger<PendingTransactionsWorker> logger,
        IEnumerable<IPendingTransactionResolvedHandler>? handlers = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _directReceiveMoney = directReceiveMoney;
        _handlers = handlers?.ToList() ?? [];
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollInterval = _options.Value.PollInterval;

        PendingTransactionsWorkerLogMessages.Started(_logger, pollInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            await ProcessBatchAsync(stoppingToken).ConfigureAwait(false);

            try
            {
                await Task.Delay(pollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Background worker must swallow exceptions and continue polling.")]
    internal async Task ProcessBatchAsync(CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
            return;

        var options = _options.Value;

        try
        {
            using var scope = _scopeFactory?.CreateScope();

            var store = _store
                ?? scope!.ServiceProvider.GetRequiredService<IPendingTransactionsStore>();

            var directReceiveMoney = _directReceiveMoney
                ?? scope!.ServiceProvider.GetRequiredService<IDirectReceiveMoney>();

            var handlers = _handlers
                ?? scope!.ServiceProvider.GetServices<IPendingTransactionResolvedHandler>().ToList();

            var pending = await store.GetAllAsync(stoppingToken)
                                     .ConfigureAwait(false);

            PendingTransactionsWorkerLogMessages.Polling(_logger, pending.Count);

            foreach (var transaction in SelectBatch(pending, options))
            {
                if (stoppingToken.IsCancellationRequested)
                    break;

                try
                {
                    await ProcessTransactionAsync(
                            transaction,
                            store,
                            directReceiveMoney,
                            handlers,
                            options,
                            stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PendingTransactionsWorkerLogMessages.ProcessingError(
                        _logger,
                        ex,
                        transaction.HubtelTransactionId);
                }
            }
        }
        catch (Exception ex)
        {
            PendingTransactionsWorkerLogMessages.LoopError(_logger, ex);
        }
    }

    /// <summary>
    /// Picks the transactions to check this run: those past the callback grace period, at most
    /// <c>BatchSize</c> of them. When more are due than fit, consecutive runs take consecutive slices,
    /// so transactions that cannot be resolved do not keep the others from ever being checked.
    /// </summary>
    private List<PendingTransaction> SelectBatch(
        IReadOnlyList<PendingTransaction> pending,
        PendingTransactionsWorkerOptions options)
    {
        var now = _timeProvider.GetUtcNow();
        var due = new List<PendingTransaction>(pending.Count);

        foreach (var transaction in pending)
        {
            if (string.IsNullOrWhiteSpace(transaction.HubtelTransactionId))
            {
                PendingTransactionsWorkerLogMessages.StatusFailed(
                    _logger,
                    "unknown",
                    "MissingTransactionId",
                    "Pending transaction is missing HubtelTransactionId.");
                continue;
            }

            if (now - transaction.CreatedAtUtc < options.CallbackGracePeriod)
            {
                PendingTransactionsWorkerLogMessages.TooEarly(_logger, transaction.HubtelTransactionId);
                continue;
            }

            due.Add(transaction);
        }

        var batchSize = options.BatchSize;
        if (batchSize <= 0 || due.Count <= batchSize)
        {
            _cursor = 0;
            return due;
        }

        var start = _cursor % due.Count;
        var batch = new List<PendingTransaction>(batchSize);
        for (var i = 0; i < batchSize; i++)
        {
            batch.Add(due[(start + i) % due.Count]);
        }

        _cursor = (start + batchSize) % due.Count;
        return batch;
    }

    private async Task ProcessTransactionAsync(
        PendingTransaction transaction,
        IPendingTransactionsStore store,
        IDirectReceiveMoney directReceiveMoney,
        IReadOnlyList<IPendingTransactionResolvedHandler> handlers,
        PendingTransactionsWorkerOptions options,
        CancellationToken stoppingToken)
    {
        var key = transaction.HubtelTransactionId;
        var age = _timeProvider.GetUtcNow() - transaction.CreatedAtUtc;

        // A provisional entry (initiation never got an answer) is only known by its client reference.
        var isProvisional = PendingTransactionKeys.TryGetClientReference(key, out var provisionalReference);
        var query = isProvisional
            ? new TransactionStatusQuery(ClientReference: provisionalReference)
            : new TransactionStatusQuery(HubtelTransactionId: key);

        var result = await directReceiveMoney
            .CheckStatusAsync(query, stoppingToken)
            .ConfigureAwait(false);

        TransactionStatusResult? status = null;
        PendingTransactionOutcome? outcome = null;

        if (result.IsFailure)
        {
            PendingTransactionsWorkerLogMessages.StatusFailed(
                _logger,
                key,
                result.Error.Code,
                result.Error.Description);
        }
        else
        {
            status = result.Value;
            outcome = MapOutcome(status.Status, age, options);

            if (outcome is null)
            {
                PendingTransactionsWorkerLogMessages.StillPending(_logger, key, status.Status);
            }
        }

        if (outcome is null)
        {
            if (age < options.MaxPendingAge)
                return;

            // Out of time. This is "unknown", not "failed", and is reported as such.
            outcome = PendingTransactionOutcome.Expired;
        }

        var clientReference = isProvisional ? provisionalReference : transaction.ClientReference;
        var resolution = new PendingTransactionResolution(
            ClientReference: !string.IsNullOrWhiteSpace(status?.ClientReference) ? status.ClientReference : clientReference,
            HubtelTransactionId: !string.IsNullOrWhiteSpace(status?.TransactionId)
                ? status.TransactionId
                : isProvisional ? null : key,
            Outcome: outcome.Value,
            Status: status);

        // Tell the application first; stop tracking only once every handler has accepted the outcome.
        foreach (var handler in handlers)
        {
            await handler.OnResolvedAsync(resolution, stoppingToken).ConfigureAwait(false);
        }

        await store.RemoveAsync(key, stoppingToken).ConfigureAwait(false);

        if (outcome == PendingTransactionOutcome.Expired)
        {
            PendingTransactionsWorkerLogMessages.Expired(_logger, key, age);
        }
        else
        {
            PendingTransactionsWorkerLogMessages.Completed(_logger, key, status?.Status ?? "Unknown");
        }
    }

    private static PendingTransactionOutcome? MapOutcome(
        string status,
        TimeSpan age,
        PendingTransactionsWorkerOptions options)
    {
        if (status.Equals("paid", StringComparison.OrdinalIgnoreCase)
            || status.Equals("success", StringComparison.OrdinalIgnoreCase))
        {
            return PendingTransactionOutcome.Paid;
        }

        if (status.Equals("refunded", StringComparison.OrdinalIgnoreCase))
            return PendingTransactionOutcome.Refunded;

        if (status.Equals("unpaid", StringComparison.OrdinalIgnoreCase)
            || status.Equals("failed", StringComparison.OrdinalIgnoreCase))
        {
            // "Unpaid" also describes a prompt the customer has not approved yet.
            return age >= options.UnpaidGracePeriod ? PendingTransactionOutcome.Unpaid : null;
        }

        return null;
    }
}
