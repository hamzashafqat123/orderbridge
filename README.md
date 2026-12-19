# OrderBridge

A resilient integration service that syncs eCommerce orders into an ERP as sales orders.

[![CI](https://github.com/hamzashafqat123/orderbridge/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/orderbridge/actions/workflows/ci.yml)

![OrderBridge demo page](docs/screenshot.png)
[![License: MIT](https://img.shields.io/badge/License-MIT-0e4f4a.svg)](LICENSE)

Author: Hamza Shafqat · https://hamza-shafqat.pages.dev

## What it does

- Receives Shopify-style `orders/create` webhooks, checks the HMAC-SHA256 signature and stores each order exactly once.
- Turns every order into an SAP-style sales order (sales area, sold-to party, customer PO, items with material, quantity, unit, price, plant) using mapping tables from config.
- Posts the sales order to the ERP, retrying on failure, and records every attempt in a sync log with status, duration, error and ERP document number.
- Moves orders that cannot be synced to a dead-letter table, where an operator can inspect them and replay them.
- Ships with a built-in mock ERP and a live dashboard, so you can turn up the failure rate and watch retries, the circuit breaker and dead letters happen.

## Why it's interesting

- **Transactional outbox.** The order and its outbox message are saved in one database transaction. A background dispatcher publishes due outbox rows to the queue. An order can never be stored without a sync job, and a sync job can never exist for an order that was not stored.
- **Two layers of retry, each for a different kind of failure.** Polly (via `Microsoft.Extensions.Http.Resilience`) handles short blips inside one call: exponential backoff with jitter, per-attempt and total timeouts, and a circuit breaker. Longer outages are handled at the message level: a failed attempt writes a new outbox row that becomes due after a backoff delay, so retries survive restarts. After N failures the order is dead-lettered.
- **Not every error is worth retrying.** An unmapped SKU or unknown country is a data problem, and a 4xx from the ERP means "no". Both go straight to the dead-letter table with the reason, without burning retries. A replay after fixing the mapping syncs the order.
- **Idempotent at every step.** Webhooks are de-duplicated by order id and webhook id, backed by unique indexes that catch races. Consumers skip messages that were already processed, so at-least-once delivery is safe. In-flight messages lost with the in-memory queue are re-dispatched on startup.
- **Built from ERP experience.** Field names follow the S/4HANA sales order API (`SalesOrganization`, `SoldToParty`, `PurchaseOrderByCustomer`, `to_Item`). Items are numbered 10, 20, 30. The PO number is cut to SAP's 35 characters. Unknown B2C customers post to a per-country one-time customer account. One correlation id follows each order from webhook to ERP call to logs.

## Architecture

```mermaid
flowchart LR
    Shop[Shop webhook] -->|POST /webhooks/orders<br/>HMAC verified| Api[ASP.NET Core API]
    Api -->|1 transaction| DB[(Orders + Outbox<br/>SQLite / PostgreSQL)]
    Dispatcher[Outbox dispatcher] -->|poll due rows| DB
    Dispatcher -->|publish| Queue[[IMessageQueue<br/>in-memory Channel]]
    Queue --> Worker[Sync worker]
    Worker -->|map SKU / country| Mapper[SalesOrderMapper]
    Worker -->|IErpClient<br/>retry, timeout, breaker| ERP[ERP / mock ERP]
    Worker -->|sync log, status,<br/>retry row or dead letter| DB
    Dashboard[Dashboard + REST API] --> DB
```

The **API** only verifies, validates and stores. Everything slow or fallible happens in two hosted `BackgroundService`s: the **outbox dispatcher** moves due outbox rows onto the queue, and the **sync worker** (a small pool of consumers) maps the order, calls the ERP through the `IErpClient` port, and records the outcome. `OrderBridge.Core` holds the domain, mapping rules, signature check and ports, with no framework dependencies. `OrderBridge.Infrastructure` implements them with EF Core, a `Channel`-based queue and a typed `HttpClient`. The mock ERP lives in the API project and is called over real HTTP, so the resilience pipeline is exercised for real.

Order status moves through `Received → Queued → Synced`, or `Queued → Retrying → Queued …`, or ends in `DeadLettered` until it is replayed.

## Tech stack

- .NET 8, ASP.NET Core minimal APIs, hosted `BackgroundService` workers
- EF Core 8 with SQLite (default) or PostgreSQL (Npgsql), chosen by config
- Microsoft.Extensions.Http.Resilience (Polly v8): retry, timeout, circuit breaker
- System.Threading.Channels for the default queue
- Swashbuckle (OpenAPI / Swagger UI), RFC 7807 problem details, health checks
- xUnit, WebApplicationFactory, in-memory SQLite for tests
- Docker, docker compose, GitHub Actions

## API overview

| Method | Path | Purpose |
|---|---|---|
| POST | `/webhooks/orders` | Receive a signed order webhook (`X-Shop-Hmac-Sha256`, optional `X-Shop-Webhook-Id`). 202 when new, 200 when duplicate, 401 for a bad signature |
| GET | `/api/orders?status=&page=&pageSize=` | List orders with sync status |
| GET | `/api/orders/{id}` | Order detail: mapped sales order, original payload, attempt history |
| GET | `/api/dead-letters?includeReplayed=` | Orders that gave up syncing, with reason and last error |
| POST | `/api/dead-letters/{id}/replay` | Re-queue a dead-lettered order with a fresh retry budget |
| GET | `/api/metrics` | Counts by status, synced / pending / failed, attempt success rate, average ERP latency |
| GET / PUT | `/api/config/mock-erp` | Read or change the mock ERP failure rate and latency |
| POST | `/mock-erp/sales-orders` | The mock ERP: OData-style response with a 10-digit document number |
| POST | `/api/demo/simulate?count=20` | Demo only: create random orders through the same ingestion path |
| GET | `/health` | Health check, including the database |

Swagger UI: http://localhost:8202/swagger

## Run locally

Requires the .NET 8 SDK. From the project folder in PowerShell:

```powershell
dotnet run --project src\OrderBridge.Api
```

Open http://localhost:8202 for the dashboard and http://localhost:8202/swagger for the API docs.

In Development the app uses a local SQLite file, a dev-only webhook secret, and seeds 14 historical orders on first start (two of them dead-lettered, so there is something to replay). To seed in another environment, pass `--Demo:Seed=true`.

Send a properly signed webhook from a second terminal:

```powershell
.\scripts\send-webhook.ps1                          # posts samples\order.json, signed with the dev secret
.\scripts\send-webhook.ps1 -Secret wrong            # returns 401
```

Things to try on the dashboard: click **Simulate 20 orders**, then drag the **ERP failure rate** to 70% or more and simulate again. Click any row to see its attempt history and the mapped sales order. Use **Replay** on a dead letter after setting the failure rate back down.

Configuration lives in `src/OrderBridge.Api/appsettings.json`: `Mapping` (SKU to material, country to sales org, plant and one-time customer), `Sync` (max attempts, backoff), `Erp` (base URL, timeouts, retry and breaker settings) and `MockErp`. Any value can be overridden with environment variables, for example `Sync__MaxAttempts=6`.

## Run tests

```powershell
dotnet test
```

56 tests, all offline. They cover HMAC verification (including an RFC 4231 test vector), mapping rules (missing SKU or country is a validation error that is not retried), backoff, idempotent ingestion, the retry to dead-letter flow and replay with a fake ERP client, the outbox dispatcher and crash recovery, the real Polly pipeline against a stub HTTP handler (retries, no retry on 4xx, circuit breaker opening), and end-to-end API tests that boot the whole app with `WebApplicationFactory`.

## Run with Docker

```powershell
Copy-Item .env.example .env    # then set SHOP_WEBHOOK_SECRET and the Postgres password
docker compose up --build
```

This starts PostgreSQL 16 and the app on http://localhost:8202, with `Database__Provider=Postgres`.

## Project structure

```
orderbridge/
├─ src/
│  ├─ OrderBridge.Api/              Minimal API endpoints, correlation-id middleware, mock ERP, wwwroot dashboard
│  ├─ OrderBridge.Core/             Entities, Shopify DTOs + validation, SalesOrderMapper, HMAC, ports, backoff
│  └─ OrderBridge.Infrastructure/   EF Core DbContext, ingestion, sync processor, dead letters,
│                                   outbox dispatcher + worker, Channel queue, HttpErpClient + Polly, demo seeder
├─ tests/OrderBridge.Tests/         Unit/, Infrastructure/, Integration/
├─ scripts/send-webhook.ps1         Signs and sends samples/order.json
├─ samples/order.json
├─ Dockerfile, docker-compose.yml, .env.example
└─ .github/workflows/ci.yml         restore, dotnet format check, build, test, docker build
```

## What I'd add next

- EF Core migrations instead of `EnsureCreated`, so the schema can evolve in production.
- A RabbitMQ (or Azure Service Bus) `IMessageQueue` implementation behind the existing interface.
- A real SAP adapter: OData `API_SALES_ORDER_SRV` with CSRF token handling, or an IDoc / BAPI route, plus pricing conditions instead of a net price on the item.
- Order updates and cancellations (`orders/updated`, `orders/cancelled`) mapped to sales order changes and rejection reasons.
- Authentication for the operator endpoints and OpenTelemetry traces and metrics.

## License

MIT, see [LICENSE](LICENSE).
