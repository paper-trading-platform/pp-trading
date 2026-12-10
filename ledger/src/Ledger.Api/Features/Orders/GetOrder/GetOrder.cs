using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Orders.GetOrder;

// GET /orders/{id} (contracts/openapi/ledger.yaml, getOrder; E6.7). Any valid token, no permission: reads need only ownership. Ownership is part of
// the query (`account_id = the token's user`), never a check after loading, so "not yours", "does not exist" and "not an id" are one and the same
// 404: nobody can learn that someone else's order exists. A read never creates the account.
public static class GetOrderEndpoint
{
    public static IEndpointRouteBuilder MapGetOrder(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/orders/{id}", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private static async Task<IResult> HandleAsync(HttpContext http, string id, LedgerDbContext db, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);
        if (id.Length != 36 || !Guid.TryParseExact(id, "D", out var orderId)) return NotFound(); // one spelling: no spaces around it

        var rows = await db.Database.SqlQueryRaw<OrderRow>(
            $"SELECT {OrderJson.Columns} FROM {OrderJson.From} WHERE o.id = @id AND o.account_id = @user",
            new Npgsql.NpgsqlParameter("id", orderId), new Npgsql.NpgsqlParameter("user", user)).ToListAsync(ct);

        return rows.Count == 1 ? Results.Content(OrderJson.Serialize(rows[0]), "application/json") : NotFound();
    }

    /// <summary>The contract's 404, identical for every reason (no detail).</summary>
    private static IResult NotFound() =>
        Results.Problem(type: "urn:pptrade:problem:not-found", title: "Not found", statusCode: StatusCodes.Status404NotFound);
}
