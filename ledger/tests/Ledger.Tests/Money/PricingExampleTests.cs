using Ledger.Api.Domain.Money;
using M = Ledger.Api.Domain.Money.Money;

namespace Ledger.Tests.Money;

// The example tables of docs/wp/E6.3.md, hand-checked. Raw units in the parameters.
public class PricingExampleTests
{
    [Theory]
    [InlineData("exact, small", 10000000000000L, 1L, 1000L, 1000L)]
    [InlineData("smallest possible", 1L, 1L, 1L, 0L)]
    [InlineData("typical BTC-like", 6543210987654L, 12345678L, 8078037594L, 8078037593L)]
    [InlineData("whole units", 10000000000L, 100000000L, 100000000L, 100000000L)]
    [InlineData("repeating fraction", 300000000L, 33333333L, 1000000L, 999999L)]
    public void Notional_RoundsAgainstTheTrader(string name, long price, long qty, long buy, long sell)
    {
        var p = Price.FromUnits(price);
        var q = Quantity.FromUnits(qty);
        Assert.True(Pricing.Notional(p, q, Side.Buy).Units == buy, $"{name}: buy");
        Assert.True(Pricing.Notional(p, q, Side.Sell).Units == sell, $"{name}: sell");
    }

    [Theory]
    [InlineData("round", "100.00000000", 5, "100.05000000", "99.95000000")]
    [InlineData("tiny price", "0.00000003", 5, "0.00000004", "0.00000002")]
    [InlineData("typical", "65432.10987654", 7, "65477.91235346", "65386.30739962")]
    [InlineData("zero slippage", "1.00000000", 0, "1.00000000", "1.00000000")]
    public void Slippage_RoundsAgainstTheTrader(string name, string price, int bps, string buy, string sell)
    {
        var p = Price.Parse(price);
        var b = BasisPoints.FromUnits(bps);
        Assert.True(Pricing.WithSlippage(p, b, Side.Buy) == Price.Parse(buy), $"{name}: buy");
        Assert.True(Pricing.WithSlippage(p, b, Side.Sell) == Price.Parse(sell), $"{name}: sell");
    }

    [Fact]
    public void Slippage_ResultOfZeroIsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Pricing.WithSlippage(Price.FromUnits(1), BasisPoints.FromUnits(9999), Side.Sell));

    [Fact]
    public void Notional_ThatDoesNotFitALongThrowsInsteadOfWrapping() =>
        Assert.Throws<OverflowException>(() =>
            Pricing.Notional(Price.FromUnits(long.MaxValue), Quantity.FromUnits(long.MaxValue), Side.Buy));

    [Fact]
    public void Notional_OfZeroQuantityIsZero()
    {
        Assert.Equal(M.Zero, Pricing.Notional(Price.FromUnits(5), Quantity.Zero, Side.Buy));
        Assert.Equal(M.Zero, Pricing.Notional(Price.FromUnits(5), Quantity.Zero, Side.Sell));
    }

    [Fact]
    public void Notional_AtTheLongBoundary()
    {
        // price 92233720368547758 x quantity 1e10 / 1e10 = price units: exactly fits when price <= long.MaxValue.
        var max = Price.FromUnits(long.MaxValue);
        Assert.Equal(long.MaxValue, Pricing.Notional(max, Quantity.FromUnits(10_000_000_000L), Side.Buy).Units);
        // one more unit of quantity pushes the exact value above long.MaxValue
        Assert.Throws<OverflowException>(() => Pricing.Notional(max, Quantity.FromUnits(10_000_000_001L), Side.Buy));
    }

    [Fact]
    public void Slippage_ThatDoesNotFitALongThrowsInsteadOfWrapping() =>
        Assert.Throws<OverflowException>(() =>
            Pricing.WithSlippage(Price.FromUnits(long.MaxValue), BasisPoints.FromUnits(1), Side.Buy));

    [Fact]
    public void DefaultPrice_AndUndefinedSide_AreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Pricing.Notional(default, Quantity.FromUnits(1), Side.Buy));
        Assert.Throws<ArgumentOutOfRangeException>(() => Pricing.WithSlippage(default, BasisPoints.FromUnits(1), Side.Sell));
        Assert.Throws<ArgumentOutOfRangeException>(() => Pricing.Notional(Price.FromUnits(1), Quantity.FromUnits(1), (Side)5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Pricing.WithSlippage(Price.FromUnits(1), BasisPoints.FromUnits(1), (Side)5));
    }
}
