using System.Numerics;
using CsCheck;
using Ledger.Api.Domain.Money;
using M = Ledger.Api.Domain.Money.Money;

namespace Ledger.Tests.Money;

// Each property is compared with a naive BigInteger reference, not with the code under test.
public class PropertyTests
{
    private static readonly Gen<long> Prices = Gen.Long[1, 900_000_000_000_000_000L / 100]; // up to 9e7 USD
    private static readonly Gen<long> Quantities = Gen.Long[0, 100_000_000_000L]; // price x quantity / 1e10 stays below long.MaxValue
    private static readonly Gen<int> Bps = Gen.Int[0, 9999];
    private static readonly Gen<long> Cash = Gen.Long[-4_000_000_000_000_000_000L, 4_000_000_000_000_000_000L];

    [Fact]
    public void Notional_BuyIsAtLeastExact_SellAtMost_AndTheyDifferByAtMostOne() =>
        Gen.Select(Prices, Quantities).Sample((p, q) =>
        {
            BigInteger product = (BigInteger)p * q;
            BigInteger scale = BigInteger.Pow(10, 10);
            var floor = BigInteger.Divide(product, scale);
            var exact = product % scale == 0;
            var ceil = exact ? floor : floor + 1;
            var buy = Pricing.Notional(Price.FromUnits(p), Quantity.FromUnits(q), Side.Buy).Units;
            var sell = Pricing.Notional(Price.FromUnits(p), Quantity.FromUnits(q), Side.Sell).Units;
            return buy == ceil && sell == floor
                && buy * scale >= product && sell * scale <= product
                && buy - sell <= 1
                && ((buy == sell) == exact);
        });

    [Fact]
    public void Slippage_MatchesTheReference_AndIsMonotoneAndIdentityAtZero() =>
        Gen.Select(Prices, Bps, Bps).Sample((p, b1, b2) =>
        {
            var (lo, hi) = b1 <= b2 ? (b1, b2) : (b2, b1);
            BigInteger P = p;
            static BigInteger Ceil(BigInteger n, BigInteger d) => (n + d - 1) / d;
            var buyHi = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(hi), Side.Buy).Units;
            var buyLo = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(lo), Side.Buy).Units;
            if (buyHi != Ceil(P * (10_000 + hi), 10_000) || buyLo > buyHi || buyLo < p) return false;
            var zeroBuy = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(0), Side.Buy).Units;
            var zeroSell = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(0), Side.Sell).Units;
            if (zeroBuy != p || zeroSell != p) return false;
            var expectedSellHi = P * (10_000 - hi) / 10_000;
            if (expectedSellHi < 1) // the result would not be a valid price
            {
                return Throws(() => Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(hi), Side.Sell));
            }
            var sellHi = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(hi), Side.Sell).Units;
            var sellLo = Pricing.WithSlippage(Price.FromUnits(p), BasisPoints.FromUnits(lo), Side.Sell).Units;
            return sellHi == expectedSellHi && sellHi <= p && sellLo >= sellHi;
        });

    [Fact]
    public void Money_AddIsCommutative_AndSubtractUndoesAdd() =>
        Gen.Select(Cash, Cash).Sample((a, b) =>
        {
            var x = M.FromUnits(a);
            var y = M.FromUnits(b);
            return x + y == y + x && (x + y) - y == x && -(-x) == x;
        });

    [Fact]
    public void Money_ThatOverflowsThrows() =>
        Gen.Select(Gen.Long, Gen.Long).Sample((a, b) =>
        {
            var exact = (BigInteger)a + b;
            var fits = exact >= long.MinValue && exact <= long.MaxValue;
            try
            {
                var sum = M.FromUnits(a) + M.FromUnits(b);
                return fits && sum.Units == (long)exact;
            }
            catch (OverflowException)
            {
                return !fits;
            }
        });

    [Fact]
    public void Parse_OfToString_IsTheIdentity()
    {
        Prices.Sample(p => Price.Parse(Price.FromUnits(p).ToString()).Units == p);
        Gen.Long[0, long.MaxValue].Sample(q => Quantity.Parse(Quantity.FromUnits(q).ToString()).Units == q);
        Gen.Long.Sample(m => M.Parse(M.FromUnits(m).ToString()).Units == m);
        Bps.Sample(b => BasisPoints.Parse(BasisPoints.FromUnits(b).ToString()).Units == b);
    }

    [Fact]
    public void Validation_RejectsInvalidInputs()
    {
        Gen.Long[long.MinValue, 0].Sample(p => Throws(() => Price.FromUnits(p)));
        Gen.Long[long.MinValue, -1].Sample(q => Throws(() => Quantity.FromUnits(q)));
        Gen.Int[10_000, int.MaxValue].Sample(b => Throws(() => BasisPoints.FromUnits(b)));
        Gen.Int[int.MinValue, -1].Sample(b => Throws(() => BasisPoints.FromUnits(b)));
    }

    private static bool Throws(Action a)
    {
        try
        {
            a();
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return true;
        }
    }
}
