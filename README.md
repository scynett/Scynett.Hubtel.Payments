# Scynett.Hubtel.Payments
Scynett.Hubtel.Payments is a production-grade .NET SDK for Hubtel Direct Receive Money, designed with idempotent callbacks, opinionated validation, and DI-first integration.

Built for real-world payment systems in Ghana.

## Build status & packages
[![CI](https://github.com/scynett/Scynett.Hubtel.Payments/actions/workflows/ci.yml/badge.svg)](https://github.com/scynett/Scynett.Hubtel.Payments/actions/workflows/ci.yml)
[![Release & Publish](https://github.com/scynett/Scynett.Hubtel.Payments/actions/workflows/release-and-publish.yml/badge.svg)](https://github.com/scynett/Scynett.Hubtel.Payments/actions/workflows/release-and-publish.yml)
[![NuGet](https://img.shields.io/nuget/v/ScynettPayments.svg)](https://www.nuget.org/packages/ScynettPayments)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

---

## Quick Start

### Install
```bash
dotnet add package ScynettPayments
dotnet add package ScynettPayments.AspNetCore        # callback endpoint and guards
dotnet add package ScynettPayments.Storage.PostgreSql # durable stores (use in production)
```

### Configure services
```csharp
using Scynett.Hubtel.Payments.DependencyInjection;
using Scynett.Hubtel.Payments.Options;
using Scynett.Hubtel.Payments.AspNetCore.Common.Http;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney;
using Scynett.Hubtel.Payments.AspNetCore.DirectReceiveMoney.Callback;
using Scynett.Hubtel.Payments.DirectReceiveMoney;
using Scynett.Hubtel.Payments.Storage.PostgreSql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<HubtelOptions>()
    .Bind(builder.Configuration.GetSection(HubtelOptions.SectionName));

builder.Services.AddOptions<DirectReceiveMoneyOptions>().Configure(o =>
{
    o.PosSalesId = "POS-123"; // fallback POS Sales ID
});

builder.Services.AddHubtelPayments();
builder.Services.AddHubtelPostgreSqlStorage(builder.Configuration.GetConnectionString("Database")!);

// Resolves payments whose callback never arrived, and tells you the outcome.
builder.Services.AddScoped<IPendingTransactionResolvedHandler, MyResolvedHandler>();
builder.Services.AddHubtelPaymentsWorker();

// Your reaction to a callback. Runs once per callback; throw to have Hubtel redeliver.
builder.Services.AddScoped<IReceiveMoneyCallbackHandler, MyCallbackHandler>();

var app = builder.Build();
app.UseHubtelCorrelation(); // correlates inbound callbacks with outbound requests
app.MapHubtelDirectReceiveMoney(); // POST /hubtel/direct-receive-money/callback
app.Run();
```

### Initiate a payment
```csharp
[ApiController]
[Route("api/payments")]
public sealed class PaymentsController : ControllerBase
{
    private readonly IDirectReceiveMoney _direct;

    public PaymentsController(IDirectReceiveMoney direct) => _direct = direct;

    [HttpPost("initiate")]
    public async Task<IActionResult> Initiate(
        [FromBody] InitiateReceiveMoneyRequest request,
        CancellationToken ct)
    {
        var result = await _direct.InitiateAsync(request, ct);
        return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
    }
}
```

---

## Features
- ✅ Direct Receive Money initiation (`InitiateAsync`).
- ✅ Callback processing that is idempotent across restarts and instances (PostgreSQL audit store), with success callbacks confirmed against Hubtel's status API before they are acted on.
- ✅ Transaction status checks (`CheckStatusAsync`) with Refit clients.
- ✅ `OperationResult<T>` envelope + rich `Error` metadata (ProviderCode, ProviderMessage, metadata dictionary).
- ✅ Every payment is tracked from before the request is sent; the opt-in `PendingTransactionsWorker` resolves the ones whose callback or answer was lost and reports the outcome to your handler.
- ✅ The debit request is never retried automatically.
- ✅ Correlation + observability: ActivitySource instrumentation, `X-Correlation-Id` propagation, structured logging hooks.
- ✅ Handles Hubtel error codes and categorizes responses (success/pending/config errors/etc.).
- 🧭 Roadmap: additional Hubtel APIs (payouts, refunds), more storage providers, docs site.

---

## Requirements
- .NET 9.0 or .NET 10.0.
- Hubtel API credentials (Client ID, Client Secret).
- A public HTTPS callback endpoint for Receive Money callbacks.
- A durable store. The defaults are in-memory and lose pending payments and idempotency state on restart; use the PostgreSQL package (or your own `IPendingTransactionsStore` and `ICallbackAuditStore`) in production.
- Your server's public IP whitelisted by Hubtel for the Transaction Status API. Callback verification and the worker both depend on it.

---

## Configuration

### Required options (`HubtelOptions`)
| Property | Description |
|----------|-------------|
| `ClientId` | Hubtel API client ID (Basic auth username). |
| `ClientSecret` | Hubtel API client secret (Basic auth password). |
| `MerchantAccountNumber` | POS Sales ID (used unless overridden in `DirectReceiveMoneyOptions`). |
| `ReceiveMoneyBaseAddress` / `TransactionStatusBaseAddress` | Base URLs for Hubtel endpoints (defaults to Hubtel production). |
| `TimeoutSeconds` | HttpClient timeout applied to Refit clients. |

### Optional options
| Options class | Key properties |
|---------------|----------------|
| `DirectReceiveMoneyOptions` | `PosSalesId` override, `AllowedChannels`, `CallbackVerification` (default `StatusApi`). |
| `HubtelOptions.Resilience` | Retries and circuit breaker for the status call. The debit request is never retried. |
| `CallbackValidationOptions` | Shared secret (header or query parameter) and source IP allow list for the callback endpoint. |
| `PendingTransactionsWorkerOptions` | `CallbackGracePeriod`, `PollInterval`, `BatchSize`, `UnpaidGracePeriod`, `MaxPendingAge`. |
| `PendingTransactionsCleanupOptions` | `RetentionPeriod`, `CleanupInterval`. |
| `PostgreSqlStorageOptions` (if using SQL store) | `ConnectionString`, `SchemaName`, `TableName`, `CallbackAuditTableName`, `AutoCreateSchema`. |

Example `appsettings.json`:
```json
{
  "Hubtel": {
    "ClientId": "your-client-id",
    "ClientSecret": "your-client-secret",
    "MerchantAccountNumber": "POS-123",
    "ReceiveMoneyBaseAddress": "https://rmp.hubtel.com",
    "TransactionStatusBaseAddress": "https://api-txnstatus.hubtel.com"
  },
  "Hubtel:Storage:PostgreSql": {
    "ConnectionString": "Host=localhost;Database=hubtel;Username=user;Password=pass",
    "SchemaName": "hubtel",
    "TableName": "pending_transactions"
  }
}
```

---

## Upgrading
Behaviour and API changes are described per release: [0.3.0](docs/CONSUMER-MIGRATION-0.3.0.md), [0.2.0](docs/CONSUMER-MIGRATION-0.2.0.md).

---

## Error handling model
All entry points return `OperationResult<T>`:
```csharp
var result = await _direct.InitiateAsync(request, ct);
if (result.IsSuccess)
{
    // result.Value is InitiateReceiveMoneyResult
}
else
{
    // result.Error is Error (Code, Description, ProviderCode, ProviderMessage, Metadata)
}
```
Common error codes:

| Code | Meaning |
|------|---------|
| `DirectReceiveMoney.ValidationFailed` | FluentValidation rejected the request. |
| `DirectReceiveMoney.MissingPosSalesId` | No POS Sales ID configured. |
| `DirectReceiveMoney.UnhandledException` | Unexpected exception (see `error.Metadata["exception"]`). |
| `Hubtel.Callback.Validation` | Incoming callback payload invalid. |
| `Hubtel.Callback.Exception` | Exception while processing callback. |
| `TransactionStatus.InvalidQuery` | Status query missing identifiers. |
| `Hubtel.StatusCheckFailed` | Hubtel returned a non-success response code for status check. |

Inspect `Error.ProviderCode`/`ProviderMessage` to surface native Hubtel error codes to operators or to control retry logic.

---

## Versioning & releases
- Uses a single [Semantic Versioning](https://semver.org/) line (MAJOR.MINOR.PATCH) shared by all NuGet packages. The version is centrally managed via `Directory.Build.props`.
- [release-please](https://github.com/googleapis/release-please) watches `main`, uses Conventional Commit PR titles to compute the next SemVer, and opens a release PR with the changelog.
- Merging the release PR triggers [`release-and-publish.yml`](.github/workflows/release-and-publish.yml), which tags the repo (`vX.Y.Z`), creates the GitHub Release, and publishes every package (`ScynettPayments`, `ScynettPayments.AspNetCore`, `ScynettPayments.Storage.PostgreSql`) to NuGet.org automatically.
- Every PR also runs [`preview-next-version.yml`](.github/workflows/preview-next-version.yml) to show what version would be released if merged, so you can confirm the bump before landing changes.
- No manual tagging or pushing is required, but PR titles **must** follow Conventional Commits (see [CONTRIBUTING.md](CONTRIBUTING.md)) because squash merges make the title the final commit message.

---

## Security notes
- Always use HTTPS callback URLs and enforce domain/IP allowlists where possible.
- Hubtel does not sign callbacks. Leave `CallbackVerification` on so a success callback is confirmed with Hubtel before your handler sees it, and enable `AddHubtelCallbackValidation` (shared secret and/or IP allow list) to keep strangers off the endpoint.
- The transaction status endpoint is not mapped by default. If you map it (`MapHubtelTransactionStatus()`), require authorization on it.
- Do not log `ClientSecret` or raw Hubtel payloads; the SDK already masks MSISDN except when explicitly needed.
- Rotate credentials regularly and scope Hubtel API keys to the minimum required permissions.

---

## Roadmap
- [ ] Support additional Hubtel APIs (payouts, refunds, account info).
- [ ] Additional storage providers (Redis, Azure Table Storage).
- [ ] Docs site with deeper guides and troubleshooting.
- [ ] More ASP.NET Core helpers (attribute routing, webhook signature filters).

---

## Contributing
Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for development workflow, release process, and code style guidelines.

---

## License
[MIT](LICENSE)
