using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ledger.Api.Domain.Money;
using Ledger.Api.Infrastructure;
using Ledger.Api.Infrastructure.Accounts;
using Ledger.Api.Infrastructure.Auth;
using Ledger.Api.Infrastructure.Idempotency;
using Ledger.Api.Infrastructure.Instruments;
using Ledger.Api.Infrastructure.Outbox;
using Ledger.Api.Infrastructure.Persistence;
using Ledger.Api.Infrastructure.Prices;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Api.Features.Orders.PlaceMarketOrder;

// POST /orders with a market order (contracts/openapi/ledger.yaml, placeOrder; E6.5). The money path: one transaction (the idempotency gate of E6.4)
// holds the key row, the checks, the order, the fill, the ledger entry, the cash, the position and the outbox row, so all of it happens or none of it.
// Who is calling is the token's user and nothing in the body can name another account. The flow, in order:
//   1. the permission (`orders:write`), the Idempotency-Key header and the body, all checked before anything is touched;
//   2. the caller's account exists (the same statement as GET /account; the key row needs it);
//   3. the gate: inside its transaction the instrument and the latest price are read (so a replay of a finished order is still a replay, whatever
//      market-data-api says now), THEN the account row is locked (FOR UPDATE) and only then are the cash or the shares checked and written;
//   4. a refusal rolls everything back and stores nothing: the key can be used again.
public static class PlaceMarketOrderEndpoint
{
    private const string Operation = "POST /orders";
    private const int MaxBodyBytes = 4096;

    public static IEndpointRouteBuilder MapPlaceMarketOrder(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/orders", HandleAsync).AddEndpointFilter<RequireUser>();
        return routes;
    }

    private sealed record Request(string Symbol, Side Side, Quantity Quantity);

    private static async Task<IResult> HandleAsync(HttpContext http, LedgerDbContext db, OrderSettings settings, InstrumentCatalog instruments, LatestPrices prices, TimeProvider clock, CancellationToken ct)
    {
        var user = RequireUser.UserOf(http);
        if (!RequireUser.HasPermission(http, "orders:write")) return RequireUser.Forbidden();
        if (!IdempotencyHeader.TryRead(http.Request.Headers[IdempotencyHeader.Name], out var key)) return IdempotencyHeader.Refusal(http);

        var json = await ReadBodyAsync(http.Request, ct);
        if (json is null) return Invalid(http, "body", "must be a JSON object of at most 4096 bytes");
        var (request, error) = Parse(json.Value);
        if (request is null) return Invalid(http, error!.Value.Field, error.Value.Message);

        await AccountProvisioning.EnsureAsync(db, user, ct); // the key row has a foreign key to the account, so the account comes first (it stays even if the order is refused)
        var requestHash = RequestHasher.Hash(Operation, json.Value);
        var outcome = await IdempotencyGate.RunAsync(db, user, key, requestHash,
            tx => PlaceAsync(tx, user, request, settings, instruments, prices, clock, ct), ct);

        return outcome.Kind == GateKind.Fresh ? new Created(outcome.Body, "/orders/" + outcome.OrderId) : IdempotencyAnswers.For(outcome);
    }

    // ------------------------------------------------------------------ the work, inside the gate's transaction

    private sealed class AccountRow
    {
        public long Cash { get; set; }
        public long Reserved { get; set; }
    }

    private sealed class PositionState
    {
        public long Quantity { get; set; }
        public long Committed { get; set; }
        public long CostBasis { get; set; }
    }

    private static async Task<WorkResult> PlaceAsync(LedgerDbContext db, Guid user, Request request, OrderSettings settings, InstrumentCatalog instruments, LatestPrices prices, TimeProvider clock, CancellationToken ct)
    {
        // 1. what the world says, BEFORE any lock on the account: a slow answer must never hold up the account's other orders
        switch (await instruments.GetAsync(request.Symbol, ct))
        {
            case InstrumentStatus.Unknown: return Reject(422, "unknown-symbol", "Unknown symbol", $"No instrument {request.Symbol}.");
            case InstrumentStatus.Disabled: return Reject(422, "instrument-disabled", "The instrument is disabled", $"{request.Symbol} cannot be traded now.");
        }
        if (await prices.GetAsync(request.Symbol, ct) is not { } latest) return Reject(422, "no-price", "No price yet", $"There is no latest price for {request.Symbol} yet.");

        // 2. the guard (provisional, E6.12 decides): every order of one account queues on its row, so the check and the update cannot interleave.
        //    NO KEY UPDATE, not UPDATE: the key row inserted by the gate holds a KEY SHARE lock on the account (its foreign key), and two requests that
        //    both hold one and then ask for UPDATE deadlock. NO KEY UPDATE does not conflict with KEY SHARE but still serializes the orders.
        var account = (await db.Database.SqlQuery<AccountRow>($"""
            SELECT cash_micro AS "Cash", reserved_micro AS "Reserved" FROM accounts WHERE id = {user} FOR NO KEY UPDATE
            """).ToListAsync(ct)).Single();

        // 3. the price and the value, rounded against the trader once each (ADR-010)
        Price executed;
        try
        {
            executed = Pricing.WithSlippage(latest, settings.Slippage, request.Side);
        }
        catch (ArgumentOutOfRangeException)
        {
            return Reject(422, "no-price", "No usable price", "The price after slippage is not above zero."); // only with a huge slippage setting and a tiny price
        }
        Money notional = default;
        var tooBig = false;
        try
        {
            notional = Pricing.Notional(executed, request.Quantity, request.Side);
        }
        catch (OverflowException)
        {
            tooBig = true; // the value does not fit a long: a buy can never be paid; a sell is judged below, against the shares owned
        }
        if (tooBig && request.Side == Side.Buy)
            return Reject(422, "insufficient-cash", "Not enough cash for this order", "The order is worth more than the account can pay.");

        var orderId = Guid.NewGuid();
        var fillId = Guid.NewGuid();
        var utc = clock.GetUtcNow();
        var now = new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero); // whole seconds, so the stored time and the one in the answer are the same
        long removedCost = 0;
        var buy = request.Side == Side.Buy;
        var side = buy ? "buy" : "sell";
        var qty = request.Quantity.Units;
        var price = executed.Units;
        var micro = notional.Units;

        if (buy)
        {
            var free = account.Cash - account.Reserved;
            if (micro > free)
                return Reject(422, "insufficient-cash", "Not enough cash for this order", $"The order needs {notional} USD; {Money.FromUnits(free)} USD is available.");
        }
        else
        {
            var position = (await db.Database.SqlQuery<PositionState>($"""
                SELECT quantity AS "Quantity", committed_quantity AS "Committed", cost_basis_micro AS "CostBasis"
                FROM positions WHERE account_id = {user} AND symbol = {request.Symbol} FOR UPDATE
                """).ToListAsync(ct)).SingleOrDefault();
            var freeShares = position is null ? 0 : position.Quantity - position.Committed;
            if (position is null || qty > freeShares)
                return Reject(422, "insufficient-position", "Not enough shares for this order", $"The order sells {request.Quantity} of {request.Symbol}; {Quantity.FromUnits(Math.Max(freeShares, 0))} is available.");
            if (tooBig) return Invalid422("quantity", "is worth more than 9 trillion USD");
            if (micro == 0) return Reject(400, "validation", "The request is not valid", "The order is worth less than 0.000001 USD.");
            // the average cost of the shares sold, rounded UP so the realized profit is never overstated; selling everything removes exactly the whole cost basis
            removedCost = qty == position.Quantity ? position.CostBasis : (long)(((Int128)position.CostBasis * qty + position.Quantity - 1) / position.Quantity);
        }

        // 4. the writes: order, fill, ledger entry, account, position, outbox row (the database's own checks are the last line of defence)
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO orders (id, account_id, symbol, side, type, status, quantity, limit_price, reserved_micro, created_at, updated_at, version)
            VALUES ({orderId}, {user}, {request.Symbol}, {side}, 'market', 'filled', {qty}, NULL, 0, {now}, {now}, 2)
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO fills (id, order_id, account_id, symbol, side, quantity, price, notional_micro, slippage_bps, filled_at)
            VALUES ({fillId}, {orderId}, {user}, {request.Symbol}, {side}, {qty}, {price}, {micro}, {(short)settings.Slippage.Units}, {now})
            """, ct);
        var kind = buy ? "buy_fill" : "sell_fill";
        var amount = buy ? -micro : micro;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ledger_entries (account_id, kind, amount_micro, order_id, fill_id, created_at) VALUES ({user}, {kind}, {amount}, {orderId}, {fillId}, {now})
            """, ct);
        await db.Database.ExecuteSqlAsync($"UPDATE accounts SET cash_micro = cash_micro + {amount}, version = version + 1 WHERE id = {user}", ct);
        if (buy)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO positions (account_id, symbol, quantity, committed_quantity, cost_basis_micro, realized_pnl_micro, updated_at)
                VALUES ({user}, {request.Symbol}, {qty}, 0, {micro}, 0, {now})
                ON CONFLICT (account_id, symbol) DO UPDATE SET
                    quantity = positions.quantity + EXCLUDED.quantity,
                    cost_basis_micro = positions.cost_basis_micro + EXCLUDED.cost_basis_micro,
                    updated_at = EXCLUDED.updated_at
                """, ct);
        }
        else
        {
            var realized = micro - removedCost;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE positions SET quantity = quantity - {qty}, cost_basis_micro = cost_basis_micro - {removedCost},
                    realized_pnl_micro = realized_pnl_micro + {realized}, updated_at = {now}
                WHERE account_id = {user} AND symbol = {request.Symbol}
                """, ct);
        }

        var filledAt = Stamp(now);
        var sequence = await OutboxWriter.NextIdAsync(db, ct);
        await OutboxWriter.InsertAsync(db, sequence, "order-events", user.ToString("D"), OutboxWriter.Json(new
        {
            eventId = Guid.NewGuid().ToString("D"),
            type = "OrderFilled",
            version = 1,
            occurredAt = filledAt,
            payload = new
            {
                orderId = orderId.ToString("D"),
                accountId = user.ToString("D"),
                symbol = request.Symbol,
                side,
                orderType = "market",
                sequence,
                fillId = fillId.ToString("D"),
                price = executed.ToString(),
                quantity = request.Quantity.ToString(),
                notional = notional.ToString(),
            },
        }), ct);

        // the contract's Order, written by the same code GET /orders/{id} uses (E6.7, D1)
        var body = OrderJson.Serialize(new OrderRow
        {
            Id = orderId,
            Type = "market",
            Symbol = request.Symbol,
            Side = side,
            Status = "filled",
            Quantity = qty,
            LimitPrice = null,
            Reserved = 0,
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime,
            Version = 2,
            FillId = fillId,
            FillPrice = price,
            FillQuantity = qty,
            FillNotional = micro,
            FillSlippage = (short)settings.Slippage.Units,
            FilledAt = now.UtcDateTime,
        });
        return new WorkResult.Commit(StatusCodes.Status201Created, body, orderId);
    }

    // ------------------------------------------------------------------ request and answers

    private static readonly Regex SymbolPattern = new(@"^[A-Z0-9]{2,20}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Qty8Pattern = new(@"^(0|[1-9][0-9]{0,10})\.[0-9]{8}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The body as JSON, or null when it is too large, empty or not JSON.</summary>
    private static async Task<JsonElement?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) return null;
        }
        if (buffer.Length == 0) return null;
        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (Request? Request, (string Field, string Message)? Error) Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return (null, ("body", "must be a JSON object"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            if (property.Name is not ("type" or "symbol" or "side" or "quantity")) return (null, (property.Name, "is not allowed"));
            if (!seen.Add(property.Name)) return (null, (property.Name, "is given twice"));
            values[property.Name] = property.Value;
        }
        foreach (var required in new[] { "type", "symbol", "side", "quantity" })
            if (!values.TryGetValue(required, out var v) || v.ValueKind != JsonValueKind.String) return (null, (required, "is required and must be a string"));

        var type = values["type"].GetString();
        if (type == "limit") return (null, ("type", "limit orders are not available yet"));
        if (type != "market") return (null, ("type", "must be market"));
        var symbol = values["symbol"].GetString()!;
        if (!SymbolPattern.IsMatch(symbol)) return (null, ("symbol", "must be 2 to 20 characters of A-Z and 0-9"));
        var sideText = values["side"].GetString();
        if (sideText is not ("buy" or "sell")) return (null, ("side", "must be buy or sell"));
        var quantityText = values["quantity"].GetString()!;
        if (!Qty8Pattern.IsMatch(quantityText)) return (null, ("quantity", "must be a decimal string with exactly 8 decimals"));
        Quantity quantity;
        try
        {
            quantity = Quantity.Parse(quantityText);
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            return (null, ("quantity", "is out of range"));
        }
        if (quantity.Units <= 0) return (null, ("quantity", "must be greater than zero"));
        return (new Request(symbol, sideText == "buy" ? Side.Buy : Side.Sell, quantity), null);
    }

    private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static IResult Invalid(HttpContext http, string field, string message) => Results.Problem(
        type: "urn:pptrade:problem:validation", title: "The request is not valid", statusCode: StatusCodes.Status400BadRequest, instance: http.Request.Path,
        detail: "One or more fields are invalid.",
        extensions: new Dictionary<string, object?> { ["errors"] = new Dictionary<string, string[]> { [field] = [message] } });

    private static WorkResult Reject(int status, string code, string title, string detail) =>
        new WorkResult.Reject(Results.Problem(type: "urn:pptrade:problem:" + code, title: title, statusCode: status, detail: detail));

    private static WorkResult Invalid422(string field, string message) => Reject(400, "validation", "The request is not valid", $"{field} {message}");

    /// <summary>The fresh answer: 201, the stored body, and the order's URL.</summary>
    private sealed class Created(string body, string location) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status201Created;
            httpContext.Response.Headers.Location = location;
            httpContext.Response.ContentType = "application/json";
            await httpContext.Response.WriteAsync(body);
        }
    }
}
