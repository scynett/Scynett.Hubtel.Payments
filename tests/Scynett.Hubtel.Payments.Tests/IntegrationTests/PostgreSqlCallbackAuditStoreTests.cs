using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Decisions;
using Scynett.Hubtel.Payments.Storage.PostgreSql;
using Scynett.Hubtel.Payments.Tests.Fixtures;
using System.Diagnostics.CodeAnalysis;

using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace Scynett.Hubtel.Payments.Tests.IntegrationTests;

[Collection(PostgreSqlContainerCollectionDefinition.CollectionName)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit runs tests without a synchronization context.")]
public sealed class PostgreSqlCallbackAuditStoreTests : IAsyncLifetime
{
    private readonly PostgreSqlContainerFixture _fixture;
    private readonly string _tableName = $"audit_{Guid.NewGuid():N}";
    private PostgreSqlCallbackAuditStore? _store;

    public PostgreSqlCallbackAuditStoreTests(PostgreSqlContainerFixture fixture)
        => _fixture = fixture;

    [Fact]
    public async Task OnlyOneOfManyConcurrentDeliveries_ShouldBeAllowedToProcess()
    {
        // Two store instances stand in for two application instances behind a load balancer.
        await using var other = CreateStore(TimeSpan.FromMinutes(5));
        var now = DateTimeOffset.UtcNow;

        var attempts = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? _store! : other).TryStartAsync("txn-race", "hash", "{}", now)));

        attempts.Count(a => a.CanProcess).Should().Be(1);
        attempts.Where(a => !a.CanProcess).Should().OnlyContain(a => a.ExistingResult == null);
    }

    [Fact]
    public async Task FinalResult_ShouldBeReturnedToDuplicates_EvenFromAnotherInstance()
    {
        var result = Result(isFinal: true);
        (await _store!.TryStartAsync("txn-done", "hash", "{}", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
        await _store.SaveResultAsync("txn-done", result, true, "0000", DateTimeOffset.UtcNow);

        await using var other = CreateStore(TimeSpan.FromMinutes(5));
        var duplicate = await other.TryStartAsync("txn-done", "hash", "{}", DateTimeOffset.UtcNow);

        duplicate.CanProcess.Should().BeFalse();
        duplicate.ExistingResult.Should().BeEquivalentTo(result);
    }

    [Fact]
    public async Task NonFinalResult_ShouldNotBlockTheFinalCallback()
    {
        await _store!.TryStartAsync("txn-nonfinal", "hash", "{}", DateTimeOffset.UtcNow);
        await _store.SaveResultAsync("txn-nonfinal", Result(isFinal: false), false, "7777", DateTimeOffset.UtcNow);

        (await _store.TryStartAsync("txn-nonfinal", "hash2", "{}", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
    }

    [Fact]
    public async Task FailedProcessing_ShouldReleaseTheClaim()
    {
        await _store!.TryStartAsync("txn-fail", "hash", "{}", DateTimeOffset.UtcNow);
        (await _store.TryStartAsync("txn-fail", "hash", "{}", DateTimeOffset.UtcNow)).CanProcess.Should().BeFalse();

        await _store.MarkFailureAsync("txn-fail");

        (await _store.TryStartAsync("txn-fail", "hash", "{}", DateTimeOffset.UtcNow)).CanProcess.Should().BeTrue();
    }

    [Fact]
    public async Task AbandonedClaim_ShouldBeTakenOver_AfterTheClaimTimeout()
    {
        var claimedAt = DateTimeOffset.UtcNow;
        await _store!.TryStartAsync("txn-dead", "hash", "{}", claimedAt);

        var later = await _store.TryStartAsync("txn-dead", "hash", "{}", claimedAt + TimeSpan.FromMinutes(6));

        later.CanProcess.Should().BeTrue();
    }

    public async Task InitializeAsync()
    {
        _store = CreateStore(TimeSpan.FromMinutes(5));
        await _store.InitializeAsync();
    }

    public Task DisposeAsync()
        => _store is null ? Task.CompletedTask : _store.DisposeAsync().AsTask();

    private PostgreSqlCallbackAuditStore CreateStore(TimeSpan claimTimeout) =>
        new(
            OptionsFactory.Create(new PostgreSqlStorageOptions
            {
                ConnectionString = _fixture.ConnectionString,
                SchemaName = "hubtel",
                CallbackAuditTableName = _tableName,
                CallbackClaimTimeout = claimTimeout,
                AutoCreateSchema = true,
            }),
            NullLogger<PostgreSqlCallbackAuditStore>.Instance);

    private static ReceiveMoneyCallbackResult Result(bool isFinal) =>
        new(
            ClientReference: "client-1",
            TransactionId: "txn",
            ResponseCode: "0000",
            Category: ResponseCategory.Success,
            NextAction: NextAction.None,
            IsFinal: isFinal,
            IsSuccess: isFinal,
            CustomerMessage: "Payment successful.",
            RawMessage: "Success",
            Amount: 12.50m,
            Charges: 0.25m);
}
