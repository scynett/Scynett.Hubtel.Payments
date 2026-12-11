using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;

namespace Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;

/// <summary>
/// Maps the inbound Hubtel Direct Receive Money callback endpoint.
/// </summary>
/// <remarks>
/// <para>Status codes:</para>
/// <list type="bullet">
///   <item><description><c>200 OK</c> — callback processed, or a duplicate of one already processed (this says nothing about whether the payment succeeded).</description></item>
///   <item><description><c>400 Bad Request</c> — malformed payload / failed validation. Genuinely not retryable.</description></item>
///   <item><description><c>401 Unauthorized</c> — shared-secret or source-IP check failed.</description></item>
///   <item><description><c>503 Service Unavailable</c> — the same callback is already in flight; Hubtel should retry.</description></item>
///   <item><description><c>500 Internal Server Error</c> — processing failed, a handler threw, or a success claim could not be confirmed with Hubtel. Hubtel should retry.</description></item>
/// </list>
/// <para>
/// <b>Behaviour change (payment safety):</b> registered <see cref="IReceiveMoneyCallbackHandler"/>s now run
/// as part of processing the callback, not after it. They run once per callback: a duplicate delivery of
/// a callback that was fully processed is acknowledged without invoking them again, and a handler that
/// throws leaves the callback unprocessed so that Hubtel's retry invokes it again.
/// </para>
/// </remarks>
internal static class HubtelReceiveMoneyCallbackEndpoint
{
    internal static RouteHandlerBuilder Map(IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapPost(
            RouteConstants.ReceiveMoneyCallback,
            async (
                HttpContext context,
                ReceiveMoneyCallbackRequest payload,
                ReceiveMoneyCallbackProcessor processor,
                CancellationToken ct) =>
            {
                var callbackValidator = context.RequestServices.GetService<ICallbackValidator>();
                var validationResult = callbackValidator is null
                    ? CallbackValidationResult.Success
                    : await callbackValidator.ValidateAsync(context, ct).ConfigureAwait(false);

                if (!validationResult.IsValid)
                {
                    // Rejected at the door: the caller failed the shared-secret / source-IP check.
                    // This is not something Hubtel should retry - it is a configuration or spoofing issue.
                    var validationCode = validationResult.ErrorCode ?? "Hubtel.Callback.Validation";

                    return Results.Json(
                        new
                        {
                            error = validationCode,
                            message = validationResult.ErrorMessage ?? "Callback validation failed."
                        },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                var handlers = context.RequestServices.GetServices<IReceiveMoneyCallbackHandler>().ToList();

                var result =
                    await processor
                        .ExecuteAsync(
                            payload,
                            async (callbackResult, token) =>
                            {
                                foreach (var handler in handlers)
                                {
                                    await handler
                                        .OnCompletedAsync(callbackResult, token)
                                        .ConfigureAwait(false);
                                }
                            },
                            ct)
                        .ConfigureAwait(false);

                // 200 OK means "callback processed", not "payment succeeded".
                if (result.IsSuccess)
                {
                    return Results.Ok();
                }

                var code = result.Error?.Code ?? "Hubtel.Callback.Error";
                var message = result.Error?.Description ?? "Callback processing failed.";

                return Results.Json(
                    new { error = code, message },
                    statusCode: ResolveFailureStatusCode(result.Error));
            })
            .AllowAnonymous()
            .WithName("HubtelDirectReceiveMoneyCallback")
            .WithTags("Hubtel", "DirectReceiveMoney");
    }

    /// <summary>
    /// Chooses the HTTP status for a failed callback. The rule that matters: anything that might succeed
    /// on a second delivery must NOT be a 4xx, because Hubtel stops retrying once it sees one.
    /// </summary>
    internal static int ResolveFailureStatusCode(Error? error) => error?.Type switch
    {
        // Malformed / invalid payload. Retrying will not help.
        ErrorType.Validation => StatusCodes.Status400BadRequest,

        // Same callback already being processed (Hubtel.Callback.InFlight). We have NOT finished with
        // it, so we must not acknowledge it. 409 would have done exactly that — it is a 4xx, and the
        // rule above admits no exceptions: a 4xx tells Hubtel to stop retrying. If the in-flight
        // delivery then dies, that callback is gone and nobody is coming back. 503 asks Hubtel to try
        // again; the duplicate it sends is absorbed by the same dedupe check that produced this
        // conflict, so the cost of being wrong here is one wasted callback, not a lost payment.
        ErrorType.Conflict => StatusCodes.Status503ServiceUnavailable,

        // Everything else (Problem / Failure / NotFound / unknown) is treated as transient: we failed to
        // process a callback we should have processed, so Hubtel must retry.
        _ => StatusCodes.Status500InternalServerError,
    };
}
