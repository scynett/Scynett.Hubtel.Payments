using FluentAssertions;

using FluentValidation;

using Microsoft.Extensions.Logging;

using Moq;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Infrastructure.Storage;
using Scynett.Hubtel.Payments.Tests.Testing.TestBases;

namespace Scynett.Hubtel.Payments.Tests.UnitTests;

public sealed class ReceiveMoneyCallbackProcessorTests : UnitTestBase
{
    private readonly Mock<IPendingTransactionsStore> _pendingStore = new();
    private readonly Mock<ICallbackAuditStore> _auditStore = new();
    private readonly Mock<IReceiveMoneyCallbackVerifier> _verifier = new();

    public ReceiveMoneyCallbackProcessorTests()
    {
        _verifier
            .Setup(x => x.VerifyAsync(It.IsAny<ReceiveMoneyCallbackRequest>(), It.IsAny<HandlingDecision>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CallbackVerificationOutcome.Verified);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldReturnExistingResult_WhenDuplicate()
    {
        var existingResult = CreateResult();
        SetupStart(new CallbackAuditStartResult(false, existingResult));
        var reactions = 0;

        var result = await CreateProcessor().ExecuteAsync(CreateRequest(), (_, _) => { reactions++; return Task.CompletedTask; });

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(existingResult);
        reactions.Should().Be(0, "a duplicate of a completed callback must not make the application react twice");
        _pendingStore.Verify(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldPersistResultAndRemovePending_OnFinalDecision()
    {
        SetupStart(new CallbackAuditStartResult(true, null));

        var result = await CreateProcessor().ExecuteAsync(CreateRequest(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _pendingStore.Verify(x => x.RemoveAsync("txn-100", It.IsAny<CancellationToken>()), Times.Once);
        _pendingStore.Verify(x => x.RemoveAsync("ref:client-100", It.IsAny<CancellationToken>()), Times.Once);
        _auditStore.Verify(x => x.SaveResultAsync("txn-100", It.IsAny<ReceiveMoneyCallbackResult>(), true, "0000", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldReturnFailure_WhenInFlightAndNoResult()
    {
        SetupStart(new CallbackAuditStartResult(false, null));

        var result = await CreateProcessor().ExecuteAsync(CreateRequest(), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Hubtel.Callback.InFlight");
    }

    [Fact]
    public async Task ExecuteAsync_ShouldMarkFailure_WhenExceptionOccurs()
    {
        _pendingStore.Setup(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        SetupStart(new CallbackAuditStartResult(true, null));

        var result = await CreateProcessor().ExecuteAsync(CreateRequest(), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Hubtel.Callback.Exception");
        _auditStore.Verify(x => x.MarkFailureAsync("txn-100", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldNotActOnSuccessClaim_WhenHubtelDoesNotConfirmIt()
    {
        SetupStart(new CallbackAuditStartResult(true, null));
        _verifier
            .Setup(x => x.VerifyAsync(It.IsAny<ReceiveMoneyCallbackRequest>(), It.IsAny<HandlingDecision>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CallbackVerificationOutcome.NotConfirmed);
        var reactions = 0;

        var result = await CreateProcessor().ExecuteAsync(CreateRequest(), (_, _) => { reactions++; return Task.CompletedTask; });

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Hubtel.Callback.NotConfirmed");
        result.Error.Type.Should().Be(ErrorType.Problem, "an unconfirmed callback must be retryable, not rejected for good");
        reactions.Should().Be(0);

        // The payment stays tracked so the worker can still resolve it, and the claim is released.
        _pendingStore.Verify(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _auditStore.Verify(x => x.SaveResultAsync(It.IsAny<string>(), It.IsAny<ReceiveMoneyCallbackResult>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        _auditStore.Verify(x => x.MarkFailureAsync("txn-100", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldLeaveCallbackUnprocessed_WhenApplicationReactionThrows()
    {
        SetupStart(new CallbackAuditStartResult(true, null));

        var result = await CreateProcessor().ExecuteAsync(
            CreateRequest(),
            (_, _) => throw new InvalidOperationException("database down"));

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Hubtel.Callback.Exception");

        // Not recorded as done and still tracked: Hubtel's retry must run the reaction again.
        _auditStore.Verify(x => x.SaveResultAsync(It.IsAny<string>(), It.IsAny<ReceiveMoneyCallbackResult>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        _pendingStore.Verify(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _auditStore.Verify(x => x.MarkFailureAsync("txn-100", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldReleaseClaim_EvenWhenTheRequestWasCancelled()
    {
        SetupStart(new CallbackAuditStartResult(true, null));
        using var cts = new CancellationTokenSource();

        await CreateProcessor().ExecuteAsync(
            CreateRequest(),
            async (_, _) =>
            {
                await cts.CancelAsync().ConfigureAwait(true);
                throw new OperationCanceledException(cts.Token);
            },
            cts.Token);

        _auditStore.Verify(x => x.MarkFailureAsync("txn-100", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldReactThenAcknowledge_InThatOrder()
    {
        SetupStart(new CallbackAuditStartResult(true, null));
        var order = new List<string>();
        _pendingStore.Setup(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("remove-pending")).Returns(Task.CompletedTask);
        _auditStore.Setup(x => x.SaveResultAsync(It.IsAny<string>(), It.IsAny<ReceiveMoneyCallbackResult>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("save-result")).Returns(Task.CompletedTask);

        await CreateProcessor().ExecuteAsync(CreateRequest(), (_, _) => { order.Add("react"); return Task.CompletedTask; });

        order.Should().Equal("react", "remove-pending", "remove-pending", "save-result");
    }

    private ReceiveMoneyCallbackProcessor CreateProcessor()
    {
        var validator = new Mock<IValidator<ReceiveMoneyCallbackRequest>>();
        validator.Setup(v => v.ValidateAsync(It.IsAny<ReceiveMoneyCallbackRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FluentValidation.Results.ValidationResult());

        return new ReceiveMoneyCallbackProcessor(
            _pendingStore.Object,
            _auditStore.Object,
            _verifier.Object,
            validator.Object,
            Mock.Of<ILogger<ReceiveMoneyCallbackProcessor>>());
    }

    private void SetupStart(CallbackAuditStartResult start) =>
        _auditStore
            .Setup(x => x.TryStartAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(start);

    private static ReceiveMoneyCallbackRequest CreateRequest() =>
        new(
            ResponseCode: "0000",
            Message: "Success",
            new ReceiveMoneyCallbackData(
                Amount: 100m,
                Charges: 2m,
                AmountAfterCharges: 98m,
                AmountCharged: 100m,
                Description: "Payment complete",
                ClientReference: "client-100",
                TransactionId: "txn-100",
                ExternalTransactionId: "ext-1",
                OrderId: "order-1",
                PaymentDate: DateTimeOffset.UtcNow));

    private static ReceiveMoneyCallbackResult CreateResult() =>
        new(
            ClientReference: "client-100",
            TransactionId: "txn-100",
            ResponseCode: "0000",
            Category: ResponseCategory.Success,
            NextAction: NextAction.None,
            IsFinal: true,
            IsSuccess: true,
            CustomerMessage: "Done",
            RawMessage: "Success",
            Amount: 100m,
            Charges: 2m,
            AmountAfterCharges: 98m,
            AmountCharged: 100m,
            Description: "Payment complete",
            ExternalTransactionId: "ext-1",
            OrderId: "order-1",
            PaymentDate: DateTimeOffset.UtcNow);
}
