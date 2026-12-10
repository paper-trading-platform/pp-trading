using System.Globalization;
using System.Text.Json;
using Ledger.Api.Domain.Money;

namespace Ledger.Api.Features.Orders;

/// <summary>An order row with its fill (if any), as the order slices read it.</summary>
public sealed class OrderRow
{
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public string Symbol { get; set; } = "";
    public string Side { get; set; } = "";
    public string Status { get; set; } = "";
    public long Quantity { get; set; }
    public long? LimitPrice { get; set; }
    public long Reserved { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public long Version { get; set; }
    public Guid? FillId { get; set; }
    public long? FillPrice { get; set; }
    public long? FillQuantity { get; set; }
    public long? FillNotional { get; set; }
    public short? FillSlippage { get; set; }
    public DateTime? FilledAt { get; set; }
}

/// <summary>
/// The contract's `Order` (contracts/openapi/ledger.yaml) from a row: the one place that writes it, so the 201 of POST /orders and a later
/// GET /orders/{id} cannot drift apart (E6.7, D1).
/// </summary>
public static class OrderJson
{
    /// <summary>The columns of <see cref="OrderRow"/>, for `SELECT {Columns} FROM orders o LEFT JOIN fills f …` (at most one fill per order: ux_fills_order).</summary>
    public const string Columns = """
        o.id AS "Id", o.type AS "Type", o.symbol AS "Symbol", o.side AS "Side", o.status AS "Status", o.quantity AS "Quantity",
        o.limit_price AS "LimitPrice", o.reserved_micro AS "Reserved", o.created_at AS "CreatedAt", o.updated_at AS "UpdatedAt", o.version AS "Version",
        f.id AS "FillId", f.price AS "FillPrice", f.quantity AS "FillQuantity", f.notional_micro AS "FillNotional", f.slippage_bps AS "FillSlippage",
        f.filled_at AS "FilledAt"
        """;

    /// <summary>The join both reads use; the fill must belong to the same account as the order (the foreign key guarantees it, the join says it again).</summary>
    public const string From = "orders o LEFT JOIN fills f ON f.order_id = o.id AND f.account_id = o.account_id";

    public static string Serialize(OrderRow row) => JsonSerializer.Serialize(Shape(row));

    public static object Shape(OrderRow row)
    {
        var open = row.Status == "open";
        var limit = row.Type == "limit";
        return new
        {
            id = row.Id,
            type = row.Type,
            symbol = row.Symbol,
            side = row.Side,
            quantity = Quantity.FromUnits(row.Quantity).ToString(),
            limitPrice = row.LimitPrice is { } lp ? Price.FromUnits(lp).ToString() : null,
            status = row.Status,
            // reserved_micro is 0, not null, on every order that holds nothing; the contract wants null there
            reservedCash = open && limit && row.Side == "buy" ? Money.FromUnits(row.Reserved).ToString() : null,
            // orders fill whole, so an open limit sell commits its whole quantity (D4)
            reservedQuantity = open && limit && row.Side == "sell" ? Quantity.FromUnits(row.Quantity).ToString() : null,
            fill = row.FillId is { } fillId
                ? new
                {
                    id = fillId,
                    price = Price.FromUnits(row.FillPrice!.Value).ToString(),
                    quantity = Quantity.FromUnits(row.FillQuantity!.Value).ToString(),
                    notional = Money.FromUnits(row.FillNotional!.Value).ToString(),
                    slippageBps = (int)row.FillSlippage!.Value,
                    filledAt = Stamp(row.FilledAt!.Value),
                }
                : null,
            rejectReason = (string?)null, // no column yet: v0 never rejects an accepted order (the contract; D4)
            orderVersion = row.Version,
            createdAt = Stamp(row.CreatedAt),
            updatedAt = Stamp(row.UpdatedAt),
        };
    }

    /// <summary>Whole-second UTC, as E6.5 answers (the stored times are whole seconds since then).</summary>
    public static string Stamp(DateTime time) => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
