using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Status;

namespace Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney;

public static class DirectReceiveMoneyEndpointExtensions
{
    /// <summary>
    /// Maps the Hubtel callback endpoint (<c>POST /hubtel/direct-receive-money/callback</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The endpoint is anonymous because Hubtel cannot authenticate. Protect it with
    /// <c>AddHubtelCallbackValidation</c>, and leave callback verification on (see
    /// <c>DirectReceiveMoneyOptions.CallbackVerification</c>).
    /// </para>
    /// <para>
    /// <b>Behaviour change:</b> this no longer also maps the transaction status endpoint. That endpoint
    /// was anonymous, so anyone could query your Hubtel account through your credentials. Map it
    /// explicitly with <see cref="MapHubtelTransactionStatus"/> and attach an authorization policy.
    /// </para>
    /// </remarks>
    public static IEndpointRouteBuilder MapHubtelDirectReceiveMoney(
        this IEndpointRouteBuilder endpoints)
    {
        HubtelReceiveMoneyCallbackEndpoint.Map(endpoints);
        return endpoints;
    }

    /// <summary>
    /// Maps the transaction status endpoint (<c>GET /hubtel/direct-receive-money/status</c>).
    /// </summary>
    /// <remarks>
    /// The endpoint calls Hubtel with your credentials, so it must not be public. No authorization
    /// metadata is applied here: call <c>RequireAuthorization(...)</c> on the returned builder, or rely
    /// on your application's fallback policy.
    /// </remarks>
    public static RouteHandlerBuilder MapHubtelTransactionStatus(
        this IEndpointRouteBuilder endpoints)
        => HubtelTransactionStatusEndpoint.Map(endpoints);
}
