using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Scynett.Hubtel.Payments.Application.Common;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Status;
using Scynett.Hubtel.Payments.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Infrastructure.BackgroundWorkers;
using Scynett.Hubtel.Payments.Infrastructure.Storage;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.Tests.Testing.TestBases;

using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace Scynett.Hubtel.Payments.Tests.UnitTests;

/// <summary>
/// The worker must tell the application what it found, and only then stop tracking the payment.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "Unit tests run without a synchronization context.")]
public sealed class PaymentSafetyWorkerTests : UnitTestBase
{
    private readonly Mock<IPendingTransactionsStore> _store = new();
    private readonly Mock<IDirectReceiveMoney> _direct = new();
    private readonly Mock<IPendingTransactionResolvedHandler> _handler = new();
    private readonly List<PendingTransactionResolution> _resolutions = [];

    public PaymentSafetyWorkerTests()
    {
        _handler
            .Setup(x => x.OnResolvedAsync(It.IsAny<PendingTransactionResolution>(), It.IsAny<CancellationToken>()))
            .Callback<PendingTransactionResolution, CancellationToken>((r, _) => _resolutions.Add(r))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task PaidTransaction_ShouldBeReportedToTheApplication_ThenRemoved()
    {
        SetupPending(new PendingTransaction("client-1", "txn-1", MinutesAgo(10)));
        SetupStatus(Status("Paid", "client-1", "txn-1"));

        await RunAsync();

        var resolution = _resolutions.Should().ContainSingle().Subject;
        resolution.Outcome.Should().Be(PendingTransactionOutcome.Paid);
        resolution.ClientReference.Should().Be("client-1");
        resolution.HubtelTransactionId.Should().Be("txn-1");
        _store.Verify(x => x.RemoveAsync("txn-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenTheApplicationFailsToHandleTheOutcome_TheTransactionStaysPending()
    {
        SetupPending(new PendingTransaction("client-1", "txn-1", MinutesAgo(10)));
        SetupStatus(Status("Paid", "client-1", "txn-1"));
        _handler
            .Setup(x => x.OnResolvedAsync(It.IsAny<PendingTransactionResolution>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        await RunAsync();

        _store.Verify(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProvisionalEntry_ShouldBeResolvedByClientReference()
    {
        SetupPending(new PendingTransaction("client-9", "ref:client-9", MinutesAgo(10)));
        TransactionStatusQuery? seen = null;
        _direct
            .Setup(x => x.CheckStatusAsync(It.IsAny<TransactionStatusQuery>(), It.IsAny<CancellationToken>()))
            .Callback<TransactionStatusQuery, CancellationToken>((q, _) => seen = q)
            .ReturnsAsync(Status("Paid", "client-9", "txn-from-hubtel"));

        await RunAsync();

        seen!.ClientReference.Should().Be("client-9");
        seen.HubtelTransactionId.Should().BeNull();
        _resolutions.Should().ContainSingle().Which.HubtelTransactionId.Should().Be("txn-from-hubtel");
        _store.Verify(x => x.RemoveAsync("ref:client-9", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unpaid_ShouldNotBeFinal_WhileTheCustomerCouldStillApprove()
    {
        SetupPending(new PendingTransaction("client-1", "txn-1", MinutesAgo(10)));
        SetupStatus(Status("Unpaid", "client-1", "txn-1"));

        await RunAsync(o => o.UnpaidGracePeriod = TimeSpan.FromMinutes(15));

        _resolutions.Should().BeEmpty();
        _store.Verify(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unpaid_ShouldBeFinal_OnceOldEnough()
    {
        SetupPending(new PendingTransaction("client-1", "txn-1", MinutesAgo(20)));
        SetupStatus(Status("Unpaid", "client-1", "txn-1"));

        await RunAsync(o => o.UnpaidGracePeriod = TimeSpan.FromMinutes(15));

        _resolutions.Should().ContainSingle().Which.Outcome.Should().Be(PendingTransactionOutcome.Unpaid);
    }

    [Fact]
    public async Task TransactionThatCannotBeResolved_ShouldExpireAsUnknown_NotVanish()
    {
        SetupPending(new PendingTransaction("client-1", "ref:client-1", DateTimeOffset.UtcNow - TimeSpan.FromHours(25)));
        SetupStatus(OperationResult<TransactionStatusResult>.Failure(Error.Failure("Hubtel.StatusCheckFailed", "not found")));

        await RunAsync(o => o.MaxPendingAge = TimeSpan.FromHours(24));

        var resolution = _resolutions.Should().ContainSingle().Subject;
        resolution.Outcome.Should().Be(PendingTransactionOutcome.Expired);
        resolution.ClientReference.Should().Be("client-1");
        resolution.Status.Should().BeNull();
        _store.Verify(x => x.RemoveAsync("ref:client-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StuckTransactions_ShouldNotStarveTheOnesBehindThem()
    {
        var pending = Enumerable.Range(1, 5)
            .Select(i => new PendingTransaction($"client-{i}", $"txn-{i}", MinutesAgo(10)))
            .ToArray();
        SetupPending(pending);
        var checkedIds = new List<string>();
        _direct
            .Setup(x => x.CheckStatusAsync(It.IsAny<TransactionStatusQuery>(), It.IsAny<CancellationToken>()))
            .Callback<TransactionStatusQuery, CancellationToken>((q, _) => checkedIds.Add(q.HubtelTransactionId!))
            .ReturnsAsync(Status("Processing", "c", "t"));

        using var worker = CreateWorker(o => o.BatchSize = 2);
        await worker.ProcessBatchAsync(CancellationToken.None);
        await worker.ProcessBatchAsync(CancellationToken.None);
        await worker.ProcessBatchAsync(CancellationToken.None);

        checkedIds.Should().Equal("txn-1", "txn-2", "txn-3", "txn-4", "txn-5", "txn-1");
    }

    private async Task RunAsync(Action<PendingTransactionsWorkerOptions>? configure = null)
    {
        using var worker = CreateWorker(configure);
        await worker.ProcessBatchAsync(CancellationToken.None);
    }

    private PendingTransactionsWorker CreateWorker(Action<PendingTransactionsWorkerOptions>? configure)
    {
        var options = new PendingTransactionsWorkerOptions
        {
            CallbackGracePeriod = TimeSpan.FromMinutes(5),
        };
        configure?.Invoke(options);

        return new PendingTransactionsWorker(
            _store.Object,
            _direct.Object,
            OptionsFactory.Create(options),
            NullLogger<PendingTransactionsWorker>.Instance,
            [_handler.Object]);
    }

    private void SetupPending(params PendingTransaction[] pending) =>
        _store.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(pending);

    private void SetupStatus(OperationResult<TransactionStatusResult> result) =>
        _direct
            .Setup(x => x.CheckStatusAsync(It.IsAny<TransactionStatusQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static DateTimeOffset MinutesAgo(int minutes) => DateTimeOffset.UtcNow - TimeSpan.FromMinutes(minutes);

    private static OperationResult<TransactionStatusResult> Status(string status, string clientReference, string transactionId) =>
        OperationResult<TransactionStatusResult>.Success(
            new TransactionStatusResult(
                Status: status,
                ClientReference: clientReference,
                TransactionId: transactionId,
                ExternalTransactionId: null,
                PaymentMethod: null,
                CurrencyCode: null,
                IsFulfilled: null,
                Amount: null,
                Charges: null,
                AmountAfterCharges: null,
                Date: null,
                RawResponseCode: "0000",
                RawMessage: "ok"));
}
