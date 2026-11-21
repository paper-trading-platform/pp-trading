using Ledger.Api.Domain.Money;

namespace Ledger.Tests.Money;

public class RoundingTests
{
    [Theory]
    [InlineData(7, 2, 3, 4)]
    [InlineData(6, 2, 3, 3)]
    [InlineData(0, 5, 0, 0)]
    [InlineData(1, 10000000000, 0, 1)]
    [InlineData(-7, 2, -4, -3)] // floor goes down, ceiling goes up, also below zero
    [InlineData(-6, 2, -3, -3)]
    [InlineData(7, -2, -4, -3)]
    [InlineData(-7, -2, 3, 4)]
    public void FloorAndCeilDiv_AreMathematicalFloorAndCeiling(long a, long b, long floor, long ceil)
    {
        Assert.Equal((Int128)floor, Rounding.FloorDiv(a, b));
        Assert.Equal((Int128)ceil, Rounding.CeilDiv(a, b));
    }

    [Fact]
    public void DivisionByZeroThrows()
    {
        Assert.Throws<DivideByZeroException>(() => Rounding.FloorDiv(1, 0));
        Assert.Throws<DivideByZeroException>(() => Rounding.CeilDiv(1, 0));
    }
}
