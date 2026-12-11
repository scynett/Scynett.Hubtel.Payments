namespace Scynett.Hubtel.Payments.Infrastructure.Storage;

using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

/// <summary>
/// Makes callback processing idempotent: one transaction's callback is processed to completion once,
/// however many times Hubtel delivers it and however many instances receive it.
/// </summary>
/// <remarks>
/// <para>Contract for implementations:</para>
/// <list type="bullet">
///   <item><description>
///     <see cref="TryStartAsync"/> atomically claims the transaction. It returns
///     <c>CanProcess: true</c> to exactly one caller at a time.
///   </description></item>
///   <item><description>
///     Once a <b>final</b> result (<c>ReceiveMoneyCallbackResult.IsFinal</c>) has been saved, later calls
///     return <c>CanProcess: false</c> with that result. A saved non-final result does not block later
///     callbacks for the same transaction.
///   </description></item>
///   <item><description>
///     While a claim is held, other callers get <c>CanProcess: false</c> with no result. A claim that is
///     never released (the process died) must expire on its own so the callback is not lost.
///   </description></item>
/// </list>
/// </remarks>
public interface ICallbackAuditStore
{
    Task<CallbackAuditStartResult> TryStartAsync(
        string transactionId,
        string payloadHash,
        string rawPayload,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default);

    Task SaveResultAsync(
        string transactionId,
        ReceiveMoneyCallbackResult result,
        bool isSuccess,
        string responseCode,
        DateTimeOffset processedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Releases a claim after processing failed, so the callback can be processed again.</summary>
    Task MarkFailureAsync(
        string transactionId,
        CancellationToken cancellationToken = default);
}

public sealed record CallbackAuditStartResult(
    bool CanProcess,
    ReceiveMoneyCallbackResult? ExistingResult);
