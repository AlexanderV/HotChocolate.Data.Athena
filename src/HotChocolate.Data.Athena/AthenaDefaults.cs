using System.Collections.Concurrent;
using System.Reflection;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What <c>AddAthenaDefaults()</c> puts on the fields it takes (HC-03): the arguments, the filter and the order of
/// <see cref="AthenaFieldOptions"/>, always for a list; a page or a connection is made by
/// <see cref="AthenaFieldExtensions.UseAthena{T}(IObjectFieldDescriptor, Action{AthenaFieldOptions}?)"/>
/// or <c>AddAthenaEntity&lt;T&gt;</c>.
/// </summary>
public sealed class AthenaDefaultsOptions
{
    internal HashSet<Type> Entities { get; } = [];

    internal Dictionary<string, Type> SchemaTypes { get; } = new(StringComparer.Ordinal);

    internal List<Action<IRequestExecutorBuilder>> Bindings { get; } = [];

    /// <inheritdoc cref="AthenaFieldOptions.Arguments"/>
    public AthenaArguments Arguments { get; set; } = AthenaArguments.Paging | AthenaArguments.Distinct;

    /// <inheritdoc cref="AthenaFieldOptions.Filtering"/>
    public bool Filtering { get; set; } = true;

    /// <inheritdoc cref="AthenaFieldOptions.RequiredFiltering"/>
    public bool RequiredFiltering { get; set; }

    /// <inheritdoc cref="AthenaFieldOptions.Sorting"/>
    public bool Sorting { get; set; } = true;

    /// <summary>
    /// Declares <typeparamref name="T"/> an entity of Athena, so that the fields that return an
    /// <c>IExecutable&lt;T&gt;</c> get the defaults. A class with <see cref="AthenaTableAttribute"/> is one without it.
    /// With <paramref name="schemaName"/> the type of a document (schema-first) of that name is bound to <typeparamref name="T"/>,
    /// as <c>BindRuntimeType&lt;T&gt;(name)</c> does: the library needs the class to build the filter and the order of the
    /// fields with <see cref="AthenaTableDirective"/>.
    /// </summary>
    /// <param name="schemaName">The name of the type in the document.</param>
    public AthenaDefaultsOptions Entity<T>(string? schemaName = null)
        where T : class
    {
        Entities.Add(typeof(T));

        if (schemaName is not null)
        {
            SchemaTypes[schemaName] = typeof(T);
            Bindings.Add(builder => builder.BindRuntimeType<T>(schemaName));
        }

        return this;
    }

    internal AthenaFieldOptions ToFieldOptions()
        => new()
        {
            Kind = AthenaFieldKind.List,
            Arguments = Arguments,
            Filtering = Filtering,
            RequiredFiltering = RequiredFiltering,
            Sorting = Sorting
        };
}

/// <summary>
/// The directive <c>@athenaTable(name: "sales.orders")</c> of a field in a document (schema-first, HC-03): the field is a list
/// of an Athena entity that the library resolves from that table and gives the arguments of
/// <see cref="AthenaDefaultsOptions"/>. The type of the field has to be bound to its class with
/// <see cref="AthenaDefaultsOptions.Entity{T}"/>. The directive is not part of the schema clients see: its definition is
/// internal and its use is removed, so the name of the table never reaches introspection or the printed schema.
/// </summary>
public static class AthenaTableDirective
{
    /// <summary>The name of the directive.</summary>
    public const string Name = "athenaTable";

    /// <summary>The argument with the name of the table.</summary>
    public const string TableArgument = "name";
}

internal sealed class AthenaTableDirectiveType : DirectiveType
{
    protected override void Configure(IDirectiveTypeDescriptor descriptor)
    {
        descriptor.Name(AthenaTableDirective.Name);
        descriptor.Description("Reads the list from an Athena table. The library resolves the field and gives it where, order and paging.");
        descriptor.Location(Types.DirectiveLocation.FieldDefinition);
        descriptor.Argument(AthenaTableDirective.TableArgument).Type<NonNullType<StringType>>().Description("The table: `table`, `database.table` or `catalog.database.table`.");
        descriptor.Extend().Configuration.IsPublic = false;
    }
}

/// <summary>The generic calls of the field builder for an entity known only at run time.</summary>
internal sealed class AthenaEntityOps(
    Type entity,
    Action<IObjectFieldDescriptor, AthenaFieldOptions> apply,
    Action<IObjectFieldDescriptor, AthenaTable> resolveList)
{
    private static readonly ConcurrentDictionary<Type, AthenaEntityOps> s_cache = new();

    public Type Entity { get; } = entity;

    public void Apply(IObjectFieldDescriptor field, AthenaFieldOptions options) => apply(field, options);

    public void ResolveList(IObjectFieldDescriptor field, AthenaTable table) => resolveList(field, table);

    public static AthenaEntityOps For(Type entity)
        => s_cache.GetOrAdd(entity, type => (AthenaEntityOps)typeof(AthenaEntityOps)
            .GetMethod(nameof(Create), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type)
            .Invoke(null, null)!);

    private static AthenaEntityOps Create<T>()
        where T : class
        => new(
            typeof(T),
            (field, options) => AthenaFieldBuilder.Apply<T>(field, options, null),
            (field, table) => AthenaFieldBuilder.Resolve<T>(field, AthenaFieldKind.List, table));
}

/// <summary>
/// Gives the fields of Athena what the attributes <c>[UseAthenaArguments]</c>, <c>[UseFiltering]</c> and <c>[UseSorting]</c>
/// give a field written by hand (HC-03): the fields that return an <c>IExecutable&lt;T&gt;</c> of an entity of Athena, and
/// the fields of a document with <see cref="AthenaTableDirective"/>. A field that has any of those already, or was made by
/// <c>UseAthena</c> or <c>AddAthenaEntity</c>, is left as its author made it.
/// </summary>
internal sealed class AthenaDefaultsInterceptor(AthenaDefaultsOptions options) : TypeInterceptor
{
    private static readonly string[] s_ownArguments = ["skip", "take", "distinct", "first", "last", "after", "before", "where", "order"];

    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not ObjectTypeConfiguration type)
        {
            return;
        }

        for (var i = 0; i < type.Fields.Count; i++)
        {
            var field = type.Fields[i];

            if (field.Features.Get<AthenaFieldShape>() is not null)
            {
                continue;
            }

            if (TableOf(field) is { } table)
            {
                type.Fields[i] = ForDocument(discoveryContext, type, field, table);
            }
            else if (EntityOf(field) is { } entity && !IsShaped(field))
            {
                type.Fields[i] = Shape(discoveryContext, field, AthenaEntityOps.For(entity), null);
            }
        }
    }

    private ObjectFieldConfiguration ForDocument(
        ITypeDiscoveryContext context,
        ObjectTypeConfiguration type,
        ObjectFieldConfiguration field,
        (DirectiveConfiguration Directive, AthenaTable Table) table)
    {
        var name = ListElementOf(field.Type);

        if (name is null)
        {
            throw Error($"`{type.Name}.{field.Name}` has @{AthenaTableDirective.Name}, which reads a list: its type has to be a list, `[Type!]!`.");
        }

        if (!options.SchemaTypes.TryGetValue(name, out var entity))
        {
            throw Error(
                $"`{type.Name}.{field.Name}` has @{AthenaTableDirective.Name}, and the type `{name}` has no class: "
                + $"declare it with AddAthenaDefaults(o => o.Entity<YourClass>(\"{name}\")).");
        }

        // The directive is the library's own: the table is no business of the clients that read the schema.
        field.Directives.Remove(table.Directive);

        return Shape(context, field, AthenaEntityOps.For(entity), table.Table);
    }

    private ObjectFieldConfiguration Shape(
        ITypeDiscoveryContext context,
        ObjectFieldConfiguration field,
        AthenaEntityOps ops,
        AthenaTable? table)
    {
        var descriptor = ObjectFieldDescriptor.From(context.DescriptorContext, field);
        var fieldOptions = options.ToFieldOptions();

        ops.Apply(descriptor, fieldOptions);

        if (table is { } source)
        {
            ops.ResolveList(descriptor, source);

            // The table is in the document only, and the weights of the cost analysis want it (HC-04).
            descriptor.Extend().Configuration.Features.Set(new AthenaFieldShape(ops.Entity, source));
        }

        var shaped = descriptor.CreateConfiguration();

        // The interceptor of the partition contract has seen the type before these arguments existed.
        if (fieldOptions.RequiredFiltering)
        {
            foreach (var argument in shaped.Arguments)
            {
                AthenaPartitionContract.RequireArgument(context.TypeInspector, argument);
            }
        }

        return shaped;
    }

    // The entity of a field that returns an executable (or a task of one), when it is an entity of Athena.
    private Type? EntityOf(ObjectFieldConfiguration field)
    {
        var entity = ExecutableEntityOf(field);

        return entity is { IsClass: true } && (options.Entities.Contains(entity) || entity.IsDefined(typeof(AthenaTableAttribute), inherit: true))
            ? entity
            : null;
    }

    // `T` of the `IExecutable<T>` a field returns, also as the result of a task.
    internal static Type? ExecutableEntityOf(ObjectFieldConfiguration field)
    {
        var result = field.ResultType ?? (field.ResolverMember ?? field.Member) switch
        {
            MethodInfo method => method.ReturnType,
            PropertyInfo property => property.PropertyType,
            _ => null
        };

        while (result is { IsGenericType: true } && (result.GetGenericTypeDefinition() == typeof(Task<>) || result.GetGenericTypeDefinition() == typeof(ValueTask<>)))
        {
            result = result.GetGenericArguments()[0];
        }

        var executable = result is null
            ? null
            : new[] { result }.Concat(result.GetInterfaces()).FirstOrDefault(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IExecutable<>));

        return executable?.GetGenericArguments()[0];
    }

    // The field has the filter, the order or the arguments of the library, or the paging of Hot Chocolate: the author shaped it.
    private static bool IsShaped(ObjectFieldConfiguration field)
        => field.Arguments.Any(argument =>
            s_ownArguments.Contains(argument.Name)
            || argument.Type is ExtendedTypeReference { Type.Type: { } clr }
                && (typeof(IFilterInputType).IsAssignableFrom(clr) || typeof(ISortInputType).IsAssignableFrom(clr)));

    private static (DirectiveConfiguration Directive, AthenaTable Table)? TableOf(ObjectFieldConfiguration field)
    {
        foreach (var directive in field.Directives)
        {
            if (directive.Value is DirectiveNode { Name.Value: AthenaTableDirective.Name } node)
            {
                var name = node.Arguments.FirstOrDefault(a => a.Name.Value == AthenaTableDirective.TableArgument)?.Value as StringValueNode
                    ?? throw Error($"@{AthenaTableDirective.Name} needs the argument `{AthenaTableDirective.TableArgument}`, the table to read.");

                return (directive, AthenaTable.Parse(name.Value));
            }
        }

        return null;
    }

    // [Type!]! → Type; anything else is null.
    private static string? ListElementOf(TypeReference? reference)
    {
        if (reference is not SyntaxTypeReference { Type: { } node })
        {
            return null;
        }

        if (node is NonNullTypeNode nonNull)
        {
            node = nonNull.Type;
        }

        if (node is not ListTypeNode list)
        {
            return null;
        }

        var element = list.Type is NonNullTypeNode inner ? inner.Type : list.Type;

        return element is NamedTypeNode named ? named.Name.Value : null;
    }

    private static SchemaException Error(string message)
        => new(SchemaErrorBuilder.New().SetMessage(message).Build());
}
