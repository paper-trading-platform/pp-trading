# trading/leaderboard/: rankings (Extended)

A .NET service that values every account at one shared price snapshot, ranks returns per period (weekly, monthly, all-time), and serves the top 50 plus the caller's rank. Epic E10. **Extended scope:** only after Layer 5 is demoable. The root [AGENTS.md](../../AGENTS.md), the [constitution](../../docs/CONSTITUTION.md) and the [.NET conventions](../../docs/agent/conventions/dotnet.md) (vertical slices) apply.

## Goal
Fair rankings: everyone is valued at the same instant of the simulated market clock, and only accounts that traded in the period are ranked.

## Strategy
- **Score = (end equity − start equity) / start equity,** computed with exact arithmetic and tested on hand-made accounts (E10.3).
- **The snapshot job (E10.4)** runs every 5 minutes and at period close, on the simulated market clock (E10.1). It writes a Redis sorted set for serving and Postgres history for the record.
- **Data via contracts only.** Account equity comes from the ledger's API or events, never from the ledger's database (ADR-003, database per service).
- **Vertical slices:** Features/Snapshots/TakeSnapshot (a hosted job), Features/Rankings/GetLeaderboard.

## Work packages
| WP | Title | Needs |
|---|---|---|
| E10.3 ★ | Equity at one snapshot | E8.1, E10.1 |
| E10.4 | Snapshot job and ranking | E10.3 |
| E10.5 | Leaderboard endpoint (display names only) | E10.4, E10.2 |

E10.1 lives in `market-data/ingestion/` and E10.2 in `identity-edge/auth/`. Details: [build roadmap, E10](../../docs/roadmap/build-roadmap.md#e10-leaderboard).

## Folder rules
- Show display names only, never emails.
- The return ratio is never a float. Use a fixed-scale ratio (for example basis points) in storage and on the wire.
- **Open gap (found by the setup review):** no ledger WP provides the equity of *all* accounts at one price snapshot; E8.1 is per account. E10.3's spec must add a ledger WP for a bulk internal endpoint or event first.

## Gate
`make test`: `dotnet test`. A stub today.

## Pitfalls
- Valuing accounts at different moments (one price snapshot for all of them is the point).
- Dividing by a zero start equity.
