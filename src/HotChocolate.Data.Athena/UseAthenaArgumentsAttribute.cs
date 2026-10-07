using System.Reflection;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;

namespace HotChocolate.Data.Athena;

[Flags]
public enum AthenaArguments
{
    None = 0,

    /// <summary><c>skip: Int</c>, <c>take: Int</c></summary>
    Paging = 1,

    /// <summary><c>distinct: Boolean</c></summary>
    Distinct = 2,

    /// <summary><c>asOf: DateTime</c>, <c>asOfVersion: Long</c>, for Iceberg tables.</summary>
    TimeTravel = 4,

    /// <summary><c>sample: Float</c>, the percentage of rows to read.</summary>
    Sample = 8
}

/// <summary>
/// Adds arguments to a field that let the client control the query.
/// <c>context.AthenaQuery&lt;T&gt;()</c> applies them on its own.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class UseAthenaArgumentsAttribute(
    AthenaArguments arguments = AthenaArguments.Paging | AthenaArguments.Distinct) : ObjectFieldDescriptorAttribute
{
    public AthenaArguments Arguments { get; } = arguments;

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        if (Arguments.HasFlag(AthenaArguments.Paging))
        {
            descriptor.Argument("skip", a => a.Type<IntType>().Description("The number of rows to skip."));
            descriptor.Argument("take", a => a.Type<IntType>().Description("The number of rows to return."));
        }

        if (Arguments.HasFlag(AthenaArguments.Distinct))
        {
            descriptor.Argument("distinct", a => a.Type<BooleanType>().Description("Removes duplicate rows."));
        }

        if (Arguments.HasFlag(AthenaArguments.TimeTravel))
        {
            descriptor.Argument("asOf", a => a.Type<DateTimeType>().Description("Reads the table as it was at this time."));
            descriptor.Argument("asOfVersion", a => a.Type<LongType>().Description("Reads this snapshot of the table."));
        }

        if (Arguments.HasFlag(AthenaArguments.Sample))
        {
            descriptor.Argument("sample", a => a.Type<FloatType>().Description("Reads about this percentage of the rows."));
        }
    }
}
