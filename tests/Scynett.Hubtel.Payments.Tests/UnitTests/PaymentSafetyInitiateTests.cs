using FluentAssertions;

using FluentValidation;
using FluentValidation.Results;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Scynett.Hubtel.Payments.Application.Abstractions.Gateways.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Initiate;
using Scynett.Hubtel.Payments.Infrastructure.Storage;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.Tests.Testing.TestBases;

using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace Scynett.Hubtel.Payments.Tests.UnitTests;

/// <summary>
/// A payment must be tracked from before the request is sent until its outcome is known.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Unit tests run without a synchronization context.")]
public sealed class PaymentSafetyInitiateTests : UnitTestBase
{
    private readonly Mock<IHubtelReceiveMoneyGateway> _gateway = new();
    private readonly Mock<IPendingTransactionsStore> _pendingStore = new();
    private readonly List<string> _calls = [];
    private readonly InitiateReceiveMoneyRequest _request = InitiateReceiveMoneyRequestBuilder.ValidRequest();

    private string ProvisionalKey => "ref:" + _request.ClientReference;

    public PaymentSafetyInitiateTests()
    {
        _pendingStore
            .Setup(x => x.AddAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, DateTimeOffset, CancellationToken>((id, _, _, _) => _calls.Add("add:" + id))
            .Returns(Task.CompletedTask);
        _pendingStore
            .Setup(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((id, _) => _calls.Add("remove:" + id))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Accepted_ShouldRecordBeforeSending_ThenSwapToHubtelId()
    {
        SetupGateway(new GatewayInitiateReceiveMoneyResult("0001", "Accepted", "txn-1"));

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsSuccess.Should().BeTrue();
        _calls.Should().Equal(
            "add:" + ProvisionalKey,
            "send",
            "add:txn-1",
            "remove:" + ProvisionalKey);
    }

    [Fact]
    public async Task UnknownOutcome_ShouldKeepProvisionalEntry_ForTheWorker()
    {
        SetupGateway(new GatewayInitiateReceiveMoneyResult("HTTP_ERROR", "timeout", null));

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsFailure.Should().BeTrue();
        result.Error.Metadata!["isFinal"].Should().Be("false");
        _calls.Should().Equal("add:" + ProvisionalKey, "send");
    }

    [Fact]
    public async Task AcceptedWithoutTransactionId_ShouldKeepProvisionalEntry()
    {
        SetupGateway(new GatewayInitiateReceiveMoneyResult("0001", "Accepted", null));

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsSuccess.Should().BeTrue();
        _calls.Should().Equal("add:" + ProvisionalKey, "send");
    }

    [Fact]
    public async Task WhenThePaymentCannotBeRecorded_NothingIsSentToHubtel()
    {
        _pendingStore
            .Setup(x => x.AddAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        SetupGateway(new GatewayInitiateReceiveMoneyResult("0001", "Accepted", "txn-1"));

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsFailure.Should().BeTrue();
        result.Error.Metadata.Should().NotContainKey("isFinal", "nothing was sent, so this failure is definitive");
        _gateway.Verify(
            x => x.InitiateAsync(It.IsAny<GatewayInitiateReceiveMoneyRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task StorageFailureAfterHubtelAccepted_ShouldBeReportedAsUnknown_AndStayTracked()
    {
        SetupGateway(new GatewayInitiateReceiveMoneyResult("0001", "Accepted", "txn-1"));
        _pendingStore
            .Setup(x => x.AddAsync("txn-1", It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("DirectReceiveMoney.UnhandledException");
        result.Error.Metadata!["isFinal"].Should().Be("false", "the customer has a live payment prompt");
        result.Error.Metadata["shouldRetry"].Should().Be("true");
        _calls.Should().NotContain("remove:" + ProvisionalKey, "the provisional entry is what lets the worker resolve it");
    }

    [Fact]
    public async Task ExceptionWhileSending_ShouldBeReportedAsUnknown()
    {
        _gateway
            .Setup(x => x.InitiateAsync(It.IsAny<GatewayInitiateReceiveMoneyRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await CreateProcessor().ExecuteAsync(_request);

        result.IsFailure.Should().BeTrue();
        result.Error.Metadata!["isFinal"].Should().Be("false");
        _calls.Should().Equal("add:" + ProvisionalKey);
    }

    private void SetupGateway(GatewayInitiateReceiveMoneyResult response) =>
        _gateway
            .Setup(x => x.InitiateAsync(It.IsAny<GatewayInitiateReceiveMoneyRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("send"))
            .ReturnsAsync(response);

    private InitiateReceiveMoneyProcessor CreateProcessor()
    {
        var validator = new Mock<IValidator<InitiateReceiveMoneyRequest>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<InitiateReceiveMoneyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());

        return new InitiateReceiveMoneyProcessor(
            _gateway.Object,
            _pendingStore.Object,
            OptionsFactory.Create(new HubtelOptions { MerchantAccountNumber = "POS-1" }),
            OptionsFactory.Create(new DirectReceiveMoneyOptions()),
            validator.Object,
            NullLogger<InitiateReceiveMoneyProcessor>.Instance);
    }
}
