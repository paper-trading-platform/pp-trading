# trading/ledger

.NET money service: accounts, orders, fills, portfolio.

Scope, strategy, work packages and the gate are in [AGENTS.md](AGENTS.md). Project-wide rules: [constitution](../../docs/CONSTITUTION.md).

## Database (E6.1)
EF Core migrations in `src/Ledger.Api/Infrastructure/Persistence/Migrations`. Apply them with `LEDGER_DB_CONNECTION="Host=...;Database=...;Username=...;Password=..." dotnet run --project src/Ledger.Api -- migrate` (running it again changes nothing). Tables: `accounts`, `orders`, `fills`, `ledger_entries` (append-only), `positions`, `outbox`, `idempotency_keys`. Money columns are `bigint` in the ADR-010 scales. The constraints that guard the money path (no negative cash, reservation within cash, one fill per order, no oversell, one idempotency key per account) live in the database, and `make test` proves each against a real PostgreSQL started by Testcontainers (Docker must be running). To add a migration: `dotnet ef migrations add <Name> --project src/Ledger.Api --output-dir Infrastructure/Persistence/Migrations`.

## The account (E6.2)
`GET /account` (contract: `contracts/openapi/ledger.yaml`, `getAccount`; through the gateway `/api/ledger/account`). The first authenticated call creates the caller's account with **100,000.000000 USD** (`cash_micro = 100000000000`) and its one `initial_deposit` ledger entry, in **one statement**: `INSERT ... ON CONFLICT (id) DO NOTHING` on the account's primary key, and the deposit is inserted only from the row that insert created. So an account never exists without its entry, a second call adds nothing, and parallel first calls leave exactly one account and one entry (30 parallel calls are tested). The account id is the token's user id (ADR-012); nothing in the request can name another. `positionsValue` is the positions' cost basis for now (no price is read; E8 refines it), `equity` = cash + reserved cash + positions value, all strings with 6 decimals from integers.

- **Who is calling:** the ledger checks the token itself (the gateway forwards `Authorization` unchanged and checks too). RS256 only, issuer `pptrade-auth`, audience `pptrade`, `exp` required, 30 s skew, `sub` a non-empty GUID, the key chosen only by `kid` from auth's published key set (`AUTH_JWKS_URL`, default `http://auth:8080/.well-known/jwks.json`; `AUTH_JWKS_CACHE_SECONDS` 300, `AUTH_JWKS_MIN_REFRESH_SECONDS` 30). Keys are cached and looked at again for an unknown `kid` at most every 30 s; keys older than two cache lifetimes stop counting (fail closed: a 401, never a 500). Any wrong token is one plain 401 that does not say why, and **creates no account**. Nothing about a token, key, user or address is logged.
- **Settings:** `LEDGER_DB_CONNECTION` (required; the service refuses to start without it and never prints its value).
- **Not built yet:** the Dockerfile and the compose service and route (a `deploy` WP), permissions such as `orders:write` (E6.5), orders.
- **Tests:** `make test` needs Docker (Testcontainers Postgres). On a machine without .NET 10 run `dotnet test` in the `mcr.microsoft.com/dotnet/sdk:10.0` image with `--network host`, the Docker socket mounted and `TESTCONTAINERS_RYUK_DISABLED=true`.
