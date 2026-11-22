# trading/order-engine

Go limit-order book and trigger loop.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## The order book (E7.1)
`internal/book` is the in-memory book of open limit orders: a buy side and a sell side per symbol on `google/btree`, keyed by (limit price, insertion counter) so equal prices never collide. `Insert` (idempotent: the same order again is a no-op, the same ID with other fields is `ErrConflict`) and `Remove` (an unknown ID is harmless, so a redelivered "filled" event is fine) are O(log n); `Crossed(symbol, price)` is read-only, inclusive (a buy is crossed when `price <= limit`, a sell when `price >= limit`, the ledger's rule) and O(log n + k); the result is crossed buys (highest limit first), then crossed sells (lowest first), ties oldest first. A re-insert after `Remove` goes to the back of its price level. The book is not safe for concurrent use: the trigger loop (E7.2) owns it.

```bash
make test    # go test -race ./...: examples, a random comparison with a naive scan (300 seeds x 400 steps) and a fuzz target
make lint
make bench   # insert, remove, crossed ~10 and crossed none at 1,000 and 100,000 orders
go test -run '^$' -fuzz FuzzAgainstTheNaiveModel -fuzztime 30s ./internal/book/
```

