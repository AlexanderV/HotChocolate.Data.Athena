using System.Reflection;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Takes the relations that are declared with <c>Filterable = false</c> out of the filter type of their entity:
/// the client cannot ask for what the schema does not have.
/// </summary>
internal sealed class AthenaRelationFilterFields : TypeInterceptor
{
    public override void OnBeforeCompleteType(
        ITypeCompletionContext completionContext,
        TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        foreach (var field in filter.Fields.OfType<FilterFieldConfiguration>())
        {
            if (field.Member?.GetCustomAttribute<AthenaRelationAttribute>() is { Filterable: false })
            {
                field.Ignore = true;
            }
        }
    }
}
