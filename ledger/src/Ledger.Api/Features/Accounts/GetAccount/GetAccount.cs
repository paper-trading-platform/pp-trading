using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure.Accounts;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Ledger.Api.Infrastructure.Prices;
using Ledger.Api.Features.Portfolio;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Accounts.GetAccount;

// GET /account (contracts/openapi/ledger.yaml, getAccount; E6.2, E8.1). The first authenticated call creates the caller's account with
// 100,000.000000 USD and its one `initial_deposit` ledger entry; later calls only read. The account is the token's user (ADR-012) and
// nothing in the request can name another. Positions are valued at their latest price, like a sale, or at cost without one (E8.1).
public static class GetAccountEndpoint
{
    /// <summary>The starting cash: 100,000.000000 USD in micro-USD.</summary>
    public const long StartingCashMicro = AccountProvisioning.StartingCashMicro;

    public static IEndpointRouteBuilder MapGetAccount(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/account", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    /// <summary>One row per position held (quantity > 0), or one row with no position: the account's numbers repeat on every row.</summary>
    private sealed class Row
    {
        public long Cash { get; set; }
        public long Reserved { get; set; }
        public string? Symbol { get; set; }
        public long? Quantity { get; set; }
        public long? Cost { get; set; }
    }

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, LatestPrices prices, TimeProvider clock, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);

        // One statement decides who creates the account (the primary key); the deposit entry comes from the row that insert made.
        await AccountProvisioning.EnsureAsync(db, user, ct);

        // E8.1: the account and its positions in ONE statement, so one snapshot: an order that commits meanwhile is wholly in the answer (cash
        // debited and position added) or wholly out of it, never half. A sold-out row (quantity 0, cost 0) is worth nothing and needs no price.
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT a.cash_micro AS "Cash", a.reserved_micro AS "Reserved", p.symbol AS "Symbol", p.quantity AS "Quantity", p.cost_basis_micro AS "Cost"
            FROM accounts a LEFT JOIN positions p ON p.account_id = a.id AND p.quantity > 0
            WHERE a.id = {user}
            ORDER BY p.symbol
            """).ToListAsync(ct);
        if (rows.Count == 0) return Results.Problem(type: "urn:pptrade:problem:internal", title: "Something went wrong", statusCode: StatusCodes.Status500InternalServerError);

        // The prices of the symbols held, in one batch, only when something is held. Valkey that cannot be reached throws, and the caller gets the
        // contract's plain 500 (D3): an answer at cost would look right and be wrong.
        var held = rows.Where(r => r.Symbol is not null).ToList();
        var latest = held.Count == 0 ? new Dictionary<string, Price?>() : await prices.GetManyAsync(held.Select(r => r.Symbol!).ToList(), ct);
        var positions = Money.Zero;
        foreach (var row in held)
        {
            positions += Valuation.Of(Quantity.FromUnits(row.Quantity!.Value), Money.FromUnits(row.Cost!.Value), latest[row.Symbol!]);
        }

        // accounts.cash_micro is the total cash and reserved_micro is the part of it held for open limit buys (reserved <= cash is a database
        // check), so what is free to spend is the difference, and equity counts the reserved part once: free + reserved + positions.
        var cash = Money.FromUnits(rows[0].Cash) - Money.FromUnits(rows[0].Reserved); // checked, through Money
        var reserved = Money.FromUnits(rows[0].Reserved);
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
