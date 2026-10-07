using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena;

/// <summary>Checks the time zones a client names before they are written into a statement.</summary>
internal static partial class AthenaTimeZone
{
    /// <summary>
    /// <c>UTC</c>, an offset of at most 14 hours, or a name of the IANA database this system knows.
    /// </summary>
    public static bool IsKnown(string zone)
    {
        if (zone == "UTC")
        {
            return true;
        }

        if (Offset().Match(zone) is { Success: true } offset)
        {
            var hours = int.Parse(offset.Groups[1].ValueSpan);
            var minutes = int.Parse(offset.Groups[2].ValueSpan);

            return minutes < 60 && hours * 60 + minutes <= 14 * 60;
        }

        return Name().IsMatch(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _);
    }

    [GeneratedRegex(@"^[+-](\d{2}):(\d{2})$")]
    private static partial Regex Offset();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+)+$")]
    private static partial Regex Name();
}
