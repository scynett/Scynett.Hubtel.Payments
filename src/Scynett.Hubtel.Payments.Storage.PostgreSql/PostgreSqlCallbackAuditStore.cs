using System.Text.Json;

using Dapper;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Npgsql;

using Scynett.Hubtel.Payments.Application.Features.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.Infrastructure.Storage;

namespace Scynett.Hubtel.Payments.Storage.PostgreSql;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="ICallbackAuditStore"/>.
/// </summary>
/// <remarks>
/// Makes callback processing idempotent across restarts and across instances: the claim on a transaction
/// is a single atomic statement, so of any number of instances receiving the same callback exactly one
/// processes it. A claim held longer than <see cref="PostgreSqlStorageOptions.CallbackClaimTimeout"/> is
/// treated as abandoned (the instance holding it died) and can be taken over.
/// </remarks>
public sealed class PostgreSqlCallbackAuditStore : ICallbackAuditStore, IAsyncDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly PostgreSqlStorageOptions _options;
    private readonly ILogger<PostgreSqlCallbackAuditStore> _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public PostgreSqlCallbackAuditStore(
        IOptions<PostgreSqlStorageOptions> options,
        ILogger<PostgreSqlCallbackAuditStore> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException(
                $"PostgreSQL connection string is required. Configure '{PostgreSqlStorageOptions.SectionName}:ConnectionString'.");
        }

        _dataSource = NpgsqlDataSource.Create(_options.ConnectionString);
    }

    /// <summary>
    /// Ensures the schema and table exist. Called automatically on first use when
    /// <see cref="PostgreSqlStorageOptions.AutoCreateSchema"/> is enabled.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            if (_options.AutoCreateSchema)
            {
                var sql = $"""
                    CREATE SCHEMA IF NOT EXISTS "{_options.SchemaName}";

                    CREATE TABLE IF NOT EXISTS {_options.FullCallbackAuditTableName} (
                        transaction_id VARCHAR(100) PRIMARY KEY,
                        payload_hash VARCHAR(64) NOT NULL,
                        raw_payload TEXT NOT NULL,
                        received_at_utc TIMESTAMPTZ NOT NULL,
                        claimed_at_utc TIMESTAMPTZ NULL,
                        is_final BOOLEAN NOT NULL DEFAULT FALSE,
                        is_success BOOLEAN NULL,
                        response_code VARCHAR(20) NULL,
                        result_json TEXT NULL,
                        processed_at_utc TIMESTAMPTZ NULL
                    );
                    """;

                var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using (connection.ConfigureAwait(false))
                {
                    await connection.ExecuteAsync(Command(sql, null, cancellationToken)).ConfigureAwait(false);
                }

                PostgreSqlStorageLogMessages.SchemaInitialized(_logger, _options.FullCallbackAuditTableName);
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<CallbackAuditStartResult> TryStartAsync(
        string transactionId,
        string payloadHash,
        string rawPayload,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        // One statement: insert the claim, or take it over if the transaction is not finished and
        // nobody holds a live claim. A row comes back only for the caller that won.
        var claimSql = $"""
            INSERT INTO {_options.FullCallbackAuditTableName} AS a
                (transaction_id, payload_hash, raw_payload, received_at_utc, claimed_at_utc)
            VALUES (@TransactionId, @PayloadHash, @RawPayload, @Now, @Now)
            ON CONFLICT (transaction_id) DO UPDATE
                SET payload_hash = EXCLUDED.payload_hash,
                    raw_payload = EXCLUDED.raw_payload,
                    received_at_utc = EXCLUDED.received_at_utc,
                    claimed_at_utc = EXCLUDED.claimed_at_utc
                WHERE a.is_final = FALSE
                  AND (a.claimed_at_utc IS NULL OR a.claimed_at_utc < @StaleBefore)
            RETURNING a.transaction_id;
            """;

        var existingSql = $"""
            SELECT result_json
            FROM {_options.FullCallbackAuditTableName}
            WHERE transaction_id = @TransactionId AND is_final = TRUE;
            """;

        var now = receivedAtUtc.UtcDateTime;

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var claimed = await connection.QueryFirstOrDefaultAsync<string?>(
                Command(
                    claimSql,
                    new
                    {
                        TransactionId = transactionId,
                        PayloadHash = payloadHash,
                        RawPayload = rawPayload,
                        Now = now,
                        StaleBefore = now - _options.CallbackClaimTimeout,
                    },
                    cancellationToken)).ConfigureAwait(false);

            if (claimed is not null)
                return new CallbackAuditStartResult(true, null);

            var resultJson = await connection.QueryFirstOrDefaultAsync<string?>(
                Command(existingSql, new { TransactionId = transactionId }, cancellationToken)).ConfigureAwait(false);

            var existing = string.IsNullOrWhiteSpace(resultJson)
                ? null
                : JsonSerializer.Deserialize<ReceiveMoneyCallbackResult>(resultJson, SerializerOptions);

            // No final result means another delivery holds a live claim.
            return new CallbackAuditStartResult(false, existing);
        }
    }

    public async Task SaveResultAsync(
        string transactionId,
        ReceiveMoneyCallbackResult result,
        bool isSuccess,
        string responseCode,
        DateTimeOffset processedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var sql = $"""
            INSERT INTO {_options.FullCallbackAuditTableName}
                (transaction_id, payload_hash, raw_payload, received_at_utc, claimed_at_utc,
                 is_final, is_success, response_code, result_json, processed_at_utc)
            VALUES (@TransactionId, '', '', @ProcessedAtUtc, NULL,
                    @IsFinal, @IsSuccess, @ResponseCode, @ResultJson, @ProcessedAtUtc)
            ON CONFLICT (transaction_id) DO UPDATE
                SET claimed_at_utc = NULL,
                    is_final = EXCLUDED.is_final,
                    is_success = EXCLUDED.is_success,
                    response_code = EXCLUDED.response_code,
                    result_json = EXCLUDED.result_json,
                    processed_at_utc = EXCLUDED.processed_at_utc;
            """;

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                Command(
                    sql,
                    new
                    {
                        TransactionId = transactionId,
                        result.IsFinal,
                        IsSuccess = isSuccess,
                        ResponseCode = responseCode,
                        ResultJson = JsonSerializer.Serialize(result, SerializerOptions),
                        ProcessedAtUtc = processedAtUtc.UtcDateTime,
                    },
                    cancellationToken)).ConfigureAwait(false);
        }
    }

    public async Task MarkFailureAsync(
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var sql = $"""
            UPDATE {_options.FullCallbackAuditTableName}
            SET claimed_at_utc = NULL
            WHERE transaction_id = @TransactionId AND is_final = FALSE;
            """;

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                Command(sql, new { TransactionId = transactionId }, cancellationToken)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync().ConfigureAwait(false);
        _initLock.Dispose();
    }

    private CommandDefinition Command(string sql, object? parameters, CancellationToken cancellationToken)
        => new(
            sql,
            parameters,
            commandTimeout: _options.CommandTimeoutSeconds,
            cancellationToken: cancellationToken);
}
