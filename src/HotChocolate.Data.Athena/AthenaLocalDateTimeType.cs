using System.Globalization;
using System.Text.Json;
using HotChocolate.Data.Filters;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The GraphQL scalar <c>LocalDateTime</c> for <see cref="DateTime"/> (<c>timestamp</c> of Athena, without a zone): a date and a
/// time of the wall clock, written without a zone and without a conversion — <c>2024-01-15T10:30:00.123</c>. The
/// scalar <c>DateTime</c> would say <c>Z</c>, as if the value were UTC. A value with a zone is not accepted as input: it is not
/// a local time. <c>AddAthenaLocalDateTime()</c> uses it for every <see cref="DateTime"/> of the schema. The form is
/// <c>full-date "T" partial-time</c> of RFC 3339, section 5.6, which the scalar names in <c>@specifiedBy</c> and in its
/// description with the two differences (GQL-21): the seconds may be left out on input, and the fraction has up to seven digits.
/// </summary>
public sealed class AthenaLocalDateTimeType : ScalarType<DateTime>
{
    private static readonly string[] s_formats =
    [
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm"
    ];

    // RFC 3339, section 5.6: full-date, partial-time. The RFC has no date-time without time-offset, the scalar is its date-time without it.
    private const string Specification = "https://www.rfc-editor.org/rfc/rfc3339#section-5.6";

    private const string TypeDescription =
        "A date and a time of day on the wall clock, without a time zone and without an offset: `2024-01-15T10:30:00.123`. " +
        "The form is `full-date`, `T` and `partial-time` of RFC 3339 (section 5.6), that is the `date-time` of that RFC without its `time-offset`. " +
        "The value is not converted and is not UTC. " +
        "As output the seconds are always written and the fraction only when it is not zero (up to 7 digits); " +
        "as input the seconds may be left out (`2024-01-15T10:30`), which RFC 3339 does not allow, and the fraction has up to 7 digits. " +
        "A value with `Z` or an offset, a date alone, a time alone, a space or a lower-case `t` instead of `T`, a leap second (`:60`) and a fraction of more than 7 digits are refused.";

    public AthenaLocalDateTimeType()
        : base("LocalDateTime", BindingBehavior.Explicit)
    {
        Description = TypeDescription;
        SpecifiedBy = Specification;
    }

    public override ScalarSerializationType SerializationType => ScalarSerializationType.String;

    public override bool IsValueCompatible(IValueNode valueLiteral) => valueLiteral is StringValueNode;

    public override bool IsValueCompatible(JsonElement inputValue) => inputValue.ValueKind is JsonValueKind.String;

    public override object CoerceInputLiteral(IValueNode valueLiteral)
        => (valueLiteral is StringValueNode literal ? Parse(literal.Value) : null)
            ?? throw new LeafCoercionException($"`{valueLiteral}` is not a valid LocalDateTime: it is `yyyy-MM-ddTHH:mm:ss` without a zone.", this, null!);

    public override object CoerceInputValue(JsonElement inputValue, IFeatureProvider context)
        => (inputValue.ValueKind is JsonValueKind.String ? Parse(inputValue.GetString()) : null)
            ?? throw new LeafCoercionException($"`{inputValue.GetRawText()}` is not a valid LocalDateTime: it is `yyyy-MM-ddTHH:mm:ss` without a zone.", this, null!);

    protected override void OnCoerceOutputValue(DateTime runtimeValue, ResultElement resultValue)
        => resultValue.SetStringValue(Format(runtimeValue).AsSpan(), false);

    protected override IValueNode OnValueToLiteral(DateTime runtimeValue) => new StringValueNode(Format(runtimeValue));

    // The wall clock as it is: a Kind does not change it.
    private static string Format(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static DateTime? Parse(string? text)
        => DateTime.TryParseExact(text, s_formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified)
            : null;
}

/// <summary>
/// The filter of a <see cref="DateTime"/> that is written as <see cref="AthenaLocalDateTimeType"/>: Hot Chocolate has one filter
/// type for dates with a zone and for <see cref="DateTime"/>, and its values are those with a zone.
/// </summary>
public sealed class AthenaLocalDateTimeOperationFilterInputType : ComparableOperationFilterInputType<DateTime>
{
    protected override void Configure(IFilterInputTypeDescriptor descriptor)
    {
        base.Configure(descriptor);
        descriptor.Name("LocalDateTimeOperationFilterInput");
    }
}
