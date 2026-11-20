namespace Ledger.Api.Domain.Money;

/// <summary>
/// Mathematical floor and ceiling division. C# integer division truncates toward zero, which is a floor
/// only for non-negative values, so the money code never uses `/` to round.
/// </summary>
internal static class Rounding
{
    public static Int128 FloorDiv(Int128 a, Int128 b)
    {
        var (q, r) = Int128.DivRem(a, b); // throws DivideByZeroException for b == 0
        return r != 0 && (r < 0) != (b < 0) ? q - 1 : q;
    }

    public static Int128 CeilDiv(Int128 a, Int128 b)
    {
        var (q, r) = Int128.DivRem(a, b); // throws DivideByZeroException for b == 0
        return r != 0 && (r < 0) == (b < 0) ? q + 1 : q;
    }
}
