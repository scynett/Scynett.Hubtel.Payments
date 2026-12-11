using System.Diagnostics;
using System.Globalization;

using FluentValidation;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Scynett.Hubtel.Payments.Application.Abstractions.Gateways.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.Infrastructure.Diagnostics;
using Scynett.Hubtel.Payments.Infrastructure.Storage;

namespace Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Initiate;

/// <summary>
/// Initiates a Direct Receive Money payment.
/// </summary>
/// <remarks>
/// <para>
/// <b>Behaviour change (payment safety):</b> the payment is recorded as pending <i>before</i> the request
/// is sent, keyed by client reference (see <see cref="PendingTransactionKeys"/>). Previously it was only
/// recorded after Hubtel answered "accepted", so a request whose answer was lost — or an accepted request
/// followed by a storage failure — left a customer with a live payment prompt and nothing anywhere that
/// would ever reconcile it. The provisional entry is replaced by Hubtel's transaction id once known,
/// removed when Hubtel definitively rejects the request, and kept when the outcome is unknown so the
/// pending transactions worker can resolve it.
/// </para>
/// <para>
/// If the pending entry cannot be written, nothing is sent to Hubtel: an untracked debit is worse than a
/// refused one.
/// </para>
/// </remarks>
internal sealed class InitiateReceiveMoneyProcessor(
    IHubtelReceiveMoneyGateway gateway,
    IPendingTransactionsStore pendingStore,
    IOptions<HubtelOptions> hubtelOptions,
    IOptions<DirectReceiveMoneyOptions> directReceiveMoneyOptions,
    IValidator<InitiateReceiveMoneyRequest> validator,
    ILogger<InitiateReceiveMoneyProcessor> logger)
{
    public async Task<OperationResult<InitiateReceiveMoneyResult>> ExecuteAsync(
        InitiateReceiveMoneyRequest request,
        CancellationToken ct = default)
    {
        // 1) Validate
        var validation = await validator.ValidateAsync(request, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            var message = validation.Errors.Count > 0
                ? validation.Errors[0].ErrorMessage
                : "Validation failed.";

            InitiateReceiveMoneyLogMessages.ValidationFailed(
                logger,
                request.ClientReference,
                message);

            return OperationResult<InitiateReceiveMoneyResult>.Failure(
                Error.Validation("DirectReceiveMoney.ValidationFailed", message));
        }

        // Set once the request may have left the building. From then on "we do not know" is the only
        // honest answer to any failure.
        var requestSent = false;

        try
        {
            using var activity = HubtelDiagnostics.ActivitySource.StartActivity("DirectReceiveMoney.Initiate");
            activity?.SetTag("hubtel.clientReference", request.ClientReference);
            activity?.SetTag("hubtel.channel", request.Channel);

            // MaskMsisdn allocates, so it must not run when the level is disabled (CA1873).
            // The masked value is hoisted into a local so the argument itself is a cheap read.
            if (logger.IsEnabled(LogLevel.Information))
            {
                var maskedMsisdn = MaskMsisdn(request.CustomerMobileNumber);

                InitiateReceiveMoneyLogMessages.Initiating(
                    logger,
                    request.ClientReference,
                    request.Amount,
                    request.Channel,
                    maskedMsisdn);
            }

            // Determine which POS Sales ID to use
            var posSalesId = !string.IsNullOrWhiteSpace(directReceiveMoneyOptions.Value.PosSalesId)
                ? directReceiveMoneyOptions.Value.PosSalesId
                : hubtelOptions.Value.MerchantAccountNumber;

            if (string.IsNullOrWhiteSpace(posSalesId))
            {
                return OperationResult<InitiateReceiveMoneyResult>.Failure(
                    Error.Validation(
                        "DirectReceiveMoney.MissingPosSalesId",
                        "POS Sales ID is not configured. Please set either HubtelOptions.MerchantAccountNumber or DirectReceiveMoneyOptions.PosSalesId."));
            }

            // 2) Map request -> gateway request
            var gatewayRequest = InitiateReceiveMoneyMapping.ToGatewayRequest(
                request,
                posSalesId,
                request.PrimaryCallbackEndPoint);

            // 3) Record the payment as pending BEFORE sending it. If this throws, nothing has been sent
            //    and the failure below is a definitive one.
            var provisionalKey = PendingTransactionKeys.ForClientReference(request.ClientReference);

            await pendingStore.AddAsync(
                provisionalKey,
                request.ClientReference,
                DateTimeOffset.UtcNow,
                ct).ConfigureAwait(false);

            // 4) Call gateway - returns GatewayInitiateReceiveMoneyResult directly
            requestSent = true;

            var gatewayResponse = await gateway.InitiateAsync(gatewayRequest, ct)
                .ConfigureAwait(false);
            activity?.SetTag("hubtel.transactionId", gatewayResponse.TransactionId);

            // 5) Decision
            var decision = HubtelResponseDecisionFactory.Create(
                gatewayResponse.ResponseCode,
                gatewayResponse.Message);

            InitiateReceiveMoneyLogMessages.DecisionComputed(
                logger,
                request.ClientReference,
                decision.Code,
                decision.Category,
                decision.NextAction,
                decision.IsFinal);

            // 6) Settle the pending entry now that Hubtel has (or has not) answered
            await SettlePendingAsync(request, gatewayResponse, decision, provisionalKey, ct).ConfigureAwait(false);

            // 7) Build result using mapper
            var result = InitiateReceiveMoneyMapping.ToResult(
                request,
                gatewayResponse,
                decision);

            // 8a) Transport/unknown outcome: we do NOT know whether the customer was debited.
            // This is a failure to *obtain an answer*, not a failed payment. The error is marked
            // non-final + retryable and carries the HTTP status (when there was one) so the caller
            // can verify via the Transaction Status API instead of telling the customer it failed.
            if (!decision.IsSuccess
                && !decision.IsFinal
                && decision.Category is ResponseCategory.TransientError or ResponseCategory.Unknown)
            {
                activity?.SetStatus(ActivityStatusCode.Error, decision.DeveloperHint ?? gatewayResponse.Message);
                InitiateReceiveMoneyLogMessages.GatewayFailed(
                    logger,
                    request.ClientReference,
                    gatewayResponse.ResponseCode,
                    gatewayResponse.Message ?? "No message provided");

                var transientError = MarkOutcomeUnknown(
                        Error.Problem(
                            $"DirectReceiveMoney.{decision.Category}",
                            decision.CustomerMessage ?? gatewayResponse.Message ?? "The payment outcome is not yet known."),
                        decision.NextAction)
                    .WithProvider(gatewayResponse.ResponseCode, gatewayResponse.Message);

                if (gatewayResponse.HttpStatusCode is int httpStatus)
                {
                    transientError = transientError.WithMetadata(
                        "httpStatusCode",
                        httpStatus.ToString(CultureInfo.InvariantCulture));
                }

                return OperationResult<InitiateReceiveMoneyResult>.Failure(transientError);
            }

            // 8b) Check if this is a failure scenario that should return failure
            if (!decision.IsSuccess && decision.IsFinal)
            {
                activity?.SetStatus(ActivityStatusCode.Error, decision.CustomerMessage ?? gatewayResponse.Message);
                InitiateReceiveMoneyLogMessages.GatewayFailed(
                    logger,
                    request.ClientReference,
                    gatewayResponse.ResponseCode,
                    gatewayResponse.Message ?? "No message provided");

                return OperationResult<InitiateReceiveMoneyResult>.Failure(
                    Error.Failure(
                            $"DirectReceiveMoney.{decision.Category}",
                            decision.CustomerMessage ?? gatewayResponse.Message ?? "Payment initialization failed")
                        .WithProvider(gatewayResponse.ResponseCode, gatewayResponse.Message));
            }

            activity?.SetStatus(ActivityStatusCode.Ok);
            // SDK-friendly: Success if we got a Hubtel response; consumer interprets decision via result
            return OperationResult<InitiateReceiveMoneyResult>.Success(result);
        }
#pragma warning disable CA1031 // Do not catch general exception types - Required for SDK error handling
        catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
        {
            InitiateReceiveMoneyLogMessages.UnhandledException(
                logger,
                ex,
                request.ClientReference);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);

            var error = Error.Problem(
                    "DirectReceiveMoney.UnhandledException",
                    requestSent
                        ? "The payment request was sent but its outcome could not be established."
                        : "An unexpected error occurred while initiating the payment.")
                .WithMetadata("exception", ex.GetType().Name);

            // Anything that goes wrong after the request was sent (a cancelled call, a storage failure
            // after Hubtel accepted) leaves the customer possibly debited. The provisional pending
            // entry is still in place, so the worker will resolve it; the caller must not report a
            // failed payment.
            return OperationResult<InitiateReceiveMoneyResult>.Failure(
                requestSent ? MarkOutcomeUnknown(error, NextAction.RetryLater) : error);
        }
    }

    private async Task SettlePendingAsync(
        InitiateReceiveMoneyRequest request,
        GatewayInitiateReceiveMoneyResult gatewayResponse,
        HandlingDecision decision,
        string provisionalKey,
        CancellationToken ct)
    {
        if (decision.NextAction == NextAction.WaitForCallback)
        {
            if (string.IsNullOrWhiteSpace(gatewayResponse.TransactionId))
            {
                // Accepted, but Hubtel gave us no id to track it by. The provisional entry stays, so the
                // worker resolves this payment by client reference.
                InitiateReceiveMoneyLogMessages.PendingButMissingTransactionId(
                    logger,
                    request.ClientReference,
                    decision.Code);
                return;
            }

            // Add the real entry first: if that fails, the provisional one is still there.
            await pendingStore.AddAsync(
                gatewayResponse.TransactionId,
                request.ClientReference,
                DateTimeOffset.UtcNow,
                ct).ConfigureAwait(false);

            await pendingStore.RemoveAsync(provisionalKey, ct).ConfigureAwait(false);

            InitiateReceiveMoneyLogMessages.PendingStored(
                logger,
                request.ClientReference,
                gatewayResponse.TransactionId);
            return;
        }

        // A definitive answer (immediate success or a real rejection): nothing left to reconcile.
        // A non-final answer (HTTP_ERROR, unknown code) keeps the provisional entry for the worker.
        if (decision.IsFinal)
        {
            await pendingStore.RemoveAsync(provisionalKey, ct).ConfigureAwait(false);
        }
    }

    private static Error MarkOutcomeUnknown(Error error, NextAction nextAction)
        => error
            .WithMetadata("isFinal", "false")
            .WithMetadata("shouldRetry", "true")
            .WithMetadata("nextAction", nextAction.ToString());

    private static string MaskMsisdn(string msisdn)
    {
        if (string.IsNullOrWhiteSpace(msisdn) || msisdn.Length < 6)
            return "****";

        // 0241234567 -> 024***567
        var prefix = msisdn[..3];
        var suffix = msisdn[^3..];
        return $"{prefix}***{suffix}";
    }
}
