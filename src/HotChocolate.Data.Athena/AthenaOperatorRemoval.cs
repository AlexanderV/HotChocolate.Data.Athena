using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Takes the named operators out of every filter type of the schema, see <c>AddAthenaFiltering(disabledOperators: …)</c>:
/// the client cannot ask for what the schema does not have.
/// </summary>
internal sealed class AthenaOperatorRemoval(IEnumerable<string>? names) : TypeInterceptor
{
    private readonly HashSet<string> _names = [.. names ?? []];

    public override void OnBeforeCompleteType(
        ITypeCompletionContext completionContext,
        TypeSystemConfiguration configuration)
    {
        if (_names.Count == 0 || configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        foreach (var field in filter.Fields.OfType<FilterOperationFieldConfiguration>())
        {
            if (field.Name is { } name && _names.Contains(name))
            {
                field.Ignore = true;
            }
        }
    }
}
