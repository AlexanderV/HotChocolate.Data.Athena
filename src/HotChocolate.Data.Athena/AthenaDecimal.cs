using System.Globalization;
using System.Numerics;

namespace HotChocolate.Data.Athena;

/// <summary>
/// An exact decimal number of any length. Athena's <c>decimal(38, s)</c> holds up to 38 digits,
/// <see cref="decimal"/> only 28 to 29.
/// </summary>
public readonly struct AthenaDecimal : IEquatable<AthenaDecimal>, IComparable<AthenaDecimal>, IComparable
{
    public AthenaDecimal(BigInteger unscaledValue, int scale = 0)
    {
        if (scale < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), "The scale must not be negative.");
        }

        UnscaledValue = unscaledValue;
        Scale = scale;
    }

    /// <summary>The digits of the number without the decimal point: <c>12345</c> for <c>123.45</c>.</summary>
    public BigInteger UnscaledValue { get; }

    /// <summary>The number of digits after the decimal point.</summary>
    public int Scale { get; }

    /// <summary>Reads <c>-123.45</c> or <c>1.5E3</c>, always with a point as the decimal separator.</summary>
    public static AthenaDecimal Parse(string text)
        => TryParse(text, out var value) ? value : throw new FormatException($"`{text}` is not a decimal number.");

    public static bool TryParse(string? text, out AthenaDecimal value)
    {
        value = default;

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var span = text.AsSpan();
        var exponent = 0;
        var exponentStart = span.IndexOfAny('e', 'E');

        if (exponentStart >= 0)
        {
            if (!int.TryParse(span[(exponentStart + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || Math.Abs(exponent) > 1000)
            {
                return false;
            }

            span = span[..exponentStart];
        }

        var point = span.IndexOf('.');
        var digits = point < 0 ? span.ToString() : string.Concat(span[..point], span[(point + 1)..]);
        var scale = (point < 0 ? 0 : span.Length - point - 1) - exponent;

        if (!HasDigitsOnly(digits) || !BigInteger.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var unscaled))
        {
            return false;
        }

        if (scale < 0)
        {
            unscaled *= BigInteger.Pow(10, -scale);
            scale = 0;
        }

        value = new AthenaDecimal(unscaled, scale);
        return true;
    }

    // BigInteger.TryParse would accept a lone sign followed by spaces or a second point removed above.
    private static bool HasDigitsOnly(string digits)
    {
        var start = digits.Length > 0 && digits[0] is '-' or '+' ? 1 : 0;
        return digits.Length > start && digits.AsSpan(start).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>Returns the number in plain notation with all its digits, e.g. <c>-123.45</c>.</summary>
    public override string ToString()
    {
        var digits = BigInteger.Abs(UnscaledValue).ToString(CultureInfo.InvariantCulture);
        var sign = UnscaledValue.Sign < 0 ? "-" : string.Empty;

        if (Scale == 0)
        {
            return sign + digits;
        }

        digits = digits.PadLeft(Scale + 1, '0');
        return $"{sign}{digits[..^Scale]}.{digits[^Scale..]}";
    }

    /// <summary>Converts to <see cref="decimal"/>.</summary>
    /// <exception cref="OverflowException">The number has more digits than <see cref="decimal"/> can hold.</exception>
    public decimal ToDecimal() => decimal.Parse(ToString(), NumberStyles.Number, CultureInfo.InvariantCulture);

    public int CompareTo(AthenaDecimal other)
    {
        var scale = Math.Max(Scale, other.Scale);
        return Rescale(scale).CompareTo(other.Rescale(scale));
    }

    public int CompareTo(object? obj)
        => obj switch
        {
            null => 1,
            AthenaDecimal other => CompareTo(other),
            _ => throw new ArgumentException($"The value is not an {nameof(AthenaDecimal)}.", nameof(obj))
        };

    /// <summary>Compares the numbers, <c>1.0</c> equals <c>1.00</c>.</summary>
    public bool Equals(AthenaDecimal other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is AthenaDecimal other && Equals(other);

    public override int GetHashCode()
    {
        var unscaled = UnscaledValue;
        var scale = Scale;

        // Trailing zeros do not change the number.
        while (scale > 0 && unscaled % 10 == 0)
        {
            unscaled /= 10;
            scale--;
        }

        return HashCode.Combine(unscaled, scale);
    }

    private BigInteger Rescale(int scale) => UnscaledValue * BigInteger.Pow(10, scale - Scale);

    public static implicit operator AthenaDecimal(decimal value) => Parse(value.ToString(CultureInfo.InvariantCulture));

    public static implicit operator AthenaDecimal(long value) => new(value);

    public static implicit operator AthenaDecimal(BigInteger value) => new(value);

    public static explicit operator decimal(AthenaDecimal value) => value.ToDecimal();

    public static bool operator ==(AthenaDecimal left, AthenaDecimal right) => left.Equals(right);

    public static bool operator !=(AthenaDecimal left, AthenaDecimal right) => !left.Equals(right);

    public static bool operator <(AthenaDecimal left, AthenaDecimal right) => left.CompareTo(right) < 0;

    public static bool operator >(AthenaDecimal left, AthenaDecimal right) => left.CompareTo(right) > 0;

    public static bool operator <=(AthenaDecimal left, AthenaDecimal right) => left.CompareTo(right) <= 0;

    public static bool operator >=(AthenaDecimal left, AthenaDecimal right) => left.CompareTo(right) >= 0;
}
