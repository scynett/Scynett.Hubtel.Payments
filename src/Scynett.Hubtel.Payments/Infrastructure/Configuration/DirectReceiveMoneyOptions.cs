namespace Scynett.Hubtel.Payments.Options;

public sealed class DirectReceiveMoneyOptions
{
    /// <summary>
    /// Optional override for the POS Sales ID for Direct Receive Money.
    /// If empty, <see cref="HubtelOptions.MerchantAccountNumber"/> is used.
    /// </summary>
    public string? PosSalesId { get; set; }

    /// <summary>
    /// Optional override of the mobile money channels accepted by
    /// <c>InitiateReceiveMoneyRequestValidator</c>.
    /// <para>
    /// Leave <see langword="null"/> or empty to use the SDK defaults
    /// (<c>mtn-gh</c>, <c>telecel-gh</c>, <c>at-gh</c>, <c>airteltigo</c>, plus the legacy
    /// <c>vodafone-gh</c> and <c>tigo-gh</c>). Set it when Hubtel adds or renames a channel and you
    /// do not want to wait for an SDK release. Comparison is case-insensitive.
    /// </para>
    /// </summary>
    public IReadOnlyList<string>? AllowedChannels { get; set; }

    /// <summary>
    /// How a callback that claims a successful payment is confirmed before it is acted on.
    /// Defaults to <see cref="CallbackVerificationMode.StatusApi"/>.
    /// </summary>
    /// <remarks>
    /// Hubtel does not sign callbacks, so the callback body alone proves nothing: anyone who can reach
    /// the endpoint and knows a transaction id can claim it was paid. With
    /// <see cref="CallbackVerificationMode.StatusApi"/> the SDK asks Hubtel's Transaction Status API and
    /// only accepts the callback when Hubtel itself reports the transaction as paid. That API requires
    /// your server's public IP to be whitelisted by Hubtel; until it is, success callbacks are answered
    /// with a retryable error and the payment stays pending.
    /// </remarks>
    public CallbackVerificationMode CallbackVerification { get; set; } = CallbackVerificationMode.StatusApi;
}

/// <summary>
/// How success callbacks are confirmed. See <see cref="DirectReceiveMoneyOptions.CallbackVerification"/>.
/// </summary>
public enum CallbackVerificationMode
{
    /// <summary>
    /// Trust the callback body. Only safe when the endpoint is unreachable by anyone but Hubtel, or when
    /// the application verifies every payment itself before releasing value.
    /// </summary>
    None = 0,

    /// <summary>Confirm success callbacks against Hubtel's Transaction Status API.</summary>
    StatusApi = 1,
}
