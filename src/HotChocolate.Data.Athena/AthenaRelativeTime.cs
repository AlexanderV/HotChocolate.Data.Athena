using System.Globalization;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A length of time for <c>inLast</c> and <c>inNext</c>: the parts add up (<c>{ months: 1, days: 3 }</c> is a month and three days).
/// </summary>
public class AthenaRelativeTimeSpan
{
    /// <summary>The most one part may have; it keeps the literal of the interval a sensible number.</summary>
    public const int MaxPart = 1_000_000;

    public int? Years { get; set; }

    public int? Months { get; set; }

    public int? Days { get; set; }

    public int? Hours { get; set; }

    public int? Minutes { get; set; }

    public int? Seconds { get; set; }

    /// <summary>Years and months have the intervals of a year to month, the rest of a day to second.</summary>
    internal IEnumerable<(string Unit, int Count)> Parts(bool timeOfDay)
    {
        var parts = new (string Unit, int? Count, bool Time)[]
        {
            ("YEAR", Years, false), ("MONTH", Months, false), ("DAY", Days, false),
            ("HOUR", Hours, true), ("MINUTE", Minutes, true), ("SECOND", Seconds, true)
        };

        foreach (var (unit, count, time) in parts)
        {
            if (count is null)
            {
                continue;
            }

            if (count < 0)
            {
                throw AthenaException.Create($"The {unit.ToLowerInvariant()}s of a span must not be negative.");
            }

            if (count > MaxPart)
            {
                throw AthenaException.Create($"The {unit.ToLowerInvariant()}s of a span are at most {MaxPart.ToString(CultureInfo.InvariantCulture)}.");
            }

            if (count > 0 && time && !timeOfDay)
            {
                throw AthenaException.Create("A date has no time of day: use years, months and days.");
            }

            if (count > 0)
            {
                yield return (unit, count.Value);
            }
        }
    }
}

/// <summary>
/// A length of time for the filter of a date (HC-07): years, months and days. A date has no time of day, so the span of its
/// <c>inLast</c> and <c>inNext</c> has no hours, minutes or seconds.
/// </summary>
public sealed class AthenaRelativeDateSpan : AthenaRelativeTimeSpan;

/// <summary>The input of <see cref="AthenaRelativeDateSpan"/>.</summary>
public sealed class AthenaRelativeDateSpanInputType : InputObjectType<AthenaRelativeDateSpan>
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaRelativeDateSpan> descriptor)
    {
        descriptor.Name("RelativeDateSpanInput");
        descriptor.Description("A length of time of a date. The parts add up: `{ months: 1, days: 3 }` is a month and three days.");
        descriptor.BindFieldsExplicitly();
        descriptor.Field(span => span.Years);
        descriptor.Field(span => span.Months);
        descriptor.Field(span => span.Days);
    }
}

/// <summary>The input of <see cref="AthenaRelativeTimeSpan"/>.</summary>
public sealed class AthenaRelativeTimeSpanInputType : InputObjectType<AthenaRelativeTimeSpan>
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaRelativeTimeSpan> descriptor)
    {
        descriptor.Name("RelativeTimeSpanInput");
        descriptor.Description("A length of time. The parts add up: `{ months: 1, days: 3 }` is a month and three days.");
    }
}

/// <summary>
/// Puts <c>inLast</c> and <c>inNext</c> in the filters of dates and times: the range up to or from the moment the engine
/// computes (<c>current_date</c>, <c>current_timestamp</c>), as far as the span says.
/// </summary>
internal sealed class AthenaRelativeTimeOperations(bool dateWithoutTime = false) : TypeInterceptor
{
    public const string InLast = "inLast";
    public const string InNext = "inNext";

    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        var operations = filter.Fields.OfType<FilterOperationFieldConfiguration>().ToArray();

        // The ones that compare an instant: whatever has a greater-than of a date or time type.
        if (operations.FirstOrDefault(o => o.Id == DefaultFilterOperations.GreaterThan && !o.Ignore) is not { } source
            || !IsTime(filter)
            || operations.Any(o => o.Id == AthenaFilterOperations.InLast))
        {
            return;
        }

        // A date has no time of day: its span has years, months and days only (HC-07).
        var date = dateWithoutTime && IsDate(filter);
        var type = discoveryContext.TypeInspector.GetTypeRef(
            date ? typeof(AthenaRelativeDateSpanInputType) : typeof(AthenaRelativeTimeSpanInputType),
            (source.Type as ExtendedTypeReference)?.Context ?? default);
        var runtimeType = date ? typeof(AthenaRelativeDateSpan) : typeof(AthenaRelativeTimeSpan);

        Add(filter, type, runtimeType, AthenaFilterOperations.InLast, InLast, "The moment is within this time before now: from now minus the span to now.");
        Add(filter, type, runtimeType, AthenaFilterOperations.InNext, InNext, "The moment is within this time after now: from now to now plus the span.");

        // No property of the entity may use the span: the type has to be registered.
        filter.Dependencies.Add(new TypeDependency(type));
    }

    // The filter types of Hot Chocolate for dates and for instants; their entity type is the filter type itself.
    internal static bool IsTime(FilterInputTypeConfiguration filter)
        => filter.EntityType?.Name is "LocalDateOperationFilterInputType" or "DateTimeOperationFilterInputType" or nameof(AthenaLocalDateTimeOperationFilterInputType);

    // The filter type of Hot Chocolate for a date without a time (DateOnly).
    internal static bool IsDate(FilterInputTypeConfiguration filter) => filter.EntityType?.Name is "LocalDateOperationFilterInputType";

    private static void Add(FilterInputTypeConfiguration filter, TypeReference type, Type runtimeType, int id, string name, string description)
        => filter.Fields.Add(new FilterOperationFieldConfiguration
        {
            Id = id,
            Name = name,
            Description = description,
            Type = type,
            RuntimeType = runtimeType,
            Scope = filter.Scope
        });
}
