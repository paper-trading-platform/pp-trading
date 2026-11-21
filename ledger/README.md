# trading/ledger

.NET money service: accounts, orders, fills, portfolio.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Database (E6.1)
EF Core migrations in `src/Ledger.Api/Infrastructure/Persistence/Migrations`. Apply them with `LEDGER_DB_CONNECTION="Host=...;Database=...;Username=...;Password=..." dotnet run --project src/Ledger.Api -- migrate` (running it again changes nothing). Tables: `accounts`, `orders`, `fills`, `ledger_entries` (append-only), `positions`, `outbox`, `idempotency_keys`. Money columns are `bigint` in the ADR-010 scales. The constraints that guard the money path (no negative cash, reservation within cash, one fill per order, no oversell, one idempotency key per account) live in the database, and `make test` proves each against a real PostgreSQL started by Testcontainers (Docker must be running). To add a migration: `dotnet ef migrations add <Name> --project src/Ledger.Api --output-dir Infrastructure/Persistence/Migrations`.
