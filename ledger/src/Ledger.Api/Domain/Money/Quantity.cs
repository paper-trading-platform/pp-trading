namespace Ledger.Api.Domain.Money;

/// <summary>A quantity at scale 8, never negative (ADR-010).</summary>
public readonly record struct Quantity : IComparable<Quantity>
{
    public const int Scale = 8;

    public long Units { get; }

    public Quantity(long units)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(units);
        Units = units;
    }

    public static Quantity Zero => default;

    public static Quantity FromUnits(long units) => new(units);

    /// <summary>Parses text with at most 8 decimals. More decimals are rejected, never rounded.</summary>
    public static Quantity Parse(string text) => new(ScaledText.Parse(text, Scale, allowNegative: true));

    /// <summary>The sum; throws <see cref="OverflowException"/> rather than wrapping.</summary>
    public Quantity Add(Quantity other) => new(checked(Units + other.Units));

    /// <summary>The difference; throws <see cref="ArgumentOutOfRangeException"/> if it would be negative.</summary>
    public Quantity Subtract(Quantity other) => new(checked(Units - other.Units));

    public int CompareTo(Quantity other) => Units.CompareTo(other.Units);

    public static bool operator <(Quantity a, Quantity b) => a.Units < b.Units;
    public static bool operator >(Quantity a, Quantity b) => a.Units > b.Units;
    public static bool operator <=(Quantity a, Quantity b) => a.Units <= b.Units;
    public static bool operator >=(Quantity a, Quantity b) => a.Units >= b.Units;

    public override string ToString() => ScaledText.Format(Units, Scale);
}
