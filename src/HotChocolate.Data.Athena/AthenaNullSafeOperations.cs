using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Puts <c>neqOrNull</c> beside <c>neq</c> and <c>ninOrNull</c> beside <c>nin</c> in every filter type that has them:
/// strings, numbers, dates, enums and booleans alike, without a configuration per type.
/// </summary>
internal sealed class AthenaNullSafeOperations : TypeInterceptor
{
    public const string NotEqualsOrNull = "neqOrNull";
    public const string NotInOrNull = "ninOrNull";

    public override void OnAfterInitialize(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        Add(filter, DefaultFilterOperations.NotEquals, AthenaFilterOperations.NotEqualsOrNull, NotEqualsOrNull,
            "Not equal to the value, or without a value.");
        Add(filter, DefaultFilterOperations.NotIn, AthenaFilterOperations.NotInOrNull, NotInOrNull,
            "None of the values, or without a value. A list with null leaves out the rows without a value.");
    }

    // The operation takes the type of the one it widens: a value or a list of the field's type.
    private static void Add(FilterInputTypeConfiguration filter, int negation, int id, string name, string description)
    {
        var operations = filter.Fields.OfType<FilterOperationFieldConfiguration>().ToArray();

        if (operations.FirstOrDefault(o => o.Id == negation && !o.Ignore) is not { } source || operations.Any(o => o.Id == id))
        {
            return;
        }

        filter.Fields.Add(new FilterOperationFieldConfiguration
        {
            Id = id,
            Name = name,
            Description = description,
            Type = source.Type,
            RuntimeType = source.RuntimeType,
            Scope = source.Scope
        });
    }
}
