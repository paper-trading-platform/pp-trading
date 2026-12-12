using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Portfolio.GetRealizedPnl;

// GET /pnl/realized (contracts/openapi/ledger.yaml, getRealizedPnl; E8.3). The caller's realized P&L per symbol and in total, average-cost method
// with partial sells. The number is the stored positions.realized_pnl_micro, which E6.5 adds to in the same transaction as each sell (D1:
// proceeds rounded down - cost basis x sold / held rounded up, or the whole cost basis on a full sell). Every position row is listed, symbols
// only bought (0) and sold out (quantity 0) included, in byte order (D2). Any valid token, no permission; a read never creates an account (D3).
// No fees in v0 (D5). No price is read: realized P&L needs none.
public static class GetRealizedPnlEndpoint
{
    public static IEndpointRouteBuilder MapGetRealizedPnl(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/pnl/realized", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private sealed class Row
    {
        public string Symbol { get; set; } = "";
        public long Realized { get; set; }
    }

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);

        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT symbol AS "Symbol", realized_pnl_micro AS "Realized"
            FROM positions WHERE account_id = {user}
            ORDER BY symbol COLLATE "C"
            """).ToListAsync(ct);

        var total = Money.Zero;
        var items = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            var realized = Money.FromUnits(row.Realized);
            total += realized; // checked: an overflow is a 500, never a wrapped total
            items.Add(new { symbol = row.Symbol, realized = realized.ToString() });
        }

        return Results.Json(new { total = total.ToString(), items });
    }
}
