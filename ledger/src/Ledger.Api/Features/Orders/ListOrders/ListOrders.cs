using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger.Api.Features.Orders.ListOrders;

// GET /orders (contracts/openapi/ledger.yaml, listOrders; E6.7). The caller's orders, newest first by (created_at, id), optional status filter,
// cursor pages. Any valid token, no permission. Every query has `account_id = the token's user`; the cursor is only a position in that list, so
// a cursor from someone else or a forged one can at most move the caller's own walk (D2). A walk never returns an order twice (D6).
public static class ListOrdersEndpoint
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    public const int MaxCursorLength = 512;

    private static readonly string[] Statuses = ["open", "filled", "cancelled", "rejected"];
    private static readonly Regex LimitPattern = new(@"^[1-9][0-9]{0,2}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Base64UrlPattern = new(@"^[A-Za-z0-9_-]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CursorPattern = new(@"^v1:([0-9]{1,19}):([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IEndpointRouteBuilder MapListOrders(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/orders", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    /// <summary>The list query for each combination of filters, as fixed text (parameters only); `ix_orders_account_cursor` serves all four.</summary>
    internal static string Sql(bool status, bool cursor) => $"""
        SELECT {OrderJson.Columns} FROM {OrderJson.From}
        WHERE o.account_id = @user{(status ? " AND o.status = @status" : "")}{(cursor ? " AND (o.created_at, o.id) < (@at, @after)" : "")}
        ORDER BY o.created_at DESC, o.id DESC
        LIMIT @limit
        """;

    internal static NpgsqlParameter[] Parameters(Guid user, string? status, (DateTimeOffset At, Guid Id)? cursor, int limit)
    {
        var list = new List<NpgsqlParameter> { new("user", user), new("limit", limit) };
        if (status is not null) list.Add(new NpgsqlParameter("status", status));
        if (cursor is { } c)
        {
            list.Add(new NpgsqlParameter("at", c.At.UtcDateTime));
            list.Add(new NpgsqlParameter("after", c.Id));
        }
        return [.. list];
    }

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);
        var query = http.Request.Query;

        string? status = null;
        if (query.TryGetValue("status", out var statusValues))
        {
            if (statusValues.Count != 1 || !Statuses.Contains(statusValues[0], StringComparer.Ordinal)) return Invalid(http, "status", "must be one of open, filled, cancelled, rejected, given once");
            status = statusValues[0];
        }

        var limit = DefaultLimit;
        if (query.TryGetValue("limit", out var limitValues))
        {
            if (limitValues.Count != 1 || limitValues[0] is not { } text || !LimitPattern.IsMatch(text) || (limit = int.Parse(text, System.Globalization.CultureInfo.InvariantCulture)) > MaxLimit)
                return Invalid(http, "limit", $"must be an integer from 1 to {MaxLimit}, given once");
        }

        (DateTimeOffset At, Guid Id)? after = null;
        if (query.TryGetValue("cursor", out var cursorValues))
        {
            if (cursorValues.Count != 1 || DecodeCursor(cursorValues[0]) is not { } position) return Invalid(http, "cursor", "is not a cursor from this list");
            after = position;
        }

        // one row more than asked: it only says whether there is a next page
        var rows = await db.Database.SqlQueryRaw<OrderRow>(Sql(status is not null, after is not null), Parameters(user, status, after, limit + 1)).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var next = rows.Count > limit ? EncodeCursor(page[^1].CreatedAt, page[^1].Id) : null;

        return Results.Content(JsonSerializer.Serialize(new { items = page.Select(OrderJson.Shape).ToList(), nextCursor = next }), "application/json");
    }

    // ------------------------------------------------------------------ the cursor (D2): base64url, no padding, of `v1:<created_at in Unix µs>:<id>`

    internal static string EncodeCursor(DateTime createdAt, Guid id)
    {
        var micros = (createdAt.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / 10;
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"v1:{micros}:{id:D}"));
    }

    internal static (DateTimeOffset At, Guid Id)? DecodeCursor(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxCursorLength || !Base64UrlPattern.IsMatch(text)) return null;
        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return null;
        }
        if (Base64Url.EncodeToString(bytes) != text) return null; // one spelling per cursor
        string plain;
        try
        {
            plain = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
        var match = CursorPattern.Match(plain);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var micros)) return null;
        if (micros > (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10) return null;
        return (new DateTimeOffset(DateTime.UnixEpoch.Ticks + micros * 10, TimeSpan.Zero), Guid.ParseExact(match.Groups[2].Value, "D"));
    }

    private static IResult Invalid(HttpContext http, string field, string message) => Results.Problem(
        type: "urn:pptrade:problem:validation", title: "The request is not valid", statusCode: StatusCodes.Status400BadRequest, instance: http.Request.Path,
        detail: "One or more fields are invalid.",
        extensions: new Dictionary<string, object?> { ["errors"] = new Dictionary<string, string[]> { [field] = [message] } });
}
