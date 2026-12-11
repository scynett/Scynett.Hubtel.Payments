using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;

namespace Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

/// <summary>
/// Confirms that a callback reflects what actually happened at Hubtel before the SDK acts on it.
/// </summary>
/// <remarks>
/// The default implementation asks Hubtel's Transaction Status API (see
/// <c>DirectReceiveMoneyOptions.CallbackVerification</c>). Register your own implementation before
/// calling <c>AddHubtelPayments()</c> to replace it.
/// </remarks>
public interface IReceiveMoneyCallbackVerifier
{
    Task<CallbackVerificationOutcome> VerifyAsync(
        ReceiveMoneyCallbackRequest callback,
        HandlingDecision decision,
        CancellationToken cancellationToken = default);
}

public enum CallbackVerificationOutcome
{
    /// <summary>Verification was not required for this callback.</summary>
    Skipped = 0,

    /// <summary>An independent source confirms the callback.</summary>
    Verified = 1,

    /// <summary>
    /// The callback could not be confirmed: either the independent source disagrees or it could not be
    /// reached. The callback must not be acted on; it may be retried later.
    /// </summary>
    NotConfirmed = 2,
}
