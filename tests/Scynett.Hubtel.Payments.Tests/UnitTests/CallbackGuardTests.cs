using System.Net;

using FluentAssertions;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Scynett.Hubtel.Payments.Application.Abstractions.Gateways.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Infrastructure.Storage;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.Tests.Testing.TestBases;

using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace Scynett.Hubtel.Payments.Tests.UnitTests;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Unit tests run without a synchronization context.")]
public sealed class CallbackGuardTests : UnitTestBase
{
    private static readonly string[] AllowedRange = ["10.0.0.0/24"];

    // ---- CallbackValidator ----

    [Fact]
    public async Task Validator_ShouldMatchIpv4MappedIpv6Callers_AgainstIpv4Ranges()
    {
        var validator = CreateValidator(new CallbackValidationOptions { EnableValidation = true, AllowedCidrs = AllowedRange });
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.0.0.7");

        (await validator.ValidateAsync(context)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validator_ShouldRejectEverything_WhenEnabledButNotConfigured()
    {
        var validator = CreateValidator(new CallbackValidationOptions { EnableValidation = true });

        var result = await validator.ValidateAsync(new DefaultHttpContext());

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be("Hubtel.Callback.ValidationNotConfigured");
    }

    [Fact]
    public async Task Validator_ShouldAcceptSecretFromConfiguredQueryParameter()
    {
        var validator = CreateValidator(new CallbackValidationOptions
        {
            EnableValidation = true,
            SharedSecret = "s3cret-value",
            SecretQueryParameterName = "key",
        });
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=s3cret-value");

        (await validator.ValidateAsync(context)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validator_ShouldIgnoreQueryString_WhenNoParameterIsConfigured()
    {
        var validator = CreateValidator(new CallbackValidationOptions { EnableValidation = true, SharedSecret = "s3cret-value" });
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=s3cret-value");

        (await validator.ValidateAsync(context)).IsValid.Should().BeFalse();
    }

    // ---- StatusApiCallbackVerifier ----

    [Fact]
    public async Task Verifier_ShouldConfirmSuccess_WhenHubtelReportsPaid()
    {
        var outcome = await Verify(Status("Paid", "client-100", "txn-100"), "0000");

        outcome.Should().Be(CallbackVerificationOutcome.Verified);
    }

    [Theory]
    [InlineData("Unpaid", "client-100", "txn-100")]   // Hubtel says it was not paid
    [InlineData("Paid", "someone-else", "txn-100")]   // paid, but for a different reference
    [InlineData("Paid", "client-100", "txn-other")]   // paid, but a different transaction
    public async Task Verifier_ShouldNotConfirmSuccess_WhenHubtelDisagrees(string status, string reference, string transactionId)
    {
        var outcome = await Verify(Status(status, reference, transactionId), "0000");

        outcome.Should().Be(CallbackVerificationOutcome.NotConfirmed);
    }

    [Fact]
    public async Task Verifier_ShouldNotConfirmSuccess_WhenHubtelCannotBeReached()
    {
        var outcome = await Verify(
            OperationResult<TransactionStatusResult>.Failure(Error.Problem("Hubtel.Http.Status", "down")),
            "0000");

        outcome.Should().Be(CallbackVerificationOutcome.NotConfirmed);
    }

    [Fact]
    public async Task Verifier_ShouldSkipFailureCallbacks_WithoutCallingHubtel()
    {
        var gateway = new Mock<IHubtelTransactionStatusGateway>(MockBehavior.Strict);

        var outcome = await Verify(gateway, "2001");

        outcome.Should().Be(CallbackVerificationOutcome.Skipped);
    }

    [Fact]
    public async Task Verifier_ShouldSkip_WhenVerificationIsTurnedOff()
    {
        var gateway = new Mock<IHubtelTransactionStatusGateway>(MockBehavior.Strict);

        var outcome = await Verify(gateway, "0000", CallbackVerificationMode.None);

        outcome.Should().Be(CallbackVerificationOutcome.Skipped);
    }

    // ---- InMemoryCallbackAuditStore ----

    [Fact]
    public async Task AuditStore_ShouldReturnFinalResult_ToDuplicates()
    {
        var store = new InMemoryCallbackAuditStore();
        (await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
        await store.SaveResultAsync("txn", Result(isFinal: true), true, "0000", DateTimeOffset.UtcNow);

        var duplicate = await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow);

        duplicate.CanProcess.Should().BeFalse();
        duplicate.ExistingResult.Should().NotBeNull();
    }

    [Fact]
    public async Task AuditStore_ShouldLetAFinalCallbackThrough_AfterANonFinalOne()
    {
        var store = new InMemoryCallbackAuditStore();
        await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow);
        await store.SaveResultAsync("txn", Result(isFinal: false), false, "7777", DateTimeOffset.UtcNow);

        (await store.TryStartAsync("txn", "h2", "p2", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
    }

    [Fact]
    public async Task AuditStore_ShouldBlockConcurrentDelivery_ThenAllowRetryAfterFailure()
    {
        var store = new InMemoryCallbackAuditStore();
        await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow);

        var concurrent = await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow);
        concurrent.CanProcess.Should().BeFalse();
        concurrent.ExistingResult.Should().BeNull();

        await store.MarkFailureAsync("txn");
        (await store.TryStartAsync("txn", "h", "p", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
    }

    [Fact]
    public async Task AuditStore_ShouldTakeOverAnAbandonedClaim()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryCallbackAuditStore(clock);
        await store.TryStartAsync("txn", "h", "p", clock.GetUtcNow());

        clock.Advance(InMemoryCallbackAuditStore.ClaimTimeout + TimeSpan.FromSeconds(1));

        (await store.TryStartAsync("txn", "h", "p", clock.GetUtcNow())).CanProcess.Should().BeTrue();
    }

    private static CallbackValidator CreateValidator(CallbackValidationOptions options) =>
        new(OptionsFactory.Create(options), NullLogger<CallbackValidator>.Instance);

    private static Task<CallbackVerificationOutcome> Verify(
        OperationResult<TransactionStatusResult> status,
        string responseCode)
    {
        var gateway = new Mock<IHubtelTransactionStatusGateway>();
        gateway
            .Setup(x => x.CheckStatusAsync(It.Is<TransactionStatusQuery>(q => q.HubtelTransactionId == "txn-100"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(status);

        return Verify(gateway, responseCode);
    }

    private static Task<CallbackVerificationOutcome> Verify(
        Mock<IHubtelTransactionStatusGateway> gateway,
        string responseCode,
        CallbackVerificationMode mode = CallbackVerificationMode.StatusApi)
    {
        var verifier = new StatusApiCallbackVerifier(
            gateway.Object,
            OptionsFactory.Create(new DirectReceiveMoneyOptions { CallbackVerification = mode }));

        var callback = new ReceiveMoneyCallbackRequest(
            responseCode,
            "message",
            new ReceiveMoneyCallbackData(100m, null, null, null, null, "client-100", "txn-100", null, null, null));

        return verifier.VerifyAsync(callback, HubtelResponseDecisionFactory.Create(responseCode, "message"));
    }

    private static OperationResult<TransactionStatusResult> Status(string status, string clientReference, string transactionId) =>
        OperationResult<TransactionStatusResult>.Success(
            new TransactionStatusResult(status, clientReference, transactionId, null, null, null, null, 100m, null, null, null, "0000", "ok"));

    private static ReceiveMoneyCallbackResult Result(bool isFinal) =>
        new("client", "txn", "0000", ResponseCategory.Success, NextAction.None, isFinal, isFinal, null, null);

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
