namespace Ledger.Api.Domain.Money;

/// <summary>Cash in micro-USD (scale 6), signed (ADR-010). Arithmetic is checked: it throws, never wraps.</summary>
public readonly record struct Money : IComparable<Money>
{
    public const int Scale = 6;

    public long Units { get; }

    public Money(long units) => Units = units;

    public static Money Zero => default;

    public static Money FromUnits(long units) => new(units);

    /// <summary>Parses text with at most 6 decimals and an optional leading minus. More decimals are rejected.</summary>
    public static Money Parse(string text) => new(ScaledText.Parse(text, Scale, allowNegative: true));

    public static Money operator +(Money a, Money b) => new(checked(a.Units + b.Units));
    public static Money operator -(Money a, Money b) => new(checked(a.Units - b.Units));
    public static Money operator -(Money a) => new(checked(-a.Units));

    public static bool operator <(Money a, Money b) => a.Units < b.Units;
    public static bool operator >(Money a, Money b) => a.Units > b.Units;
    public static bool operator <=(Money a, Money b) => a.Units <= b.Units;
    public static bool operator >=(Money a, Money b) => a.Units >= b.Units;

    public int CompareTo(Money other) => Units.CompareTo(other.Units);

    public override string ToString() => ScaledText.Format(Units, Scale);
}
