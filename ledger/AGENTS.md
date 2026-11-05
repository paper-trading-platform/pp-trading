# trading/ledger/: accounts, orders, fills, portfolio

A .NET service that owns the money: accounts with 100,000 virtual USD, market and limit orders, fills, ledger entries, positions, the outbox to `order-events`, internal endpoints for the order engine, and the portfolio read side. Epics E6 (Layers 3 and 4), E8 (Layer 3), E16.1 (Extended), and E7.F (fallback). The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [.NET conventions](../../docs/agent/conventions/dotnet.md) (vertical slices) apply. **The whole folder is the critical area "money path"** ([critical.md](../../docs/agent/critical.md)).

## Goal
Money is always right: no negative cash, no double fill, no selling shares you don't own, no lost order event, under concurrency and retries.

## Strategy
- **Money types first (E6.3, startable today; spec: [docs/wp/E6.3.md](../../docs/wp/E6.3.md)).** Price, Quantity, Money and BasisPoints, with scales and rounding from [ADR-010](../../docs/agent/decisions/ADR-010-money-representation.md): price and quantity at 8 decimals, cash in micro-USD, always rounding against the trader. They live in the service's `Domain/Money` folder, with property tests. No float anywhere.
- **One transaction per command (E6.5).** Check the idempotency key, lock the account row, validate, take the price (Redis latest plus slippage), then write the order, fill, ledger entries, position and outbox row, all or nothing.
- **Idempotency is a table, not a cache (E6.4).** The key is stored in the same transaction. An in-flight duplicate gets 409, a completed one replays the stored response, and a different body with the same key is rejected.
- **Conditional state transitions (E6.9, E6.10).** `UPDATE … WHERE status='open'` plus unique fills, so a cancel racing a fill has exactly one winner and a repeated fill call changes nothing.
- **Outbox relay (E6.6).** Publishes in order, survives a crash, and accepts duplicates.
- **The guard decision (E6.12)** (row lock, isolation level or version column) is made with the overspend suite as evidence, and recorded as an ADR.
- **Vertical slices:** Features/Accounts/EnsureAccount, Features/Orders/{PlaceMarketOrder, PlaceLimitOrder, CancelOrder, GetOrder, ListOrders}, Features/Internal/{FillOrder, OpenOrdersSnapshot}, Features/Portfolio/{GetSummary, GetPositions, GetRealizedPnl, GetHistory}. Outbox relay and Redis price access live in Infrastructure.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E6.1 ★ | Ledger schema | E0.4 |
| E6.2 | Lazy account creation | E6.1, E1.4 |
| E6.3 ★ | Money primitives | none |
| E6.4 ★ | Idempotency-Key handling | E6.1 |
| E6.5 ★ | Market order flow (L) | E6.1, E6.3, E6.4, E3.4 |
| E6.6 | Outbox relay | E6.1, E0.3 |
| E6.7 | Order queries (ownership checked) | E6.5 |
| E6.8 | Create limit order | E6.5 |
| E6.9 ★ | Cancel | E6.8 |
| E6.10 ★ | Internal fill endpoint | E6.8 |
| E6.11 | Open-orders snapshot | E6.8 |
| E6.12 ★ | Overspend test suite | E6.5 |
| E8.1 | Account summary | E6.5 |
| E8.2 ★ | Positions and unrealized P&L | E6.5, E3.4 |
| E8.3 ★ | Realized P&L (average cost) | E8.2 |
| E8.4 | Order and fill history | E6.5 |
| E7.F | Naive limit trigger (only if E7 slips) | E6.10 |
| E16.1 ★ | Nightly reconciliation (Extended) | E6.5 |

Details: [build roadmap, E6](../../docs/roadmap/build-roadmap.md#e6-ledger-and-orders) and [E8](../../docs/roadmap/build-roadmap.md#e8-portfolio).

## Folder rules
- Money columns are `bigint` or `numeric`; in C#, only the E6.3 types. Never `double` or `float`. `decimal` appears only inside the money types.
- Every endpoint checks ownership (the account from the token). Internal endpoints are never routed by the gateway.
- Every money-moving test runs against real Postgres with real parallel requests. No in-memory EF provider.
- The E8 slices are read-only and start after the E6 schema is frozen.
- Latest prices are read from tick-writer's published Redis keys only, in the format `contracts/` defines ([ADR-008](../../docs/agent/decisions/ADR-008-published-read-models.md)).
- **Open question (decide in E6.10's spec):** how the internal endpoints authenticate the order engine. Not being routed by the gateway is not enough, because any container on the compose network can reach them. Options: a separate internal port, plus a shared internal token from the environment, or a service JWT.

## Gate
`make test`: `dotnet test` (Testcontainers Postgres and Redis). A stub today.

## Pitfalls
- Reading the balance, then updating it outside a lock or condition: classic overspend.
- Storing the idempotency key after the commit (or in Redis only): a crash leaves an order without its key.
- Publishing to Kafka inside the transaction instead of through the outbox.
- Partial sells with average cost: realized P&L uses the average at the time of the sell; the average does not change on sells.
- Fill price rules: a buy fills at the lower of limit and tick price, and a sell at the higher.
