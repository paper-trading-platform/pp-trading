namespace Ledger.Api.Domain.Money;

/// <summary>A price in USD at scale 8 (1 unit = 0.00000001 USD), always greater than zero (ADR-010).</summary>
public readonly record struct Price : IComparable<Price>
{
    public const int Scale = 8;

    public long Units { get; }

    public Price(long units)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(units);
        Units = units;
    }

    public static Price FromUnits(long units) => new(units);

    /// <summary>Parses text with at most 8 decimals. More decimals are rejected, never rounded.</summary>
    public static Price Parse(string text) => new(ScaledText.Parse(text, Scale, allowNegative: true));

    public int CompareTo(Price other) => Units.CompareTo(other.Units);

    public static bool operator <(Price a, Price b) => a.Units < b.Units;
    public static bool operator >(Price a, Price b) => a.Units > b.Units;
    public static bool operator <=(Price a, Price b) => a.Units <= b.Units;
    public static bool operator >=(Price a, Price b) => a.Units >= b.Units;

    public override string ToString() => ScaledText.Format(Units, Scale);
}
