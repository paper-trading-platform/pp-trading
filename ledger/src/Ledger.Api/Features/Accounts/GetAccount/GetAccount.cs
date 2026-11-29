using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Accounts.GetAccount;

// GET /account (contracts/openapi/ledger.yaml, getAccount; E6.2). The first authenticated call creates the caller's account with
// 100,000.000000 USD and its one `initial_deposit` ledger entry; later calls only read. The account is the token's user (ADR-012) and
// nothing in the request can name another.
public static class GetAccountEndpoint
{
    /// <summary>The starting cash: 100,000.000000 USD in micro-USD.</summary>
    public const long StartingCashMicro = 100_000_000_000;

    public static IEndpointRouteBuilder MapGetAccount(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/account", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private sealed class Row
    {
        public long Cash { get; set; }
        public long Reserved { get; set; }
        public long Positions { get; set; }
    }

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);

        // One statement decides who creates the account: the primary key. The deposit entry is written by the same statement and only from
        // the row this very insert made, so an account never exists without its entry, a second call adds nothing, and parallel first
        // calls leave exactly one of each.
        await db.Database.ExecuteSqlAsync($"""
            WITH created AS (
                INSERT INTO accounts (id, cash_micro, reserved_micro, version)
                VALUES ({user}, {StartingCashMicro}, 0, 0)
                ON CONFLICT (id) DO NOTHING
                RETURNING id, cash_micro)
            INSERT INTO ledger_entries (account_id, kind, amount_micro)
            SELECT id, 'initial_deposit', cash_micro FROM created
            """, ct);

        // The positions are valued at their cost basis until the portfolio slices (E8) price them: no price is read here.
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT (a.cash_micro - a.reserved_micro) AS "Cash", a.reserved_micro AS "Reserved",
                   COALESCE((SELECT sum(p.cost_basis_micro) FROM positions p WHERE p.account_id = a.id), 0)::bigint AS "Positions"
            FROM accounts a WHERE a.id = {user}
            """).ToListAsync(ct);
        if (rows.Count == 0) return Results.Problem(type: "urn:pptrade:problem:internal", title: "Something went wrong", statusCode: StatusCodes.Status500InternalServerError);

        // accounts.cash_micro is the total cash and reserved_micro is the part of it held for open limit buys (reserved <= cash is a database
        // check), so what is free to spend is the difference, and equity counts the reserved part once: free + reserved + positions.
        var cash = Money.FromUnits(rows[0].Cash);
        var reserved = Money.FromUnits(rows[0].Reserved);
        var positions = Money.FromUnits(rows[0].Positions);
        return Results.Json(new
        {
            accountId = user,
            currency = "USD",
            cash = cash.ToString(),
            reservedCash = reserved.ToString(),
            positionsValue = positions.ToString(),
            equity = (cash + reserved + positions).ToString(), // equity = cash + reserved cash + positions value (the contract)
            asOf = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        });
    }
}
