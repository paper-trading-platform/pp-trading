using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Ledger.Api.Infrastructure.Prices;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Portfolio.GetPositions;

// GET /positions (contracts/openapi/ledger.yaml, listPositions; E8.2). The caller's non-zero positions, sorted by symbol, no paging. Any valid token,
// no permission; the account is the token's user and a read never creates it (D5). Average cost rounded up, market value rounded down (like a
// sale), unrealized P&L = market value - cost basis (D2); the price fields are null without a usable price. Valkey unreachable while something is
// held is the contract's plain 500 (D4), as for the account summary.
public static class GetPositionsEndpoint
{
    public static IEndpointRouteBuilder MapGetPositions(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/positions", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private sealed class Row
    {
        public string Symbol { get; set; } = "";
        public long Quantity { get; set; }
        public long Committed { get; set; }
        public long Cost { get; set; }
    }

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, LatestPrices prices, TimeProvider clock, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);

        // one statement: the positions as one snapshot; a sold-out row (quantity 0) is not a position
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT symbol AS "Symbol", quantity AS "Quantity", committed_quantity AS "Committed", cost_basis_micro AS "Cost"
            FROM positions WHERE account_id = {user} AND quantity > 0
            ORDER BY symbol COLLATE "C"
            """).ToListAsync(ct);

        var latest = rows.Count == 0 ? new Dictionary<string, Price?>() : await prices.GetManyAsync(rows.Select(r => r.Symbol).ToList(), ct);
        var items = rows.Select(row =>
        {
            var quantity = Quantity.FromUnits(row.Quantity);
            var cost = Money.FromUnits(row.Cost);
            var price = latest[row.Symbol];
            var value = price is { } p ? Valuation.MarketValue(quantity, p) : (Money?)null;
            return new
            {
                symbol = row.Symbol,
                quantity = quantity.ToString(),
                reservedQuantity = Quantity.FromUnits(row.Committed).ToString(),
                availableQuantity = quantity.Subtract(Quantity.FromUnits(row.Committed)).ToString(),
                averageCost = Valuation.AverageCostText(cost, quantity),
                marketPrice = price?.ToString(),
                marketValue = value?.ToString(),
                unrealizedPnl = value is { } v ? (v - cost).ToString() : null,
            };
        }).ToList();

        return Results.Json(new
        {
            items,
            asOf = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        });
    }
}
