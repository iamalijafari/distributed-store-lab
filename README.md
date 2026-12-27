# Distributed Store Lab

[![Store CI](https://github.com/iamalijafari/distributed-store-lab/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/iamalijafari/distributed-store-lab/actions/workflows/ci.yml) [![MIT License](https://img.shields.io/badge/license-MIT-2d6a4f)](LICENSE) ![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white) ![PostgreSQL 17](https://img.shields.io/badge/PostgreSQL-17-4169E1?logo=postgresql&logoColor=white) ![RabbitMQ](https://img.shields.io/badge/RabbitMQ-4.1-FF6600?logo=rabbitmq&logoColor=white) ![Docker Compose](https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white)

Field Supply is an educational ASP.NET Core storefront with one checkout flow,
three seeded products, and simulated payments.

```sh
docker compose up --build
```

Open http://127.0.0.1:5080. The sign-in page lists demo credentials.
Use `customer / customer-demo` to check out and view the mock wallet, or
`admin / admin-demo` to manage product details and add stock. A second
customer (`guest / guest-demo`) supports ownership checks. Identity seeds
password hashes and issues signed JWTs that expire in 15 minutes. Compose
credentials and the signing key are intentionally public demo values.
The storefront binds to loopback and uses synthetic data.

`docker compose down` stops the demo and keeps data. To reset the demo, stop
it and remove its volumes with `docker compose down -v`.

## Screenshots

Actual local Chrome screenshots of the running demo after the macOS validation. The catalog includes a sold-out item after the concurrent reservation test.

| Customer checkout | Admin inventory |
| --- | --- |
| <img src="docs/assets/customer-checkout.png" alt="Customer checkout with mock payment and sold-out inventory" width="420"> | <img src="docs/assets/admin-inventory.png" alt="Administrator product and inventory management" width="420"> |

## Checkout and service boundaries

Orders accepts an idempotency key scoped to the signed-in customer, writes the
order and reserve command in one transaction, and returns HTTP 202 with a
status URL. A repeated key with identical input returns the original order.
Changed input under the same key returns 409. Inventory decides stock
asynchronously, with `insufficient_stock` or `unknown_product` on a rejected order.

Five service processes share an ASP.NET Core host image and each uses its own
logical PostgreSQL database on the Compose server. The local demo uses one
database credential. The project dependencies point inward:

```text
Host (API, auth, storefront, composition)
  ├──> Application (checkout and catalog use cases, persistence ports)
  └──> Infrastructure (Dapper/PostgreSQL, RabbitMQ)
          └──> Application ──> Domain (pure checkout transitions)
```

Host translates HTTP requests into use-case calls and maps the results to HTTP.
Application defines the checkout and data ports. Infrastructure implements the
ports and holds the inbox and outbox transactions. Domain has no project
dependencies. This parallels the AUA sample's separation of domain, services,
data, and Web API, with original code and a deliberately small set of ports.
Dapper queries and explicit transactional SQL keep the concurrency rules visible.
The layer separation and CQRS ideas draw on the
[AUA CQRS sample](https://github.com/AUAFramework/AUAFramework.Net8_CQRS).
All code here is original and uses standard .NET libraries, without AUA or ATS.

- Inventory uses a conditional stock update and a nonnegative database constraint.
  Reservation IDs prevent repeating a claim or compensation with a new message ID.
- Consumers commit inbox, business state and outgoing messages together, then
  acknowledge manually. Publisher confirms precede outbox deletion.
  The delivery guarantee is at least once.
- The worker pulls one delivery at a time. Transient PostgreSQL errors get three
  retries with exponential delay and jitter. Exhausted or permanent input failures
  are routed to the service's dead-letter queue. Quorum queues bound crash redelivery.
- A definitive wallet decline releases the reservation before Orders marks payment
  failed. If a payment outcome is ambiguous, a persisted schedule asks Wallet for
  its original outcome, holding stock until the answer is known.
- Orders makes bounded HTTP calls for synchronous catalog, login, wallet and notice
  reads or operations. Per dependency there are four concurrent slots, a one-second
  timeout, and three seconds of circuit cooldown. Checkout writes and order status
  do not wait on these calls. The demo is single-replica per role.

## Test

See the [local macOS resilience validation report](docs/local-resilience-validation.md) for observed outage, replay, concurrency and recovery results on the merged build.

With the .NET 10 SDK, run `dotnet build src/Host` and
`dotnet run --project tests/DomainChecks`. The CI workflow also runs a
fresh Compose stack and executes `python3 tests/checkout.py` for real PostgreSQL
and RabbitMQ checks, then `python3 tests/ui.py` with Playwright Chromium.
The HTTP test stops/recreates the broker and pauses Inventory. Run against
a fresh disposable stack, then clean up its volumes.

### Release recovery and the redelivery check

Orders persists a retry deadline while releasing stock. A slow or unavailable
Inventory database can exhaust the consumer's short retry window and send that
delivery to `inventory.dead`. Orders sends a fresh release message on its
durable schedule, every 15 seconds after the initial deadline. Inventory
credits stock only on the Held → Released transition and can return the
already-committed result on a new request. The dead-letter entry retains the
order ID and original command for diagnosis. Inspect the cause before replaying
a dead-letter message. A permanently unavailable dependency requires operator
recovery.

CI sets `STORE_TEST_REDELIVERY=true` on the disposable stack. Inventory
interrupts its channel once after a reservation commits and before it ACKs.
The smoke test checks that RabbitMQ marks the same message redelivered and
that the database contains one inbox claim, reservation and charge. The flag
defaults to false outside this suite.

## License

This original educational project is released under the [MIT License](LICENSE). Third-party libraries retain their own licenses. It is not affiliated with or a distribution of AUA or ATS. The demo credentials and shared JWT key are for loopback-only synthetic testing; do not use them in a public deployment.
