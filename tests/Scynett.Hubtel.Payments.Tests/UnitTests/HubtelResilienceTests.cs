using System.Net;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using Refit;

using Scynett.Hubtel.Payments.DependencyInjection;
using Scynett.Hubtel.Payments.Infrastructure.Http.Refit.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Infrastructure.Http.Refit.DirectReceiveMoney.Dtos;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.Tests.Testing.TestBases;

namespace Scynett.Hubtel.Payments.Tests.UnitTests;

/// <summary>
/// Exercises the real HTTP pipeline built by AddHubtelPayments against a stub transport.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Unit tests run without a synchronization context.")]
public sealed class HubtelResilienceTests : UnitTestBase
{
    // The request that debits a customer must go out exactly once, whatever comes back.
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task DebitRequest_ShouldNeverBeRetried(HttpStatusCode status)
    {
        using var transport = new CountingHandler(_ => new HttpResponseMessage(status));
        await using var provider = BuildProvider(transport);

        using var response = await provider.GetRequiredService<IHubtelDirectReceiveMoneyApi>()
            .InitiateAsync("POS-1", NewRequest(), CancellationToken.None);

        response.StatusCode.Should().Be(status);
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task DebitRequest_ShouldNotBeRetried_WhenTheConnectionFails()
    {
        using var transport = new CountingHandler(_ => throw new HttpRequestException("connection reset"));
        await using var provider = BuildProvider(transport);

        var act = () => provider.GetRequiredService<IHubtelDirectReceiveMoneyApi>()
            .InitiateAsync("POS-1", NewRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        transport.Calls.Should().Be(1);
    }

    // The status check is a read: retrying it is safe, and the configured settings must be the ones used.
    [Fact]
    public async Task StatusRequest_ShouldBeRetried_AsConfigured()
    {
        using var transport = new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        await using var provider = BuildProvider(transport, o => o.Resilience.MaxRetryAttempts = 2);

        var act = () => provider.GetRequiredService<IHubtelTransactionStatusApi>()
            .GetStatusAsync("POS-1", clientReference: "ref-1");

        await act.Should().ThrowAsync<ApiException>();
        transport.Calls.Should().Be(3, "one attempt plus the two configured retries");
    }

    [Fact]
    public async Task StatusRequest_ShouldNotBeRetried_WhenRetriesAreDisabled()
    {
        using var transport = new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        await using var provider = BuildProvider(transport, o => o.Resilience.EnableRetries = false);

        var act = () => provider.GetRequiredService<IHubtelTransactionStatusApi>()
            .GetStatusAsync("POS-1", clientReference: "ref-1");

        await act.Should().ThrowAsync<ApiException>();
        transport.Calls.Should().Be(1);
    }

    private static ServiceProvider BuildProvider(CountingHandler transport, Action<HubtelOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<HubtelOptions>(options =>
        {
            options.ClientId = "client-id";
            options.ClientSecret = "client-secret";
            options.Resilience.BaseDelaySeconds = 0.01;
            configure?.Invoke(options);
        });

        services.AddHubtelPayments();
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => transport));

        return services.BuildServiceProvider();
    }

    private static InitiateReceiveMoneyRequestDto NewRequest() =>
        new("Joe Doe", "233200010000", "joe@example.com", "mtn-gh", "1.00", "https://example.com/cb", "Test", "ref1");

    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
