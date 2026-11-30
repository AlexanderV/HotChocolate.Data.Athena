using System.Reflection;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;

namespace HotChocolate.Data.Athena;

[Flags]
public enum AthenaArguments
{
    None = 0,

    /// <summary><c>skip: Int</c></summary>
    Skip = 1,

    /// <summary><c>take: Int</c></summary>
    Take = 2,

    /// <summary><c>skip: Int</c> and <c>take: Int</c>.</summary>
    Paging = Skip | Take,

    /// <summary><c>distinct: Boolean</c></summary>
    Distinct = 4,

    /// <summary><c>asOf: DateTime</c>, for Iceberg tables.</summary>
    AsOf = 8,

    /// <summary><c>asOfVersion: Long</c>, for Iceberg tables.</summary>
    AsOfVersion = 16,

    /// <summary><c>asOf: DateTime</c> and <c>asOfVersion: Long</c>, for Iceberg tables.</summary>
    TimeTravel = AsOf | AsOfVersion,

    /// <summary><c>sample: Float</c>, the percentage of rows to read.</summary>
    Sample = 32,

    /// <summary>
    /// <c>fullScan: Boolean</c> (GQL-26): <c>true</c> is the consent of the client to read the table without a filter on its
    /// partitions. Having the argument on a field is the permission of the server;
    /// <see cref="AthenaArgumentPolicy.AllowFullScan"/> takes it away.
    /// </summary>
    FullScan = 64
}

/// <summary>
/// Adds arguments to a field that let the client control the query.
/// <c>context.AthenaQuery&lt;T&gt;()</c> applies them on its own. The flags say which arguments the field has;
/// what the client may do with them is the <see cref="AthenaArgumentPolicy"/> of the server.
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
        => AthenaArgumentFields.Add(descriptor, Arguments);
}

internal static class AthenaArgumentFields
{
    public static void Add(IObjectFieldDescriptor descriptor, AthenaArguments arguments)
    {
        if (arguments.HasFlag(AthenaArguments.Skip))
        {
            descriptor.Argument("skip", a => a.Type<IntType>().Description("The number of rows to skip."));
        }

        if (arguments.HasFlag(AthenaArguments.Take))
        {
            descriptor.Argument("take", a => a.Type<IntType>().Description("The number of rows to return."));
        }

        if (arguments.HasFlag(AthenaArguments.Distinct))
        {
            descriptor.Argument("distinct", a => a.Type<BooleanType>().Description("Removes duplicate rows."));
        }

        if (arguments.HasFlag(AthenaArguments.AsOf))
        {
            descriptor.Argument("asOf", a => a.Type<DateTimeType>().Description("Reads the table as it was at this time."));
        }

        if (arguments.HasFlag(AthenaArguments.AsOfVersion))
        {
            descriptor.Argument("asOfVersion", a => a.Type(typeof(long?)).Description("Reads this snapshot of the table."));
        }

        if (arguments.HasFlag(AthenaArguments.Sample))
        {
            descriptor.Argument("sample", a => a.Type<FloatType>().Description("Reads about this percentage of the rows."));
        }

        if (arguments.HasFlag(AthenaArguments.FullScan))
        {
            descriptor.Argument(FullScan, a => a.Type<BooleanType>().Description(FullScanDescription));
        }
    }

    public const string FullScan = "fullScan";

    public const string FullScanDescription =
        "Consents to read the table without a filter on its partitions, which scans all of it.";
}
