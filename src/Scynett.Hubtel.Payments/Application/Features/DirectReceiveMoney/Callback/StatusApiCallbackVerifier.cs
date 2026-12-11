using Microsoft.Extensions.Options;

using Scynett.Hubtel.Payments.Application.Abstractions.Gateways.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;
using Scynett.Hubtel.Payments.Options;

namespace Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

/// <summary>
/// Confirms a callback that claims success against Hubtel's Transaction Status API.
/// </summary>
/// <remarks>
/// Only success claims are checked: they are the ones worth forging, because they release value.
/// The callback is accepted when Hubtel reports the same transaction as <c>Paid</c>, for the same client
/// reference.
/// </remarks>
internal sealed class StatusApiCallbackVerifier(
    IHubtelTransactionStatusGateway statusGateway,
    IOptions<DirectReceiveMoneyOptions> options)
    : IReceiveMoneyCallbackVerifier
{
    public async Task<CallbackVerificationOutcome> VerifyAsync(
        ReceiveMoneyCallbackRequest callback,
        HandlingDecision decision,
        CancellationToken cancellationToken = default)
    {
        if (options.Value.CallbackVerification == CallbackVerificationMode.None || !decision.IsSuccess)
            return CallbackVerificationOutcome.Skipped;

        var status = await statusGateway
            .CheckStatusAsync(
                new TransactionStatusQuery(HubtelTransactionId: callback.Data.TransactionId),
                cancellationToken)
            .ConfigureAwait(false);

        if (status.IsFailure)
            return CallbackVerificationOutcome.NotConfirmed;

        var reported = status.Value;

        var paid = string.Equals(reported.Status, "Paid", StringComparison.OrdinalIgnoreCase);

        // Hubtel may omit a field; a field it does return must agree with the callback.
        var sameReference = string.IsNullOrWhiteSpace(reported.ClientReference)
            || string.Equals(reported.ClientReference, callback.Data.ClientReference, StringComparison.OrdinalIgnoreCase);

        var sameTransaction = string.IsNullOrWhiteSpace(reported.TransactionId)
            || string.Equals(reported.TransactionId, callback.Data.TransactionId, StringComparison.OrdinalIgnoreCase);

        return paid && sameReference && sameTransaction
            ? CallbackVerificationOutcome.Verified
            : CallbackVerificationOutcome.NotConfirmed;
    }
}
