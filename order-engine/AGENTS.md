# trading/order-engine/: limit-order triggering

A Go service that keeps an in-memory book of open limit orders per symbol, consumes `ticks`, finds the orders each tick crosses, and asks the ledger to fill them through an idempotent internal endpoint. It rebuilds the book on start. Epic E7, Layer 4, the last part of Core. The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [Go conventions](../../docs/agent/conventions/go.md) apply. **Fills (E7.3 to E7.5) are the critical area "order engine fills"** ([critical.md](../../docs/agent/critical.md)). The book (E7.1) and the trigger loop (E7.2) are not critical.

## Goal
Every open limit order is filled exactly once when the price crosses it. Duplicate ticks, restarts and cancel-versus-fill races are all survived.

## Strategy
- **A data structure first, isolated (E7.1, startable today; spec: [docs/wp/E7.1.md](../../docs/wp/E7.1.md)).** Price-sorted buy and sell sides per symbol on google/btree. Crossed(P) is read-only and inclusive; orders leave only through an explicit Remove when the ledger confirms. Property tests compare it with a naive scan.
- **Idempotency carries the correctness (E7.3).** The fill key is derived from the order id. The ledger's E6.10 is the source of truth, and "already filled" counts as success. Retries with backoff plus a circuit breaker.
- **Ignore stale ticks (E7.2):** a tick with `seq` at or below the last seen value for its symbol is dropped.
- **Rebuild = snapshot + events (E7.4):** load open orders from E6.11, then apply `order-events`, so no order is missing and none is phantom.
- **Fallback (E7.F, in the ledger)** if this epic slips: the app stays correct, only slower to trigger.

## Planned layout
`cmd/order-engine`, then `internal/{book, trigger, fill, rebuild, platform}`.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E7.1 ★ | Order book structure | none |
| E7.2 | Tick consumer and trigger loop | E7.1, E0.3 |
| E7.3 | Fill client | E7.2, E6.10 |
| E7.4 ★ | Book rebuild | E7.1, E6.11, E6.6 |
| E7.5 ★ | Race and restart test | E7.3, E7.4, E6.9 |

Details: [build roadmap, E7](../../docs/roadmap/build-roadmap.md#e7-order-engine).

## Folder rules
- The engine never decides the fill price or the cash. The ledger does (E6.10). The engine only triggers.
- Prices are `int64` in the contract scale.
- The book is touched by one goroutine per symbol, or behind one clearly owned lock. The race detector must pass.

## Gate
`make test`: `go test -race ./...`. A stub today.

## Pitfalls
- Treating an "already filled" response as an error causes infinite retries.
- During a rebuild, events that arrive while the snapshot is loading must not be lost or applied twice.
- Equal prices: the crossing rule (≤ for buys, ≥ for sells) must match E6.10 exactly.
