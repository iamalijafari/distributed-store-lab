# Local resilience validation — macOS

**Date:** 28 December 2026 (Tehran time)  
**Application revision:** `ff36af345b59dad15031acd7bb6b8aba29ed4d33` (merged PR #1)  
**Environment:** MacBook Air, Docker Compose, ASP.NET Core/.NET 10, PostgreSQL 17 and RabbitMQ 4.1. All accounts, products and payments were synthetic. Only this project's containers were interrupted. No database volumes were removed.

The full [PR CI](https://github.com/iamalijafari/distributed-store-lab/actions/runs/52179409589) and [main CI](https://github.com/iamalijafari/distributed-store-lab/actions/runs/52180165337) also passed. The checks below are separate, hands-on local validation of the merged build, not a production benchmark.

## Observations

| Scenario | Action | Actual result | Verdict |
| --- | --- | --- | --- |
| Concurrent reservation | Submitted two independent, simultaneous 5-unit orders for Paper folio using Customer and Guest, with 5 units available | Both POSTs returned HTTP 202 and entered Reserving. One reached Paid; the other reached Rejected with `insufficient_stock`. Final stock: 0. | PASS |
| Broker outage and recovery | Stopped RabbitMQ, submitted a 2-unit Graphite set order, then started the broker | HTTP 202; order remained Reserving, stock stayed 8, and one outbox row for that order was observed. After recovery the same order reached Paid; stock 8 → 6. | PASS |
| HTTP idempotency | Replayed the same 2-unit order during the broker outage with the same idempotency key, then changed its requested quantity | Identical replay returned HTTP 202 and the original order ID. Changed payload returned HTTP 409. Stock was reduced once after recovery. | PASS |
| Saga compensation | Submitted a 1-unit Field notebook order with a declined mock payment | Final state PaymentFailed, reservation state Released, stock 3 → 3. | PASS |
| Ambiguous payment reconciliation | Submitted a 1-unit Canvas pouch order with mock payment outcome `ambiguous` | Reconciliation reached Paid; stock 4 → 3. | PASS |
| Inventory outage / circuit breaker | Paused the Inventory container and sent two sequential catalog GET requests; submitted another order during the outage, then unpaused Inventory | Both catalog requests returned HTTP 503; first measured ~1.01 s, subsequent ~0.003 s. Order entered Reserving, then reached Paid; Field notebook stock 3 → 2. | PASS |
| PostgreSQL outage / recovery | Paused the demo PostgreSQL container; attempted a 1-unit Graphite set order, unpaused the database, and retried with the same idempotency key | The initial client request timed out (no success response); after recovery the same-key request returned HTTP 202 and reached Paid. Stock 6 → 5. | PASS |

The Admin flow was also exercised in Chrome: created Canvas pouch at $14.00, stock 4; the API returned a successful save and the new card appeared. The Customer login exposed checkout rather than inventory administration. After the concurrent reservation test, Paper folio showed **Sold out**.

## How to reproduce

Start the stack from the repository root:

```bash
docker compose up --build -d
```

Open `http://127.0.0.1:5080` and use the demo credentials on the sign-in page. For controlled outages, the following commands target this project's services only (run from the repository root):

```bash
docker compose stop broker
# Submit a mock order; inspect its status before restarting.
docker compose start broker

docker compose pause inventory
# Observe the catalog response and submit an independent mock order.
docker compose unpause inventory

docker compose pause postgres
# Attempt a mock order with a known idempotency key.
docker compose unpause postgres

docker compose ps
```

Use separate idempotency keys for independent requests, and reuse the exact same key and payload when checking replay. Use available stock sufficient for the chosen test. The complete automated checkout suite in [tests/checkout.py](../tests/checkout.py) is designed for a fresh disposable stack; running it against the already modified demo catalog is not equivalent to this targeted local run.

## Scope and limitations

- At the end, all seven containers were running; PostgreSQL and RabbitMQ reported healthy and the catalog API responded successfully.
- The observed response times are single local observations, not latency benchmarks or production SLAs.
- The full CI suite additionally verifies actual broker redelivery after commit and before ACK, durable compensation beyond the local retry window, authentication/authorization, and Chromium checkout. These specific fault-injection checks were not independently repeated in the local walkthrough.
- PostgreSQL outage produced a client timeout, not a structured 503; improved error mapping is a possible future enhancement. The successful retry does not prove exactly-once transport.
- This is a local educational demo with at-least-once delivery and idempotent business effects. It is not a production reliability or security certification.
