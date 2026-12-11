using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using FluentValidation;

using Microsoft.Extensions.Logging;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Infrastructure.Diagnostics;
using Scynett.Hubtel.Payments.Infrastructure.Storage;

namespace Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

/// <summary>
/// Processes an inbound Hubtel Direct Receive Money callback.
/// </summary>
/// <remarks>
/// <para><b>Behaviour changes (payment safety):</b></para>
/// <list type="bullet">
///   <item><description>
///     A callback that claims success is confirmed through <see cref="IReceiveMoneyCallbackVerifier"/>
///     before anything is done with it. An unconfirmed callback changes nothing — the pending entry
///     stays, so the worker can still resolve the payment — and is answered with a retryable error.
///   </description></item>
///   <item><description>
///     The application's reaction (the <c>onProcessed</c> delegate) runs <i>inside</i> the idempotency
///     window. Only when it has completed is the callback recorded as done. A failure there leaves the
///     callback unprocessed, so Hubtel's retry runs it again; a duplicate of a completed callback does
///     not run it again.
///   </description></item>
///   <item><description>
///     Only a <i>final</i> result ends processing for a transaction. A non-final callback no longer
///     hides the final one that follows it.
///   </description></item>
/// </list>
/// </remarks>
public sealed class ReceiveMoneyCallbackProcessor(
    IPendingTransactionsStore pendingStore,
    ICallbackAuditStore auditStore,
    IReceiveMoneyCallbackVerifier verifier,
    IValidator<ReceiveMoneyCallbackRequest> validator,
    ILogger<ReceiveMoneyCallbackProcessor> logger)
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public Task<OperationResult<ReceiveMoneyCallbackResult>> ExecuteAsync(
        ReceiveMoneyCallbackRequest callback,
        CancellationToken ct = default)
        => ExecuteAsync(callback, onProcessed: null, ct);

    /// <summary>
    /// Processes a callback, invoking <paramref name="onProcessed"/> exactly while the callback is being
    /// processed for the first time (or re-processed after an earlier attempt failed).
    /// </summary>
    /// <param name="callback">The callback payload.</param>
    /// <param name="onProcessed">
    /// The application's reaction to the callback. If it throws, the callback is not recorded as
    /// processed and the method returns a retryable failure.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<OperationResult<ReceiveMoneyCallbackResult>> ExecuteAsync(
        ReceiveMoneyCallbackRequest callback,
        Func<ReceiveMoneyCallbackResult, CancellationToken, Task>? onProcessed,
        CancellationToken ct = default)
    {
        var validation = await validator.ValidateAsync(callback, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            ReceiveMoneyCallbackLogMessages.ValidationFailed(
                logger,
                callback.Data?.TransactionId ?? string.Empty,
                callback.Data?.ClientReference ?? string.Empty);

            return OperationResult<ReceiveMoneyCallbackResult>.Failure(
                Error.Validation("Hubtel.Callback.Validation", validation.ToString()));
        }

        var rawPayload = JsonSerializer.Serialize(callback, SerializerOptions);
        var payloadHash = ComputePayloadHash(rawPayload);
        var startResult = await auditStore.TryStartAsync(
                callback.Data.TransactionId,
                payloadHash,
                rawPayload,
                DateTimeOffset.UtcNow,
                ct)
            .ConfigureAwait(false);

        if (!startResult.CanProcess)
        {
            if (startResult.ExistingResult is not null)
            {
                // Already fully processed: acknowledge, do not react again.
                return OperationResult<ReceiveMoneyCallbackResult>.Success(startResult.ExistingResult);
            }

            return OperationResult<ReceiveMoneyCallbackResult>.Failure(
                Error.Conflict(
                    "Hubtel.Callback.InFlight",
                    "Callback is already being processed."));
        }

        try
        {
            using var activity = HubtelDiagnostics.ActivitySource.StartActivity("DirectReceiveMoney.Callback");
            activity?.SetTag("hubtel.transactionId", callback.Data.TransactionId);
            activity?.SetTag("hubtel.clientReference", callback.Data.ClientReference);

            ReceiveMoneyCallbackLogMessages.CallbackReceived(
                logger,
                callback.Data.ClientReference,
                callback.Data.TransactionId,
                callback.ResponseCode);

            var messageForDecision = ReceiveMoneyCallbackMapping.BuildDecisionMessage(callback);

            var decision = HubtelResponseDecisionFactory.Create(
                callback.ResponseCode,
                messageForDecision);

            ReceiveMoneyCallbackLogMessages.CallbackDecision(
                logger,
                decision.Code,
                decision.Category,
                decision.IsFinal,
                decision.NextAction);

            var verification = await verifier.VerifyAsync(callback, decision, ct).ConfigureAwait(false);
            if (verification == CallbackVerificationOutcome.NotConfirmed)
            {
                // Not acted on, not recorded as processed, pending entry untouched.
                await ReleaseAsync(callback.Data.TransactionId).ConfigureAwait(false);

                ReceiveMoneyCallbackLogMessages.NotConfirmed(
                    logger,
                    callback.Data.TransactionId,
                    callback.Data.ClientReference);
                activity?.SetStatus(ActivityStatusCode.Error, "Callback not confirmed");

                return OperationResult<ReceiveMoneyCallbackResult>.Failure(
                    Error.Problem(
                        "Hubtel.Callback.NotConfirmed",
                        "The callback could not be confirmed with Hubtel. It was not processed and may be retried."));
            }

            var result = ReceiveMoneyCallbackMapping.ToResult(callback, decision);

            // The application reacts first. Only once it has succeeded do we stop tracking the payment
            // and record the callback as done.
            if (onProcessed is not null)
            {
                await onProcessed(result, ct).ConfigureAwait(false);
            }

            if (decision.IsFinal)
            {
                await pendingStore.RemoveAsync(callback.Data.TransactionId, ct).ConfigureAwait(false);
                await pendingStore.RemoveAsync(
                        PendingTransactionKeys.ForClientReference(callback.Data.ClientReference),
                        ct)
                    .ConfigureAwait(false);

                ReceiveMoneyCallbackLogMessages.PendingRemoved(
                    logger,
                    callback.Data.TransactionId,
                    callback.Data.ClientReference);
            }

            await auditStore.SaveResultAsync(
                    callback.Data.TransactionId,
                    result,
                    decision.IsSuccess,
                    callback.ResponseCode,
                    DateTimeOffset.UtcNow,
                    ct)
                .ConfigureAwait(false);

            activity?.SetStatus(decision.IsSuccess ? ActivityStatusCode.Ok : ActivityStatusCode.Error);

            return OperationResult<ReceiveMoneyCallbackResult>.Success(result);
        }
        catch (Exception ex)
        {
            await ReleaseAsync(callback.Data.TransactionId).ConfigureAwait(false);

            ReceiveMoneyCallbackLogMessages.ProcessingFailed(
                logger,
                ex,
                callback.Data.TransactionId,
                callback.Data.ClientReference);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);

            return OperationResult<ReceiveMoneyCallbackResult>.Failure(
                Error.Problem(
                        "Hubtel.Callback.Exception",
                        "An error occurred while processing the Hubtel callback.")
                    .WithMetadata("exception", ex.GetType().Name));
        }
    }

    /// <summary>
    /// Releases the in-flight marker so a retry can process the callback. Never throws, and does not
    /// honour the request's cancellation token: a cancelled request is exactly when this must still run.
    /// </summary>
    private async Task ReleaseAsync(string transactionId)
    {
        try
        {
            await auditStore.MarkFailureAsync(transactionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReceiveMoneyCallbackLogMessages.ReleaseFailed(logger, ex, transactionId);
        }
    }

    private static string ComputePayloadHash(string rawPayload)
    {
        var bytes = Encoding.UTF8.GetBytes(rawPayload);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}
