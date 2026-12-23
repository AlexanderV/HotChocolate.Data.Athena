using System.Globalization;
using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// The <c>interval day to second</c> of the engine as a <see cref="TimeSpan"/> (TYPE-12). The engine prints it as
/// <c>d hh:mm:ss.fff</c> with a leading <c>-</c> for a negative one (<c>1 02:03:04.567</c>, <c>-0 00:00:00.001</c>), counts in whole
/// milliseconds and writes a literal as <c>INTERVAL '1 02:03:04.567' DAY TO SECOND</c>. A <see cref="TimeSpan"/> counts in ticks of
/// 100 ns and reaches 10675199 days, 2 hours 48 minutes 5.4775807 seconds either way: what the engine prints in that range is read
/// exactly, anything beyond does not fit.
/// </summary>
internal static partial class AthenaInterval
{
    private const long TicksPerDay = TimeSpan.TicksPerDay;

    [GeneratedRegex(@"^(?<sign>-)?(?<days>\d{1,18}) (?<hours>\d{1,2}):(?<minutes>\d{2}):(?<seconds>\d{2})(\.(?<fraction>\d{1,7}))?$")]
    private static partial Regex Printed();

    /// <summary>
    /// Reads the text of an interval: the form of the engine, or, for a column of text that holds a <see cref="TimeSpan"/>
    /// the way .NET writes it (<c>1.02:03:04.5670000</c>, <c>00:05:00</c>), that form.
    /// </summary>
    /// <exception cref="FormatException">The text is no interval, for instance that of an <c>interval year to month</c> (<c>1-2</c>).</exception>
    /// <exception cref="OverflowException">The interval is longer than a <see cref="TimeSpan"/>.</exception>
    public static TimeSpan Parse(string text)
    {
        var printed = Printed().Match(text);

        if (!printed.Success)
        {
            // The form of the engine has a space after the days, the form of .NET has none.
            return TimeSpan.ParseExact(text, "c", CultureInfo.InvariantCulture);
        }

        var days = long.Parse(printed.Groups["days"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var hours = int.Parse(printed.Groups["hours"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var minutes = int.Parse(printed.Groups["minutes"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var seconds = int.Parse(printed.Groups["seconds"].Value, NumberStyles.None, CultureInfo.InvariantCulture);

        if (hours > 23 || minutes > 59 || seconds > 59)
        {
            throw new FormatException("The hours, minutes or seconds of an interval are out of their range.");
        }

        // The fraction is a part of a second, written with as many digits as it has: .5 is 5 000 000 ticks.
        var fraction = printed.Groups["fraction"] is { Success: true } digits
            ? long.Parse(digits.Value.PadRight(7, '0'), NumberStyles.None, CultureInfo.InvariantCulture)
            : 0;

        try
        {
            // The shortest TimeSpan has one tick more than the longest, so that one is not read; the engine counts milliseconds and cannot print it.
            var ticks = checked(
                (days * TicksPerDay)
                + (hours * TimeSpan.TicksPerHour)
                + (minutes * TimeSpan.TicksPerMinute)
                + (seconds * TimeSpan.TicksPerSecond)
                + fraction);

            return TimeSpan.FromTicks(printed.Groups["sign"].Success ? -ticks : ticks);
        }
        catch (OverflowException ex)
        {
            throw new OverflowException("The interval is longer than a TimeSpan.", ex);
        }
    }

    /// <summary>The text of the engine for <paramref name="value"/>: <c>d hh:mm:ss.fff</c>, with a <c>-</c> before a negative one.</summary>
    /// <exception cref="NotSupportedException">The value has a part smaller than a millisecond, which the interval of the engine has no place for.</exception>
    public static string Format(TimeSpan value)
    {
        if (value.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new NotSupportedException(
                "A TimeSpan with a part smaller than a millisecond cannot be used in an Athena query: an interval holds whole milliseconds, "
                + "and a comparison with a value cut to them would be another comparison.");
        }

        var milliseconds = value.Ticks / TimeSpan.TicksPerMillisecond;
        var magnitude = Math.Abs(milliseconds);
        var days = magnitude / 86_400_000;
        var rest = magnitude % 86_400_000;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(value.Ticks < 0 ? "-" : string.Empty)}{days} {rest / 3_600_000:00}:{rest / 60_000 % 60:00}:{rest / 1000 % 60:00}.{rest % 1000:000}");
    }

    /// <summary>The literal of the engine for <paramref name="value"/>: <c>INTERVAL '1 02:03:04.567' DAY TO SECOND</c>.</summary>
    /// <exception cref="NotSupportedException">The value has a part smaller than a millisecond.</exception>
    public static string Literal(TimeSpan value) => $"INTERVAL '{Format(value)}' DAY TO SECOND";
}
