namespace Scynett.Hubtel.Payments.Options;

public sealed class PendingTransactionsWorkerOptions
{
    /// <summary>
    /// Polling interval for checking pending transactions. Default: 1 minute.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Max number of pending items to check per run (prevents long loops). When more are due, each run
    /// takes the next slice, so a block of stuck transactions cannot starve the rest.
    /// </summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>
    /// How long to wait for the primary callback before polling status.
    /// </summary>
    public TimeSpan CallbackGracePeriod { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How old a transaction must be before a status of <c>Unpaid</c> is accepted as final.
    /// Hubtel reports <c>Unpaid</c> both for a payment the customer has not approved yet and for one that
    /// failed, so a younger transaction is left pending and checked again. Default: 15 minutes.
    /// </summary>
    public TimeSpan UnpaidGracePeriod { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long the worker keeps trying to resolve a transaction. Past this age it gives up, reports
    /// <c>Expired</c> to the registered handlers and removes the entry. Default: 24 hours.
    /// </summary>
    public TimeSpan MaxPendingAge { get; set; } = TimeSpan.FromHours(24);
}
