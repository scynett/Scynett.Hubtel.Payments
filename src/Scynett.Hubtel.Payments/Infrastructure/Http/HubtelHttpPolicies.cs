using Microsoft.Extensions.Http.Resilience;

using Polly;
using Polly.Timeout;

using Scynett.Hubtel.Payments.Options;

using System.Net;

namespace Scynett.Hubtel.Payments.Infrastructure.Http;

/// <summary>
/// Translates <see cref="HubtelOptions"/> into the standard resilience pipeline of a Hubtel HTTP client.
/// </summary>
/// <remarks>
/// <para>
/// <b>Behaviour change (payment safety):</b> the request that debits a customer is <b>never</b> retried
/// automatically. It is a non-idempotent POST: if the first attempt reached Hubtel and only the answer
/// was lost, a second send either debits again or is rejected as a duplicate reference — and the SDK
/// then reports a definitive failure for a payment the customer can still approve. Callers pass
/// <c>allowRetries: false</c> for that client. Read-only calls (transaction status) may retry.
/// </para>
/// <para>
/// These settings used to be written to an options instance the pipeline never read, so the library
/// defaults (three retries of everything, including the debit) were what actually ran.
/// </para>
/// </remarks>
internal static class HubtelHttpPolicies
{
    private static readonly TimeSpan DefaultTotalTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryAttemptTimeout = TimeSpan.FromSeconds(10);

    public static TimeSpan ResolveTotalTimeout(HubtelOptions hubtel)
        => hubtel.TimeoutSeconds <= 0 ? DefaultTotalTimeout : TimeSpan.FromSeconds(hubtel.TimeoutSeconds);

    public static void Apply(HttpStandardResilienceOptions options, HubtelOptions hubtel, bool allowRetries)
    {
        var cfg = hubtel.Resilience ?? new ResilienceSettings();
        var retriesEnabled = allowRetries && cfg.EnableRetries;

        // Timeouts. Without retries a single attempt may use the whole budget.
        var total = ResolveTotalTimeout(hubtel);
        var attempt = retriesEnabled && RetryAttemptTimeout < total ? RetryAttemptTimeout : total;

        options.TotalRequestTimeout.Timeout = total;
        options.AttemptTimeout.Timeout = attempt;

        // Retry. The strategy cannot be removed from the standard pipeline, so "no retries" is
        // expressed as a predicate that never matches.
        options.Retry.MaxRetryAttempts = Math.Max(1, cfg.MaxRetryAttempts);
        options.Retry.Delay = TimeSpan.FromSeconds(Math.Max(0, cfg.BaseDelaySeconds));
        options.Retry.UseJitter = true;
        options.Retry.BackoffType = DelayBackoffType.Exponential;

        if (retriesEnabled)
        {
            options.Retry.ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .HandleResult(r =>
                    r.StatusCode == HttpStatusCode.RequestTimeout ||
                    r.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)r.StatusCode >= 500)
                .Handle<HttpRequestException>()
                .Handle<TimeoutRejectedException>();
        }
        else
        {
            options.Retry.ShouldHandle = static _ => PredicateResult.False();
        }

        // Circuit breaker. The sampling window must be at least twice the attempt timeout.
        var sampling = TimeSpan.FromSeconds(Math.Max(1, cfg.CircuitBreakerSamplingDurationSeconds));
        var minimumSampling = attempt + attempt;

        options.CircuitBreaker.MinimumThroughput = Math.Max(2, cfg.CircuitBreakerMinimumThroughput);
        options.CircuitBreaker.FailureRatio = cfg.CircuitBreakerFailureThreshold is > 0 and <= 1
            ? cfg.CircuitBreakerFailureThreshold
            : 0.5;
        options.CircuitBreaker.SamplingDuration = sampling < minimumSampling ? minimumSampling : sampling;
        options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(Math.Max(1, cfg.CircuitBreakerBreakDurationSeconds));

        options.CircuitBreaker.ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
            .HandleResult(r => (int)r.StatusCode >= 500)
            .Handle<HttpRequestException>()
            .Handle<TimeoutRejectedException>();
    }
}
