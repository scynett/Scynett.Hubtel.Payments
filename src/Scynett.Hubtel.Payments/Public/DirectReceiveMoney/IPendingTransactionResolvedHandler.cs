using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;

namespace Scynett.Hubtel.Payments.DirectReceiveMoney;

/// <summary>
/// Implemented by the consuming application to learn the outcome of a payment that the pending
/// transactions worker resolved — that is, a payment whose callback never arrived or whose initiation
/// never got an answer from Hubtel.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is <b>at least once</b>. If a handler throws, the transaction stays pending and the handler
/// is invoked again on a later poll. The same payment may also be reported both here and through the
/// callback endpoint when the two race. Handlers must therefore be idempotent.
/// </para>
/// <para>Handlers are resolved from a fresh DI scope per poll, so scoped dependencies are safe.</para>
/// </remarks>
public interface IPendingTransactionResolvedHandler
{
    Task OnResolvedAsync(
        PendingTransactionResolution resolution,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The outcome the pending transactions worker established for a payment.
/// </summary>
/// <param name="ClientReference">The client reference the payment was initiated with.</param>
/// <param name="HubtelTransactionId">
/// Hubtel's transaction id, when known. It is <see langword="null"/> for a payment whose initiation never
/// got an answer and which Hubtel's status API did not identify.
/// </param>
/// <param name="Outcome">What happened to the payment.</param>
/// <param name="Status">
/// The status Hubtel reported. <see langword="null"/> when <paramref name="Outcome"/> is
/// <see cref="PendingTransactionOutcome.Expired"/> and no status could be obtained.
/// </param>
public sealed record PendingTransactionResolution(
    string ClientReference,
    string? HubtelTransactionId,
    PendingTransactionOutcome Outcome,
    TransactionStatusResult? Status);

public enum PendingTransactionOutcome
{
    /// <summary>Hubtel reports the payment as paid.</summary>
    Paid = 0,

    /// <summary>Hubtel reports the payment as not paid, and it is old enough for that to be final.</summary>
    Unpaid = 1,

    /// <summary>Hubtel reports the payment as refunded.</summary>
    Refunded = 2,

    /// <summary>
    /// The worker gave up without a final answer. This does <b>not</b> mean the payment failed — it
    /// means the outcome is unknown and needs manual reconciliation.
    /// </summary>
    Expired = 3,
}
