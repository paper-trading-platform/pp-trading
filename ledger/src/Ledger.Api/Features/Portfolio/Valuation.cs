using Ledger.Api.Domain.Money;

namespace Ledger.Api.Features.Portfolio;

/// <summary>
/// What one position is worth, for the account summary (E8.1) and the positions list (E8.2). With a latest price it is valued like a sale: price ×
/// quantity rounded down to micro-USD (ADR-010, the contract's rule for `listPositions`), so a value is never overstated. Without a usable price it
/// is the cost basis itself (the contract's "valued at its average cost", exact: average cost × quantity could be off by a unit).
/// </summary>
public static class Valuation
{
    /// <summary>The whole quantity counts, shares committed to open limit sells included: they are still owned.</summary>
    public static Money Of(Quantity quantity, Money costBasis, Price? latest) =>
        latest is { } price ? MarketValue(quantity, price) : costBasis;

    /// <summary>The market value at a price: like a sale, price × quantity rounded down to micro-USD (E8.2's `marketValue`).</summary>
    public static Money MarketValue(Quantity quantity, Price price) => Pricing.Notional(price, quantity, Side.Sell);

    private const long UnitsPerMicro = 10_000_000_000L; // price scale 8 + quantity scale 8 - money scale 6

    /// <summary>
    /// The average cost of the shares held: cost basis / quantity at price scale 8, rounded UP (E8.2, D1: against the trader, as E6.5 takes cost
    /// out on sells), so the shown average is never below what was paid. Throws for a quantity that is not positive and on overflow.
    /// </summary>
    public static Price AverageCost(Money costBasis, Quantity quantity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity.Units);
        ArgumentOutOfRangeException.ThrowIfNegative(costBasis.Units);
        return Price.FromUnits(checked((long)Rounding.CeilDiv((Int128)costBasis.Units * UnitsPerMicro, quantity.Units)));
    }
}
