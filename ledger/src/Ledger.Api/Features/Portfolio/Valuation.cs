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
        latest is { } price ? Pricing.Notional(price, quantity, Side.Sell) : costBasis;
}
