using System.Reflection;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Takes out of the filter and sort types of an entity the relations a client may not use there: the client cannot ask for what
/// the schema does not have. A relation declared with <c>Filterable = false</c> is not in the filter type; one that is not
/// declared with <c>Join = true</c> and <c>Sortable</c> is not in the sort type, because only a join gives the rows a column
/// of the related row to sort by (SRC-13).
/// </summary>
internal sealed class AthenaRelationFilterFields : TypeInterceptor
{
    public override void OnBeforeCompleteType(
        ITypeCompletionContext completionContext,
        TypeSystemConfiguration configuration)
    {
        if (configuration is FilterInputTypeConfiguration filter)
        {
            foreach (var field in filter.Fields.OfType<FilterFieldConfiguration>())
            {
                if (field.Member?.GetCustomAttribute<AthenaRelationAttribute>() is { Filterable: false }
                    // The value of such a column depends on arguments, which a filter does not have (SRC-14).
                    || field.Member?.IsDefined(typeof(AthenaArgumentAttribute)) == true)
                {
                    field.Ignore = true;
                }
            }
        }
        else if (configuration is SortInputTypeConfiguration sort)
        {
            foreach (var field in sort.Fields.OfType<SortFieldConfiguration>())
            {
                if ((field.Member?.GetCustomAttribute<AthenaRelationAttribute>() is { } relation && !(relation.Join && relation.Sortable))
                    || field.Member?.IsDefined(typeof(AthenaArgumentAttribute)) == true)
                {
                    field.Ignore = true;
                }
            }
        }
    }
}
