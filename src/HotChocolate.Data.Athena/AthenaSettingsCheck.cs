using System.Globalization;
using System.Reflection;
using HotChocolate.Data.Filters;
using HotChocolate.Execution;
using HotChocolate.Execution.Options;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What happens when the settings of the gateway do not fit those of Hot Chocolate, see
/// <see cref="AthenaOptions.SettingsCheck"/>. The check runs when <c>AddAthenaSettingsCheck()</c> is called.
/// </summary>
public sealed class AthenaSettingsCheckOptions
{
    /// <summary>
    /// <see cref="AthenaStartupCheckMode.Warn"/> by default: the findings go to the log and the schema starts.
    /// <see cref="AthenaStartupCheckMode.Fail"/> does not create the executor of the schema.
    /// </summary>
    public AthenaStartupCheckMode Mode { get; set; } = AthenaStartupCheckMode.Warn;
}

/// <summary>
/// Compares the settings of Hot Chocolate with those of the gateway: the timeout of a request with the
/// timeouts of a statement, the page size of a field with <see cref="AthenaOptions.MaxLimit"/>, and the keys of
/// <see cref="AthenaOptions.Fields"/> with the fields of the schema. Calls nothing.
/// </summary>
public sealed class AthenaSettingsChecker(IOptions<AthenaOptions> options)
{
    private readonly AthenaOptions _options = options.Value;

    /// <summary>
    /// Returns what does not fit, one sentence per finding; nothing when the settings agree.
    /// </summary>
    public IReadOnlyList<string> Check(ISchemaDefinition schema)
    {
        var findings = new List<string>();
        var fields = schema.Types
            .OfType<ObjectType>()
            .Where(type => !type.Name.StartsWith("__", StringComparison.Ordinal))
            .SelectMany(type => type.Fields.Select(field => new SchemaField(type.Name, field)))
            .ToArray();

        if (schema.Services.GetService<IRequestTimeoutOptionsAccessor>()?.ExecutionTimeout is { } execution)
        {
            CheckTimeouts(execution, fields, findings);
        }

        CheckPageSizes(fields, findings);
        CheckFieldKeys(fields, findings);
        CheckFilterOperators(schema, findings);

        return findings.Distinct(StringComparer.Ordinal).ToArray();
    }

    // A name with a typo switches nothing: it is in no filter type of the schema.
    private void CheckFilterOperators(ISchemaDefinition schema, List<string> findings)
    {
        var names = schema.Types
            .OfType<InputObjectType>()
            .Where(type => type is IFilterInputType)
            .SelectMany(type => type.Fields.Select(field => field.Name))
            .ToHashSet(StringComparer.Ordinal);

        if (names.Count == 0)
        {
            return;
        }

        var layers = new List<(string Where, IEnumerable<string> Names)> { ("`AthenaOptions.FilterOperators`", _options.FilterOperators.Keys) };
        layers.AddRange(_options.Entities.Select(l => ($"`AthenaOptions.Entities[{l.Key}].FilterOperators`", (IEnumerable<string>)l.Value.FilterOperators.Keys)));
        layers.AddRange(_options.Fields.Select(l => ($"`AthenaOptions.Fields[{l.Key}].FilterOperators`", (IEnumerable<string>)l.Value.FilterOperators.Keys)));
        layers.AddRange(_options.Operations.Select(l => ($"`AthenaOptions.Operations[{l.Key}].Query.FilterOperators`", (IEnumerable<string>)l.Value.Query.FilterOperators.Keys)));

        foreach (var (where, operators) in layers)
        {
            foreach (var name in operators.Where(name => !names.Contains(name)))
            {
                findings.Add(
                    $"{where} names `{name}`, which is no operator of any filter type of the schema: nothing is switched. "
                    + "The name is the one the schema has (`matches`, `icontains`, `some`); an operator that AddAthenaFiltering(disabledOperators) removed is not in the schema.");
            }
        }
    }

    // A key with a typo changes nothing, without a word.
    private void CheckFieldKeys(SchemaField[] fields, List<string> findings)
    {
        var keys = fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var key in _options.Fields.Keys.Where(key => !keys.Contains(key)))
        {
            findings.Add(
                $"`AthenaOptions.Fields[{key}]` names no field of the schema, its settings apply nowhere. "
                + "The key is the name of the GraphQL type and of the field: `Query.orders`.");
        }
    }

    // Every layer on its own, judged by the timeouts it sets itself: the layers are not put on top of each other.
    private void CheckTimeouts(TimeSpan execution, SchemaField[] fields, List<string> findings)
    {
        CheckTimeouts(execution, "`AthenaOptions`", _options.QueryTimeout, _options.TotalTimeout, findings);

        foreach (var (key, layer) in _options.Entities)
        {
            CheckTimeouts(execution, $"`AthenaOptions.Entities[{key}]`", layer.QueryTimeout, layer.TotalTimeout, findings);
        }

        foreach (var (key, layer) in _options.Fields)
        {
            CheckTimeouts(execution, $"`AthenaOptions.Fields[{key}]`", layer.QueryTimeout, layer.TotalTimeout, findings);
        }

        foreach (var field in fields)
        {
            if (field.Member?.GetCustomAttribute<AthenaSettingsAttribute>()?.Settings is { } onField)
            {
                CheckTimeouts(execution, $"`[AthenaSettings]` on `{field.Key}`", onField.QueryTimeout, onField.TotalTimeout, findings);
            }

            if (field.Entity?.GetCustomAttribute<AthenaSettingsAttribute>()?.Settings is { } onEntity)
            {
                CheckTimeouts(execution, $"`[AthenaSettings]` on `{field.Entity.Name}`", onEntity.QueryTimeout, onEntity.TotalTimeout, findings);
            }
        }
    }

    private static void CheckTimeouts(TimeSpan execution, string where, TimeSpan? query, TimeSpan? total, List<string> findings)
    {
        var limits = new List<string>(2);

        if (query is { } queryTimeout && queryTimeout > execution)
        {
            limits.Add($"QueryTimeout ({Format(queryTimeout)})");
        }

        if (total is { } totalTimeout && totalTimeout != Timeout.InfiniteTimeSpan && totalTimeout > execution)
        {
            limits.Add($"TotalTimeout ({Format(totalTimeout)})");
        }

        if (limits.Count > 0)
        {
            findings.Add(
                $"Hot Chocolate cancels a request after {Format(execution)} (ExecutionTimeout), but {where} lets an Athena "
                + $"statement run for {string.Join(" and ", limits)}: the request ends first with the timeout error of "
                + "Hot Chocolate and the limit of the gateway never fires. Raise ExecutionTimeout (ModifyRequestOptions) "
                + "or lower the timeout of the gateway.");
        }
    }

    private void CheckPageSizes(SchemaField[] fields, List<string> findings)
    {
        foreach (var field in fields)
        {
            if (field.Field.Features.Get<PagingOptions>() is not { } paging)
            {
                continue;
            }

            var effective = AthenaSettings.Resolve(_options, field.Entity ?? typeof(object), field.Key, field.Member);

            if (paging.MaxPageSize > effective.MaxLimit)
            {
                var outcome = effective.TakeOverLimit == AthenaLimitHandling.Refuse
                    ? $"is refused with {AthenaErrorCodes.LimitTooLarge}"
                    : $"gets {effective.MaxLimit} rows and `hasNextPage: true`";

                findings.Add(
                    $"The field `{field.Key}` accepts pages of up to {paging.MaxPageSize} rows (MaxPageSize of Hot Chocolate), "
                    + $"but the gateway returns at most {effective.MaxLimit} rows per query (MaxLimit): a client that asks for more "
                    + $"{outcome}. Lower MaxPageSize or raise MaxLimit.");
            }
        }
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    private sealed record SchemaField(string TypeName, ObjectField Field)
    {
        public string Key { get; } = $"{TypeName}.{Field.Name}";

        // The field of a type extension has its method in ResolverMember only.
        public MemberInfo? Member { get; } = Field.ResolverMember ?? Field.Member;

        public Type? Entity { get; } = EntityOf(Field.ResolverMember ?? Field.Member);

        // The entity is what the resolver returns, wrapped in a task, an executable, a connection or a list.
        private static Type? EntityOf(MemberInfo? member)
        {
            var type = member switch
            {
                MethodInfo method => method.ReturnType,
                PropertyInfo property => property.PropertyType,
                _ => null
            };

            while (type is { IsGenericType: true }
                && (type.GetGenericTypeDefinition() == typeof(Task<>) || type.GetGenericTypeDefinition() == typeof(ValueTask<>)))
            {
                type = type.GetGenericArguments()[0];
            }

            return type switch
            {
                null => null,
                { IsArray: true } => type.GetElementType(),
                { IsGenericType: true } when type.GetGenericArguments() is [var only] => only,
                _ => null
            };
        }
    }
}

internal static class AthenaSettingsCheckRunner
{
    public static void Run(ISchemaDefinition schema)
    {
        // The options live in the services of the application, not in those of the schema.
        var services = schema.Services.GetService<IRootServiceProviderAccessor>()?.ServiceProvider;

        if (services?.GetService<IOptions<AthenaOptions>>() is not { } options
            || options.Value.SettingsCheck.Mode == AthenaStartupCheckMode.Off)
        {
            return;
        }

        var findings = new AthenaSettingsChecker(options).Check(schema);

        if (findings.Count == 0)
        {
            return;
        }

        if (options.Value.SettingsCheck.Mode == AthenaStartupCheckMode.Fail)
        {
            throw new InvalidOperationException(
                "The Athena settings check failed:" + Environment.NewLine + string.Join(Environment.NewLine, findings));
        }

        var logger = services.GetService<ILogger<AthenaSettingsChecker>>();

        foreach (var finding in findings)
        {
            logger?.LogWarning("Athena settings check of the schema {Schema}: {Finding}", schema.Name, finding);
        }
    }
}
