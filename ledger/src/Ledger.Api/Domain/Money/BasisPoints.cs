namespace Ledger.Api.Domain.Money;

/// <summary>Whole basis points, 0 to 9,999 (ADR-010).</summary>
public readonly record struct BasisPoints : IComparable<BasisPoints>
{
    public const int Max = 9_999;

    public int Units { get; }

    public BasisPoints(int units)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(units, Max);
        Units = units;
    }

    public static BasisPoints FromUnits(int units) => new(units);

    public static BasisPoints Parse(string text)
    {
        var units = ScaledText.Parse(text, 0, allowNegative: true);
        // Out of range is out of range, however large (not an OverflowException for a huge number).
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(units, Max);
        return new((int)units);
    }

    public int CompareTo(BasisPoints other) => Units.CompareTo(other.Units);

    public static bool operator <(BasisPoints a, BasisPoints b) => a.Units < b.Units;
    public static bool operator >(BasisPoints a, BasisPoints b) => a.Units > b.Units;
    public static bool operator <=(BasisPoints a, BasisPoints b) => a.Units <= b.Units;
    public static bool operator >=(BasisPoints a, BasisPoints b) => a.Units >= b.Units;

    public override string ToString() => ScaledText.Format(Units, 0);
}
