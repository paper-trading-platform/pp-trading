using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger.Api.Features.Portfolio.GetHistory;

// GET /history (contracts/openapi/ledger.yaml, getHistory; E8.4). The caller's fills, newest first by (filled_at, id), cursor pages. Any valid
// token, no permission. Every query has `f.account_id = the token's user` (the account comes from nowhere else); the cursor is only a position in
// that list, so a cursor from someone else or a forged one can at most move the caller's own walk (D1). A read never creates an account (D3).
// Rules copied from ListOrders (E6.7), not called: services and slices share no code.
public static class GetHistoryEndpoint
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    public const int MaxCursorLength = 512;

    private static readonly Regex LimitPattern = new(@"^[1-9][0-9]{0,2}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Base64UrlPattern = new(@"^[A-Za-z0-9_-]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CursorPattern = new(@"^h1:([0-9]{1,19}):([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IEndpointRouteBuilder MapGetHistory(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/history", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private sealed class Row
    {
        public Guid FillId { get; set; }
        public Guid OrderId { get; set; }
        public string OrderType { get; set; } = "";
        public string Symbol { get; set; } = "";
        public string Side { get; set; } = "";
        public long Price { get; set; }
        public long Quantity { get; set; }
        public long Notional { get; set; }
        public DateTime FilledAt { get; set; }
    }

    /// <summary>The page query with or without a cursor, as fixed text (parameters only). The join names both keys, so it can never pull in another account's order.</summary>
    internal static string Sql(bool cursor) => $"""
        SELECT f.id AS "FillId", f.order_id AS "OrderId", o.type AS "OrderType", f.symbol AS "Symbol", f.side AS "Side", f.price AS "Price",
               f.quantity AS "Quantity", f.notional_micro AS "Notional", f.filled_at AS "FilledAt"
        FROM fills f JOIN orders o ON o.id = f.order_id AND o.account_id = f.account_id
        WHERE f.account_id = @user{(cursor ? " AND (f.filled_at, f.id) < (@at, @after)" : "")}
        ORDER BY f.filled_at DESC, f.id DESC
        LIMIT @limit
        """;

    internal static NpgsqlParameter[] Parameters(Guid user, (DateTimeOffset At, Guid Id)? cursor, int limit)
    {
        var list = new List<NpgsqlParameter> { new("user", user), new("limit", limit) };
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
        var rows = await db.Database.SqlQueryRaw<Row>(Sql(after is not null), Parameters(user, after, limit + 1)).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var next = rows.Count > limit ? EncodeCursor(page[^1].FilledAt, page[^1].FillId) : null;

        var items = page.Select(r => new
        {
            fillId = r.FillId,
            orderId = r.OrderId,
            orderType = r.OrderType,
            symbol = r.Symbol,
            side = r.Side,
            price = Price.FromUnits(r.Price).ToString(),
            quantity = Quantity.FromUnits(r.Quantity).ToString(),
            notional = Money.FromUnits(r.Notional).ToString(),
            filledAt = r.FilledAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), // as GET /orders (OrderJson.Stamp); own copy, the slice stands alone (ADR-002)
        }).ToList();
        return Results.Content(JsonSerializer.Serialize(new { items, nextCursor = next }), "application/json");
    }

    // ------------------------------------------------------------------ the cursor (D1): base64url, no padding, of `h1:<filled_at in Unix µs>:<fill id>`

    internal static string EncodeCursor(DateTime filledAt, Guid id)
    {
        var micros = (filledAt.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / 10;
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"h1:{micros}:{id:D}"));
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
