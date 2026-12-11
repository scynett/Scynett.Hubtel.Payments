using System.Collections.Generic;
using System.Linq;

namespace Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;

/// <summary>
/// Options for the (optional) guard on the Hubtel callback endpoint.
/// </summary>
/// <remarks>
/// Hubtel does not sign its callbacks. These options configure a pre-shared secret and an IP allow
/// list; neither authenticates the callback <i>body</i>. That is what callback verification against the
/// Transaction Status API is for (<c>DirectReceiveMoneyOptions.CallbackVerification</c>).
/// See <see cref="CallbackValidator"/>.
/// </remarks>
public sealed class CallbackValidationOptions
{
    private string[] _allowedCidrs = Array.Empty<string>();

    /// <summary>
    /// Enables the shared-secret and IP checks. Off by default. When enabled, at least one of
    /// <see cref="SharedSecret"/> and <see cref="AllowedCidrs"/> must be configured; otherwise every
    /// callback is rejected rather than silently let through.
    /// </summary>
    public bool EnableValidation { get; set; }

    /// <summary>
    /// Pre-shared secret that the caller must present, in <see cref="SignatureHeaderName"/> or in the
    /// <see cref="SecretQueryParameterName"/> query parameter. Compared in constant time. This is a
    /// shared secret, not a signature — it does not authenticate the payload.
    /// </summary>
    public string? SharedSecret { get; set; }

    /// <summary>
    /// Header carrying <see cref="SharedSecret"/>. Named "signature" for historical reasons; Hubtel
    /// provides no callback signature.
    /// </summary>
    public string SignatureHeaderName { get; set; } = "X-Hubtel-Callback-Secret";

    /// <summary>
    /// Optional query-string parameter that may carry <see cref="SharedSecret"/> instead of the header.
    /// Hubtel calls back the exact URL it was given and cannot add headers, so the practical way to use a
    /// shared secret is to put it in the callback URL you send with each payment
    /// (<c>https://example.com/hubtel/direct-receive-money/callback?key=...</c>) and name that parameter
    /// here. Leave <see langword="null"/> to accept the header only. Query strings appear in access
    /// logs: keep them out of yours, and rotate the secret if it leaks.
    /// </summary>
    public string? SecretQueryParameterName { get; set; }

    /// <summary>
    /// Source addresses allowed to call the endpoint, as CIDR ranges or single addresses. The check uses
    /// the connection's remote address, so behind a reverse proxy the forwarded-headers middleware must
    /// be configured or every request appears to come from the proxy.
    /// </summary>
    public IReadOnlyList<string> AllowedCidrs
    {
        get => _allowedCidrs;
        set => _allowedCidrs = value is null ? Array.Empty<string>() : value.ToArray();
    }
}
