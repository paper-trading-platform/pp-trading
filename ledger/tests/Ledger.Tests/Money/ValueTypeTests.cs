using System.Globalization;
using Ledger.Api.Domain.Money;
using M = Ledger.Api.Domain.Money.Money;

namespace Ledger.Tests.Money;

public class ValueTypeTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void Price_MustBePositive(long units) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Price.FromUnits(units));

    [Fact]
    public void Quantity_MayBeZeroButNotNegative()
    {
        Assert.Equal(0L, Quantity.FromUnits(0).Units);
        Assert.Equal(Quantity.Zero, Quantity.FromUnits(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromUnits(-1));
    }

    [Fact]
    public void Quantity_SubtractBelowZeroThrows_AddOverflowThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromUnits(1).Subtract(Quantity.FromUnits(2)));
        Assert.Throws<OverflowException>(() => Quantity.FromUnits(long.MaxValue).Add(Quantity.FromUnits(1)));
        Assert.Equal(3L, Quantity.FromUnits(1).Add(Quantity.FromUnits(2)).Units);
        Assert.Equal(1L, Quantity.FromUnits(3).Subtract(Quantity.FromUnits(2)).Units);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10000)]
    [InlineData(int.MaxValue)]
    public void BasisPoints_OutsideZeroTo9999IsRejected(int units) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BasisPoints.FromUnits(units));

    [Fact]
    public void BasisPoints_EdgesAreAccepted()
    {
        Assert.Equal(0, BasisPoints.FromUnits(0).Units);
        Assert.Equal(9999, BasisPoints.FromUnits(9999).Units);
    }

    [Fact]
    public void Money_Arithmetic()
    {
        var a = M.FromUnits(1_500_000);
        var b = M.FromUnits(-250_000);
        Assert.Equal(1_250_000L, (a + b).Units);
        Assert.Equal(1_750_000L, (a - b).Units);
        Assert.Equal(-1_500_000L, (-a).Units);
        var a2 = M.FromUnits(1_500_000);
        Assert.True(b < a && a > b && a <= a2 && a >= a2);
        Assert.Equal(M.Zero, a - a);
    }

    [Fact]
    public void Money_OverflowThrowsAndNeverWraps()
    {
        Assert.Throws<OverflowException>(() => M.FromUnits(long.MaxValue) + M.FromUnits(1));
        Assert.Throws<OverflowException>(() => M.FromUnits(long.MinValue) - M.FromUnits(1));
        Assert.Throws<OverflowException>(() => -M.FromUnits(long.MinValue));
    }

    [Theory]
    [InlineData(1L, "0.00000001")]
    [InlineData(10000000000L, "100.00000000")]
    [InlineData(6543210987654L, "65432.10987654")]
    public void Price_ToStringHasExactlyEightDecimals(long units, string text)
    {
        Assert.Equal(text, Price.FromUnits(units).ToString());
        Assert.Equal(units, Price.Parse(text).Units);
    }

    [Theory]
    [InlineData(0L, "0.000000")]
    [InlineData(1L, "0.000001")]
    [InlineData(-1L, "-0.000001")]
    [InlineData(-1_500_000L, "-1.500000")]
    [InlineData(100_000_000_000L, "100000.000000")]
    public void Money_ToStringHasExactlySixDecimals(long units, string text)
    {
        Assert.Equal(text, M.FromUnits(units).ToString());
        Assert.Equal(units, M.Parse(text).Units);
    }

    [Fact]
    public void Quantity_ToString() => Assert.Equal("0.12345678", Quantity.FromUnits(12345678).ToString());

    [Fact]
    public void BasisPoints_ToString() => Assert.Equal("25", BasisPoints.FromUnits(25).ToString());

    [Fact]
    public void Extremes_RoundTrip()
    {
        Assert.Equal(long.MaxValue, Price.Parse(Price.FromUnits(long.MaxValue).ToString()).Units);
        Assert.Equal(long.MinValue, M.Parse(M.FromUnits(long.MinValue).ToString()).Units);
    }

    [Theory]
    [InlineData("1.000000001")] // one decimal too many is rejected, not rounded
    [InlineData("0.123456789")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1,5")]
    [InlineData("1e3")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1_000")]
    [InlineData("0x10")]
    [InlineData("١٢٣")] // non-ASCII digits
    public void Parse_RejectsBadText(string text)
    {
        Assert.Throws<FormatException>(() => Price.Parse(text));
        Assert.Throws<FormatException>(() => Quantity.Parse(text));
        Assert.Throws<FormatException>(() => M.Parse(text));
    }

    [Fact]
    public void Parse_Null_Throws() => Assert.Throws<ArgumentNullException>(() => Price.Parse(null!));

    [Fact]
    public void Parse_NegativeIsOnlyForMoney()
    {
        Assert.Equal(-5_000_000L, M.Parse("-5").Units);
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.Parse("-1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Price.Parse("0"));
        Assert.Throws<FormatException>(() => BasisPoints.Parse("-1.5"));
    }

    [Fact]
    public void Parse_TooBigForALongThrowsOverflow() =>
        Assert.Throws<OverflowException>(() => Price.Parse("999999999999.00000000"));

    [Fact]
    public void Parse_WholeNumbersAreAccepted() => Assert.Equal(300_000_000L, Price.Parse("3").Units);

    [Fact]
    public void ToString_DoesNotDependOnTheCulture()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1.50000000", Price.FromUnits(150_000_000).ToString());
            Assert.Equal(150_000_000L, Price.Parse("1.5").Units);
            Assert.Throws<FormatException>(() => Price.Parse("1,5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = old;
        }
    }

    [Fact]
    public void BasisPoints_Parse()
    {
        Assert.Equal(9999, BasisPoints.Parse("9999").Units);
        Assert.Throws<ArgumentOutOfRangeException>(() => BasisPoints.Parse("10000"));
        Assert.Throws<FormatException>(() => BasisPoints.Parse("1.0"));
        Assert.Throws<ArgumentOutOfRangeException>(() => BasisPoints.Parse("99999999999"));
    }

    [Fact]
    public void Equality_AndOrdering()
    {
        Assert.Equal(Price.FromUnits(5), Price.FromUnits(5));
        Assert.True(Price.FromUnits(5).CompareTo(Price.FromUnits(6)) < 0);
        Assert.True(Quantity.FromUnits(5).CompareTo(Quantity.FromUnits(5)) == 0);
        Assert.True(BasisPoints.FromUnits(9).CompareTo(BasisPoints.FromUnits(2)) > 0);
        Assert.True(M.FromUnits(-3).CompareTo(M.FromUnits(2)) < 0);
    }
}
