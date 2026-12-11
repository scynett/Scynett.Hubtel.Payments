using System.Net;
using System.Net.Http.Json;

using FluentAssertions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.DependencyInjection;
using Scynett.Hubtel.Payments.Options;

namespace Scynett.Hubtel.Payments.Tests.IntegrationTests;

/// <summary>
/// Drives the mapped callback endpoint over real HTTP.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit runs tests without a synchronization context.")]
public sealed class CallbackEndpointTests
{
    private const string CallbackPath = "/hubtel/direct-receive-money/callback";

    [Fact]
    public async Task DuplicateDelivery_ShouldBeAcknowledged_WithoutReactingTwice()
    {
        var handler = new RecordingHandler();
        await using var app = await StartAsync(handler, CallbackVerificationOutcome.Verified);
        using var client = CreateClient(app);

        var first = await client.PostAsJsonAsync(CallbackPath, Callback("txn-dup"));
        var second = await client.PostAsJsonAsync(CallbackPath, Callback("txn-dup"));

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task HandlerFailure_ShouldAskHubtelToRetry_AndTheRetryShouldReactAgain()
    {
        var handler = new RecordingHandler { FailuresRemaining = 1 };
        await using var app = await StartAsync(handler, CallbackVerificationOutcome.Verified);
        using var client = CreateClient(app);

        var first = await client.PostAsJsonAsync(CallbackPath, Callback("txn-retry"));
        var retry = await client.PostAsJsonAsync(CallbackPath, Callback("txn-retry"));

        first.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task UnconfirmedSuccessClaim_ShouldNotReachTheApplication()
    {
        var handler = new RecordingHandler();
        await using var app = await StartAsync(handler, CallbackVerificationOutcome.NotConfirmed);
        using var client = CreateClient(app);

        var response = await client.PostAsJsonAsync(CallbackPath, Callback("txn-forged"));

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        handler.Calls.Should().Be(0);
    }

    [Fact]
    public async Task StatusEndpoint_ShouldNotBeMapped_UnlessAskedFor()
    {
        await using var app = await StartAsync(new RecordingHandler(), CallbackVerificationOutcome.Verified);
        using var client = CreateClient(app);

        var response = await client.GetAsync(new Uri("/hubtel/direct-receive-money/status?clientReference=abc", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<WebApplication> StartAsync(RecordingHandler handler, CallbackVerificationOutcome verification)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.Configure<HubtelOptions>(o =>
        {
            o.ClientId = "client-id";
            o.ClientSecret = "client-secret";
            o.MerchantAccountNumber = "POS-1";
        });
        builder.Services.AddScoped<IReceiveMoneyCallbackVerifier>(_ => new FixedVerifier(verification));
        builder.Services.AddHubtelPayments();
        builder.Services.AddSingleton<IReceiveMoneyCallbackHandler>(handler);

        var app = builder.Build();
        app.MapHubtelDirectReceiveMoney();
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new HttpClient { BaseAddress = new Uri(address) };
    }

    private static object Callback(string transactionId) => new
    {
        ResponseCode = "0000",
        Message = "success",
        Data = new
        {
            Amount = 10.5m,
            Charges = 0.1m,
            AmountAfterCharges = 10.4m,
            Description = "The MTN Mobile Money payment has been approved and processed successfully.",
            ClientReference = "ref123",
            TransactionId = transactionId,
            ExternalTransactionId = "0000006824852622",
            AmountCharged = 10.5m,
            OrderId = "order-1",
        },
    };

    private sealed class FixedVerifier(CallbackVerificationOutcome outcome) : IReceiveMoneyCallbackVerifier
    {
        public Task<CallbackVerificationOutcome> VerifyAsync(
            ReceiveMoneyCallbackRequest callback,
            HandlingDecision decision,
            CancellationToken cancellationToken = default)
            => Task.FromResult(outcome);
    }

    private sealed class RecordingHandler : IReceiveMoneyCallbackHandler
    {
        private int _calls;

        public int Calls => _calls;

        public int FailuresRemaining { get; set; }

        public Task OnCompletedAsync(ReceiveMoneyCallbackResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("handler failed");
            }

            return Task.CompletedTask;
        }
    }
}
