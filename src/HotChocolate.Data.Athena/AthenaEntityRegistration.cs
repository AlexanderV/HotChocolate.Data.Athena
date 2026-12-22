using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The table an entity is read from, for <c>AddAthenaEntity&lt;T&gt;</c> when the call names none:
/// <c>[AthenaTable("sales.orders")]</c>, written like the table of <see cref="AthenaTable.Parse"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AthenaTableAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    internal AthenaTable Table => AthenaTable.Parse(Name);
}

/// <summary>
/// The fields <c>AddAthenaEntity&lt;T&gt;</c> puts on the query type.
/// </summary>
[Flags]
public enum AthenaEntityFields
{
    None = 0,

    /// <summary><c>orders(where, order, skip, take, distinct)</c>: a list.</summary>
    List = 1,

    /// <summary><c>ordersPage(where, order, skip, take)</c>: <c>items</c>, <c>pageInfo</c>, <c>totalCount</c>.</summary>
    Page = 2,

    /// <summary><c>ordersConnection(where, order, first, after, last, before)</c>: keyset pagination by the key of the entity.</summary>
    Connection = 4,

    /// <summary><c>ordersAggregate(where, groupBy, …)</c>: the aggregation of the table.</summary>
    Aggregate = 8,

    /// <summary><c>order(id)</c>: one row by the key of the entity; needs <see cref="AthenaEntityOptions.SingularName"/>.</summary>
    ByKey = 16,

    /// <summary>
    /// <c>ordersAggregateConnection(where, groupBy, …, first, after)</c>: the groups of the aggregation in pages with cursors
    /// (MIX-04). It is not in <see cref="All"/>: it is another field for every entity, so it is asked for by name.
    /// </summary>
    AggregateConnection = 32,

    /// <summary>The fields an entity has when it is not told which: the aggregate connection has to be asked for.</summary>
    All = List | Page | Connection | Aggregate | ByKey
}

/// <summary>
/// What <c>AddAthenaEntity&lt;T&gt;</c> generates and how the generated fields are limited.
/// </summary>
public sealed class AthenaEntityOptions
{
    private AthenaEntityFields? _fields;

    /// <summary>
    /// The name of the field that reads one row by the key of the entity (<c>order(id: …)</c>). Without it
    /// there is no such field.
    /// </summary>
    public string? SingularName { get; set; }

    /// <summary>
    /// The fields to generate. Without a value everything the entity supports is generated: the connection and
    /// the field by key need a key (<see cref="AthenaKeyAttribute"/> or <c>Id</c>), the field by key a
    /// <see cref="SingularName"/>. A field named here that the entity cannot have is an error.
    /// </summary>
    public AthenaEntityFields Fields
    {
        get => _fields ?? AthenaEntityFields.All;
        set => _fields = value;
    }

    internal bool FieldsAreDefault => _fields is null;

    /// <summary>
    /// The arguments of the list (<c>skip</c>, <c>take</c>, <c>distinct</c>, <c>asOf</c>, <c>asOfVersion</c>,
    /// <c>sample</c>); the page and the connection have the same ones but the paging pair, which they bring along.
    /// What the client may do with them is <see cref="AthenaOptions.Arguments"/> and the settings of the entity.
    /// </summary>
    public AthenaArguments Arguments { get; set; } = AthenaArguments.Paging | AthenaArguments.Distinct;

    /// <summary>The fields have the <c>where</c> argument.</summary>
    public bool Filtering { get; set; } = true;

    /// <summary>
    /// The <c>where</c> of the list, the page and the connection cannot be left out and has to restrict the required partition
    /// columns (GQL-12), see <see cref="AthenaRequiredFilterInputType{T}"/>. Off by default.
    /// </summary>
    public bool RequiredFiltering { get; set; }

    /// <summary>The fields have the <c>order</c> argument.</summary>
    public bool Sorting { get; set; } = true;

    /// <summary>The page and the connection can be asked for <c>totalCount</c>.</summary>
    public bool TotalCount { get; set; } = true;

    /// <summary>The connection has <c>last</c> and <c>before</c>.</summary>
    public bool BackwardPaging { get; set; } = true;

    /// <summary>The description of the generated fields.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// The metadata tables of an Iceberg table to read as fields: <c>ordersSnapshots</c>, <c>ordersHistory</c>, … They show the
    /// versions, the manifests and the files of the table, and the paths of its files: leave out what clients do not need. Each
    /// is a list with <c>where</c>, <c>order</c>, <c>skip</c> and <c>take</c>; the rows are those of the types
    /// <see cref="AthenaIcebergSnapshot"/> and the others, whose permissions, masks and limits are the ones of their own.
    /// </summary>
    public AthenaIcebergMetadata IcebergMetadata { get; set; }

    /// <summary>
    /// Sets the settings of the entity, the same as <c>ConfigureAthenaEntity&lt;T&gt;</c>: limits, timeouts, the
    /// policy of the arguments. They apply to every generated field.
    /// </summary>
    public Action<AthenaSettings>? Settings { get; set; }

    /// <summary>What the aggregation field allows, see <see cref="AthenaAggregationSettings"/>.</summary>
    public Action<AthenaAggregationSettings>? Aggregation { get; set; }
}

internal sealed record AthenaEntityRegistration(
    Type EntityType,
    string Name,
    AthenaTable Table,
    AthenaEntityOptions Options,
    AthenaEntityFields Fields)
{
    public string PageName => Name + "Page";

    public string ConnectionName => Name + "Connection";

    public string AggregateName => Name + "Aggregate";

    public string AggregateConnectionName => Name + "AggregateConnection";

    public IEnumerable<string> FieldNames
    {
        get
        {
            foreach (var kind in AthenaIcebergFields.Kinds.Where(k => Options.IcebergMetadata.HasFlag(k)))
            {
                yield return Name + kind;
            }

            if (Fields.HasFlag(AthenaEntityFields.List))
            {
                yield return Name;
            }

            if (Fields.HasFlag(AthenaEntityFields.Page))
            {
                yield return PageName;
            }

            if (Fields.HasFlag(AthenaEntityFields.Connection))
            {
                yield return ConnectionName;
            }

            if (Fields.HasFlag(AthenaEntityFields.Aggregate))
            {
                yield return AggregateName;
            }

            if (Fields.HasFlag(AthenaEntityFields.AggregateConnection))
            {
                yield return AggregateConnectionName;
            }

            if (Fields.HasFlag(AthenaEntityFields.ByKey))
            {
                yield return Options.SingularName!;
            }
        }
    }

    public static AthenaEntityRegistration Create(Type entityType, string name, AthenaTable? table, AthenaEntityOptions options)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("The name of the field must not be empty.", nameof(name));
        }

        var resolved = table
            ?? entityType.GetCustomAttribute<AthenaTableAttribute>()?.Table
            ?? throw new ArgumentException(
                $"`{entityType.Name}` has no table: pass it to AddAthenaEntity or put [AthenaTable(\"database.table\")] on the class.",
                nameof(table));

        var fields = options.Fields;
        var keys = AthenaEntityMap.For(entityType).Keys;
        var explicitly = !options.FieldsAreDefault;

        if (fields == AthenaEntityFields.None && options.IcebergMetadata == AthenaIcebergMetadata.None)
        {
            throw new ArgumentException($"AddAthenaEntity<{entityType.Name}>(\"{name}\") would generate no field.", nameof(options));
        }

        if (fields.HasFlag(AthenaEntityFields.ByKey) && options.SingularName is null)
        {
            if (explicitly)
            {
                throw new ArgumentException(
                    $"The field by key of `{entityType.Name}` needs a name: set AthenaEntityOptions.SingularName.",
                    nameof(options));
            }

            fields &= ~AthenaEntityFields.ByKey;
        }

        if (keys.Count == 0)
        {
            var needKey = fields & (AthenaEntityFields.Connection | AthenaEntityFields.ByKey);

            if (needKey != AthenaEntityFields.None && explicitly)
            {
                throw new InvalidOperationException(
                    $"`{entityType.Name}` has no key for {needKey}: mark a property with [AthenaKey] or name it `Id`.");
            }

            fields &= ~needKey;
        }
        else if (keys.Count > 1 && fields.HasFlag(AthenaEntityFields.ByKey))
        {
            // The field by key has one argument: a composite key has no such field.
            if (explicitly)
            {
                throw new InvalidOperationException(
                    $"`{entityType.Name}` has a composite key ({string.Join(", ", keys.Select(k => k.Property.Name))}): the field by key reads a row by one column, so {nameof(AthenaEntityFields.ByKey)} is not possible. "
                    + "The pages follow the key all the same.");
            }

            fields &= ~AthenaEntityFields.ByKey;
        }

        if (fields == AthenaEntityFields.None && options.IcebergMetadata == AthenaIcebergMetadata.None)
        {
            throw new ArgumentException($"AddAthenaEntity<{entityType.Name}>(\"{name}\") would generate no field.", nameof(options));
        }

        return new AthenaEntityRegistration(entityType, name, resolved, options, fields);
    }
}

internal static class AthenaEntityFieldBuilder
{
    public static void Configure<T>(IObjectTypeDescriptor descriptor, AthenaEntityRegistration registration)
        where T : class
    {
        var options = registration.Options;
        var table = registration.Table;
        var fields = registration.Fields;

        if (fields.HasFlag(AthenaEntityFields.List))
        {
            var field = descriptor.Field(registration.Name).Description(options.Description);
            AthenaFieldBuilder.Apply<T>(field, FieldOptions(options, AthenaFieldKind.List), table);
        }

        if (fields.HasFlag(AthenaEntityFields.Page))
        {
            var field = descriptor.Field(registration.PageName).Description(options.Description);
            AthenaFieldBuilder.Apply<T>(field, FieldOptions(options, AthenaFieldKind.Page), table);
        }

        if (fields.HasFlag(AthenaEntityFields.Connection))
        {
            var field = descriptor.Field(registration.ConnectionName).Description(options.Description);
            AthenaFieldBuilder.Apply<T>(field, FieldOptions(options, AthenaFieldKind.Connection), table);
        }

        if (fields.HasFlag(AthenaEntityFields.Aggregate))
        {
            var field = descriptor.Field(registration.AggregateName).Description(options.Description);

            field.UseAthenaAggregation<T>(settings =>
            {
                settings.RequiredFiltering = options.RequiredFiltering;
                settings.FullScan = options.Arguments.HasFlag(AthenaArguments.FullScan);
                options.Aggregation?.Invoke(settings);
            });
            field.Resolve(async context => await context.AthenaAggregation<T>(table).ExecuteAsync(context.RequestAborted));
            field.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), table));
        }

        if (fields.HasFlag(AthenaEntityFields.AggregateConnection))
        {
            var field = descriptor.Field(registration.AggregateConnectionName).Description(options.Description);

            field.UseAthenaAggregation<T>(settings =>
            {
                settings.RequiredFiltering = options.RequiredFiltering;
                settings.FullScan = options.Arguments.HasFlag(AthenaArguments.FullScan);
                options.Aggregation?.Invoke(settings);
                settings.Connection = true;
            });
            field.Resolve(async context => await context.AthenaAggregation<T>(table).ToConnectionAsync(context, context.RequestAborted));
            field.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), table));
        }

        if (fields.HasFlag(AthenaEntityFields.ByKey))
        {
            ConfigureByKey<T>(descriptor, registration);
        }

        AthenaIcebergFields.Configure(descriptor, registration);
    }

    private static AthenaFieldOptions FieldOptions(AthenaEntityOptions options, AthenaFieldKind kind)
        => new()
        {
            Kind = kind,
            Arguments = options.Arguments,
            Filtering = options.Filtering,
            RequiredFiltering = options.RequiredFiltering,
            Sorting = options.Sorting,
            TotalCount = options.TotalCount,
            BackwardPaging = options.BackwardPaging
        };

    private static void ConfigureByKey<T>(IObjectTypeDescriptor descriptor, AthenaEntityRegistration registration)
        where T : class
    {
        var key = AthenaEntityMap.For<T>().Key!;
        var argument = char.ToLowerInvariant(key.Property.Name[0]) + key.Property.Name[1..];
        var table = registration.Table;

        var field = descriptor.Field(registration.Options.SingularName!)
            .Description(registration.Options.Description)
            .Type(AthenaFieldBuilder.SchemaTypeOf(typeof(T)))
            .Argument(argument, a => a.Type(KeyType(key.Property.PropertyType)).Description("The key of the row."));

        field.Resolve(async context =>
        {
            // The key is a condition the client chose: the user needs the right to filter by it.
            var guard = AthenaResolverContextExtensions.CreateGuard(context, typeof(T));
            guard.Demand(key, AthenaColumnUsage.Filter);

            var value = context.ArgumentValue<object?>(argument);

            // The fields of the request that ask for another key of the same columns are read together (HC-08).
            return await AthenaByKey.ReadAsync(context, context.AthenaQuery<T>(table), guard.Mask(key), value!, context.RequestAborted);
        });
        field.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), table));
    }

    // The key is never null. A value type is not null by itself; a string needs the mark.
    private static Type KeyType(Type type)
        => type.IsValueType && Nullable.GetUnderlyingType(type) is null
            ? type
            : typeof(NonNullType<>).MakeGenericType(typeof(StringType));

    // A type extension named Query does nothing when the query type of the schema has another name.
    public static void Verify(HotChocolate.ISchemaDefinition schema, AthenaEntityRegistration registration)
    {
        var query = schema.QueryType;
        var missing = registration.FieldNames.Where(name => !query.Fields.ContainsName(name)).ToArray();

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"AddAthenaEntity<{registration.EntityType.Name}>(\"{registration.Name}\") did not add {string.Join(", ", missing)} "
                + $"to the query type, which is named `{query.Name}`: the fields go to the type named `Query`. "
                + "Name your query type so: AddQueryType(d => d.Name(OperationTypeNames.Query)), or [GraphQLName(\"Query\")] on its class.");
        }
    }
}
