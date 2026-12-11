using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;
using Scynett.Hubtel.Payments.DirectReceiveMoney;

namespace Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Status;

internal static class HubtelTransactionStatusEndpoint
{
    internal static RouteHandlerBuilder Map(IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapGet(
            RouteConstants.TransactionStatus,
            async (
                string clientReference,
                IDirectReceiveMoney directReceiveMoney,
                CancellationToken ct) =>
            {
                var result =
                    await directReceiveMoney
                        .CheckStatusAsync(new TransactionStatusQuery(clientReference), ct)
                        .ConfigureAwait(false);

                // 200 OK means "status retrieved"
                if (result.IsSuccess)
                    return Results.Ok(result.Value);

                var code = result.Error?.Code ?? "Hubtel.Status.Error";
                var message = result.Error?.Description ?? "Unable to retrieve transaction status.";

                // Only a bad query is the caller's fault; anything else is Hubtel or us.
                var statusCode = result.Error?.Type == ErrorType.Validation
                    ? StatusCodes.Status400BadRequest
                    : StatusCodes.Status502BadGateway;

                return Results.Json(new { error = code, message }, statusCode: statusCode);
            })
            .WithName("HubtelDirectReceiveMoneyStatus")
            .WithTags("Hubtel", "DirectReceiveMoney");
    }
}
