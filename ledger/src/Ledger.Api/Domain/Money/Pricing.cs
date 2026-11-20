namespace Ledger.Api.Domain.Money;

/// <summary>
/// The two price calculations of ADR-010. Every step rounds against the trader: a buy pays at least the
/// exact value and a sell receives at most it. Slippage and notional each round once; they are not merged.
/// </summary>
public static class Pricing
{
    private const long UnitsPerMicro = 10_000_000_000L; // price scale 8 + quantity scale 8 - money scale 6
    private const long BpsBase = 10_000;

    /// <summary>price × quantity in micro-USD: ceiling for a buy, floor for a sell. Throws on overflow.</summary>
    public static Money Notional(Price price, Quantity quantity, Side side)
    {
        var product = (Int128)price.Units * quantity.Units; // at most about 8.5e37, inside Int128
        var micro = side == Side.Buy
            ? Rounding.CeilDiv(product, UnitsPerMicro)
            : Rounding.FloorDiv(product, UnitsPerMicro);
        return Money.FromUnits(checked((long)micro));
    }

    /// <summary>
    /// The execution price after slippage: a buy is the ceiling of p × (10,000 + bps) / 10,000, a sell the floor
    /// of p × (10,000 − bps) / 10,000. A result that is not above zero throws.
    /// </summary>
    public static Price WithSlippage(Price price, BasisPoints bps, Side side)
    {
        Int128 result = side == Side.Buy
            ? Rounding.CeilDiv((Int128)price.Units * (BpsBase + bps.Units), BpsBase)
            : Rounding.FloorDiv((Int128)price.Units * (BpsBase - bps.Units), BpsBase);
        return Price.FromUnits(checked((long)result));
    }
}
