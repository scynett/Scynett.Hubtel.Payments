# Upgrading to 0.3.0 — payment safety

0.2.0 made the SDK stop *saying* a payment failed when it did not know. 0.3.0 closes the paths where a
payment could still be lost, duplicated or forged. Several of these changes alter behaviour and a few
change the public API. Read the table, then the sections that apply to you.

## TL;DR — what you must actually do

| # | Change | Action required |
| --- | --- | --- |
| 1 | Success callbacks are confirmed with Hubtel's Transaction Status API before they are acted on | **Make sure your server's public IP is whitelisted by Hubtel for the status API.** Until it is, success callbacks are answered 500 and payments stay pending. Opt out with `DirectReceiveMoneyOptions.CallbackVerification = None` only if you verify payments yourself. |
| 2 | The pending-transactions worker now reports what it finds | **Implement and register `IPendingTransactionResolvedHandler`.** Without one, payments whose callback was lost are still resolved silently. |
| 3 | `MapHubtelDirectReceiveMoney()` no longer maps the status endpoint | If you used `GET /hubtel/direct-receive-money/status`, call `MapHubtelTransactionStatus().RequireAuthorization(...)`. |
| 4 | Callback handlers run once per callback, inside callback processing | Handlers must be idempotent and should not swallow failures: throw to have Hubtel redeliver. |
| 5 | `AddHubtelPostgreSqlStorage` also registers a durable callback audit store | A `callback_audit` table is created in the configured schema (when `AutoCreateSchema` is on). Create it yourself otherwise — DDL below. |
| 6 | The debit request is never retried automatically | None. `HubtelOptions.Resilience` now really controls retries of the status call. |
| 7 | Every initiated payment is recorded before it is sent | None, but note the new `ref:<clientReference>` entries in the pending store. |
| 8 | Packages target `net9.0` and `net10.0` | None. |

## 1. Callback verification

Hubtel does not sign callbacks. Anyone who can reach the endpoint and knows a transaction id — including
the customer who is paying — could post a "success" for it. A callback that claims success is now checked:
the SDK asks Hubtel for the transaction's status and accepts the callback only when Hubtel reports it
`Paid` for the same transaction and client reference.

- Confirmed → processed as before.
- Not confirmed (Hubtel disagrees, or cannot be reached) → nothing happens: handlers are not invoked, the
  payment stays pending, the response is `500` with `Hubtel.Callback.NotConfirmed`, and Hubtel retries.
  If the worker is registered it will resolve the payment independently.
- Failure callbacks are not checked.

Replace the check by registering your own `IReceiveMoneyCallbackVerifier` before `AddHubtelPayments()`.

`CallbackValidationOptions` (shared secret / IP allow list) is still available and still worth enabling. Two
fixes there: an IPv4 caller reported as `::ffff:a.b.c.d` now matches IPv4 ranges, and enabling validation
without configuring a secret or a range now rejects every callback instead of letting every callback
through. Because Hubtel cannot send custom headers, the secret can now also be read from a query-string
parameter (`SecretQueryParameterName`) that you include in the callback URL.

## 2. The worker tells you what it found

```csharp
services.AddScoped<IPendingTransactionResolvedHandler, MyResolvedHandler>();
services.AddHubtelPaymentsWorker();
```

`OnResolvedAsync` receives the client reference, Hubtel's transaction id when known, and an outcome:

| Outcome | Meaning |
| --- | --- |
| `Paid` | Hubtel reports the payment as paid. |
| `Unpaid` | Hubtel reports it unpaid and it is older than `UnpaidGracePeriod` (default 15 minutes). |
| `Refunded` | Hubtel reports it refunded. |
| `Expired` | No final answer within `MaxPendingAge` (default 24 hours). **Unknown, not failed** — reconcile manually. |

Delivery is at least once: if the handler throws, the entry stays and the handler runs again on a later
poll. The same payment can be reported by both the callback and the worker, so make the handler idempotent.

When more transactions are due than `BatchSize`, consecutive polls now take consecutive slices, so entries
that cannot be resolved no longer block the ones behind them.

## 4. Callback handlers

`IReceiveMoneyCallbackHandler.OnCompletedAsync` used to run after the callback had already been recorded
as processed, and ran again for every duplicate delivery. It now runs before the callback is recorded:

- it runs once for a callback that is processed successfully; duplicates are acknowledged with `200` and
  do not invoke it;
- if it throws, the callback is not recorded, the response is `500`, and Hubtel's redelivery invokes it
  again.

A callback with a non-final result no longer hides a later, final callback for the same transaction.

## 5. Durable idempotency

`AddHubtelPostgreSqlStorage(...)` now also replaces `ICallbackAuditStore`. If `AutoCreateSchema` is off,
create the table yourself (schema and table names follow `PostgreSqlStorageOptions`):

```sql
CREATE TABLE IF NOT EXISTS "hubtel"."callback_audit" (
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
```

Custom `ICallbackAuditStore` implementations: see the contract on the interface. A saved result ends
processing only when it is final, and a claim that is never released must expire.

## 6 & 7. Initiating a payment

- The POST that debits the customer is sent exactly once. Previously the HTTP pipeline could send it up to
  four times on a 5xx, 408, 429, timeout or connection failure.
- Before the request is sent, the payment is written to `IPendingTransactionsStore` under the key
  `ref:<clientReference>` (`PendingTransactionKeys`). When Hubtel accepts, that entry is replaced by one
  keyed by Hubtel's transaction id; when Hubtel rejects, it is removed; when the outcome is unknown it
  stays and the worker resolves it by client reference.
- If that first write fails, nothing is sent and `InitiateAsync` returns a definitive failure.
- A failure after the request was sent now always carries `isFinal=false` metadata, including
  `DirectReceiveMoney.UnhandledException`.

Custom `IPendingTransactionsStore` implementations must accept keys of up to 40 characters beginning with
`ref:`.

## Removed API

`DirectReceiveMoneyOptions.DefaultCallbackAddress` (never read), `IHubtelReceiveMoneyClient` (unused, wrong
route) and three empty placeholder types. `ReceiveMoneyCallbackProcessor`'s constructor takes an
`IReceiveMoneyCallbackVerifier`.

## Still not addressed

- The worker does not coordinate between instances: with several replicas each polls every pending entry.
  Outcomes are still delivered correctly (handlers are idempotent by contract), but status calls are
  duplicated.
- `IPendingTransactionsStore.GetAllAsync` loads every pending entry on each poll.
- `callback_audit` rows are kept indefinitely (one row per transaction).
- The callback URL must still be supplied on every request.
