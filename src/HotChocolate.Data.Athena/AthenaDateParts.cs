using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Language;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The parts of a date or a moment a filter compares without a computed column: <c>year</c>, <c>quarter</c>, <c>month</c>,
/// <c>dayOfMonth</c>, <c>dayOfWeek</c> (1 is Monday, 7 Sunday) and <c>hour</c> take a list of numbers;
/// <c>sameYearAs</c>… take a date or a moment and match the ones in the same period (<c>date_trunc</c>).
/// </summary>
internal static class AthenaDateParts
{
    /// <summary>The operations on a number: id, name in the schema, SQL function, the lowest and the highest value.</summary>
    public static readonly IReadOnlyList<DatePart> Parts =
    [
        new(AthenaFilterOperations.Year, "year", "year", 1, 9999),
        new(AthenaFilterOperations.Quarter, "quarter", "quarter", 1, 4),
        new(AthenaFilterOperations.Month, "month", "month", 1, 12),
        new(AthenaFilterOperations.DayOfMonth, "dayOfMonth", "day", 1, 31),
        new(AthenaFilterOperations.DayOfWeek, "dayOfWeek", "day_of_week", 1, 7),
        new(AthenaFilterOperations.Hour, "hour", "hour", 0, 23)
    ];

    /// <summary>The operations on a date: id, name, the unit of <c>date_trunc</c>; no numbers (the highest value is 0).</summary>
    public static readonly IReadOnlyList<DatePart> Periods =
    [
        new(AthenaFilterOperations.SameYearAs, "sameYearAs", "year", 0, 0),
        new(AthenaFilterOperations.SameQuarterAs, "sameQuarterAs", "quarter", 0, 0),
        new(AthenaFilterOperations.SameMonthAs, "sameMonthAs", "month", 0, 0),
        new(AthenaFilterOperations.SameWeekAs, "sameWeekAs", "week", 0, 0),
        new(AthenaFilterOperations.SameDayAs, "sameDayAs", "day", 0, 0),
        new(AthenaFilterOperations.SameHourAs, "sameHourAs", "hour", 0, 0)
    ];

    public static DatePart? Find(int id) => Parts.Concat(Periods).FirstOrDefault(p => p.Id == id);

    internal sealed record DatePart(int Id, string Name, string Sql, int Lowest, int Highest);
}

/// <summary>Puts the operations of <see cref="AthenaDateParts"/> in the filters of dates and times.</summary>
internal sealed class AthenaDatePartOperations(bool dateWithoutTime = false) : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter || !AthenaRelativeTimeOperations.IsTime(filter))
        {
            return;
        }

        var operations = filter.Fields.OfType<FilterOperationFieldConfiguration>().ToArray();

        if (operations.FirstOrDefault(o => o.Id == DefaultFilterOperations.Equals && !o.Ignore) is not { } equals
            || operations.Any(o => o.Id == AthenaFilterOperations.Year))
        {
            return;
        }

        var numbers = TypeReference.Create(new ListTypeNode(new NonNullTypeNode(new NamedTypeNode("Int"))));

        // A date has no hour: the operations on it are not in its filter (HC-07).
        var date = dateWithoutTime && AthenaRelativeTimeOperations.IsDate(filter);

        foreach (var part in AthenaDateParts.Parts.Where(p => !(date && p.Id == AthenaFilterOperations.Hour)))
        {
            filter.Fields.Add(new FilterOperationFieldConfiguration
            {
                Id = part.Id,
                Name = part.Name,
                Description = part.Id == AthenaFilterOperations.DayOfWeek
                    ? "The day of the week is one of these: 1 is Monday, 7 is Sunday."
                    : $"The {part.Name} is one of these.",
                Type = numbers,
                RuntimeType = typeof(IReadOnlyList<int>),
                Scope = filter.Scope
            });
        }

        // The value is of the type of the field: the same type as `eq` takes.
        foreach (var period in AthenaDateParts.Periods.Where(p => !(date && p.Id == AthenaFilterOperations.SameHourAs)))
        {
            filter.Fields.Add(new FilterOperationFieldConfiguration
            {
                Id = period.Id,
                Name = period.Name,
                Description = $"The moment is in the same {period.Sql} as this one.",
                Type = equals.Type,
                RuntimeType = equals.RuntimeType,
                Scope = filter.Scope
            });
        }
    }
}
