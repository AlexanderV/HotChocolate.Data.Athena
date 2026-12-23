using System.Reflection;
using System.Runtime.CompilerServices;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Turns a field into an aggregation over <typeparamref name="T"/> that the client shapes with the
/// arguments <c>where</c>, <c>groupBy</c>, <c>timeBuckets</c>, <c>having</c>, <c>order</c>, <c>grouping</c>,
/// <c>skip</c> and <c>take</c>. The properties say what the client may use; the rest is not in the schema.
/// The resolver returns <c>context.AthenaAggregation&lt;T&gt;(table).ExecuteAsync()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class UseAthenaAggregationAttribute<T> : ObjectFieldDescriptorAttribute where T : class
{
    private readonly AthenaAggregationSettings _settings = new();

    /// <inheritdoc cref="AthenaAggregationSettings.Name"/>
    public string? Name
    {
        get => _settings.Name;
        set => _settings.Name = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.Functions"/>
    public AthenaAggregateFunctions Functions
    {
        get => _settings.Functions;
        set => _settings.Functions = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.GroupByFields"/>
    public string[]? GroupByFields
    {
        get => _settings.GroupByFields;
        set => _settings.GroupByFields = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.AggregateFields"/>
    public string[]? AggregateFields
    {
        get => _settings.AggregateFields;
        set => _settings.AggregateFields = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.Groupings"/>
    public AthenaGroupings Groupings
    {
        get => _settings.Groupings;
        set => _settings.Groupings = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.FullScan"/>
    public bool FullScan
    {
        get => _settings.FullScan;
        set => _settings.FullScan = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.RequiredFiltering"/>
    public bool RequiredFiltering
    {
        get => _settings.RequiredFiltering;
        set => _settings.RequiredFiltering = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxGroupKeys"/>
    public int MaxGroupKeys
    {
        get => _settings.MaxGroupKeys;
        set => _settings.MaxGroupKeys = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.DefaultGroupBy"/>
    public string[]? DefaultGroupBy
    {
        get => _settings.DefaultGroupBy;
        set => _settings.DefaultGroupBy = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.TimeUnits"/>
    public AthenaTimeUnits TimeUnits
    {
        get => _settings.TimeUnits;
        set => _settings.TimeUnits = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.TimeZones"/>
    public string[]? TimeZones
    {
        get => _settings.TimeZones;
        set => _settings.TimeZones = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.DefaultTimeZone"/>
    public string? DefaultTimeZone
    {
        get => _settings.DefaultTimeZone;
        set => _settings.DefaultTimeZone = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxGroupingSets"/>
    public int MaxGroupingSets
    {
        get => _settings.MaxGroupingSets;
        set => _settings.MaxGroupingSets = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxCollected"/>
    public int MaxCollected
    {
        get => _settings.MaxCollected;
        set => _settings.MaxCollected = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxBuckets"/>
    public int MaxBuckets
    {
        get => _settings.MaxBuckets;
        set => _settings.MaxBuckets = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.ValueBuckets"/>
    public bool ValueBuckets
    {
        get => _settings.ValueBuckets;
        set => _settings.ValueBuckets = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.FieldFilters"/>
    public bool FieldFilters
    {
        get => _settings.FieldFilters;
        set => _settings.FieldFilters = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxFieldFilters"/>
    public int MaxFieldFilters
    {
        get => _settings.MaxFieldFilters;
        set => _settings.MaxFieldFilters = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.Connection"/>
    public bool Connection
    {
        get => _settings.Connection;
        set => _settings.Connection = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.Relations"/>
    public bool Relations
    {
        get => _settings.Relations;
        set => _settings.Relations = value;
    }

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
        => AthenaAggregationField.Configure<T>(descriptor, context, _settings);
}

public static class AthenaAggregationFieldExtensions
{
    /// <summary>
    /// Turns the field into an aggregation over <typeparamref name="T"/>, see
    /// <see cref="UseAthenaAggregationAttribute{T}"/>. The resolver returns
    /// <c>context.AthenaAggregation&lt;T&gt;(table).ExecuteAsync()</c>.
    /// </summary>
    public static IObjectFieldDescriptor UseAthenaAggregation<T>(
        this IObjectFieldDescriptor descriptor,
        Action<AthenaAggregationSettings>? configure = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var settings = new AthenaAggregationSettings();
        configure?.Invoke(settings);

        AthenaAggregationField.Configure<T>(descriptor, descriptor.Extend().Context, settings);
        return descriptor;
    }
}

internal static class AthenaAggregationField
{
    public static void Configure<T>(
        IObjectFieldDescriptor descriptor,
        IDescriptorContext context,
        AthenaAggregationSettings settings)
        where T : class
    {
        AthenaAggregationModel model;

        // The table is named by the resolver; the weights of the cost analysis know the entity (HC-04).
        descriptor.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), null));

        try
        {
            model = AthenaAggregationModel.Create(typeof(T), settings);
        }
        catch (ArgumentException ex)
        {
            throw AthenaAggregationTypes.Error($"The aggregation over `{typeof(T).Name}`: {ex.Message}");
        }

        var types = AthenaAggregationTypes.For(context);

        var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

        descriptor.Extend().Configuration.Type = settings.Connection
            ? use.NonNull(types.Connection(model))
            : use.NonNullList(types.Aggregate(model));

        if (model.KeyColumns.Length > 0)
        {
            descriptor.Argument("groupBy", a => a.Extend().Configuration.Type = use.List(types.KeyEnum(model)));
        }

        if (model.HasElements)
        {
            descriptor.Argument("groupByElement", a =>
            {
                a.Description("Groups by the elements of an array: a row is counted once for each of its elements.");
                a.Extend().Configuration.Type = use.Nullable(types.ElementEnum(model));
            });
        }

        // An entity without a date or a time has nothing to put into buckets.
        if (model.HasTimeBuckets)
        {
            descriptor.Argument("timeBuckets", a => a.Extend().Configuration.Type = use.List(types.TimeBucketInput(model)));
        }

        // Only a number can be put into buckets of equal width (AGG-14).
        if (model.HasValueBuckets)
        {
            descriptor.Argument("valueBuckets", a =>
            {
                a.Description("Groups by the number of the bucket of equal width a number falls into: 0 below `low`, 1 to `count` from `low` up to `high`, `count` + 1 from `high` on. The number is `buckets` of the group.");
                a.Extend().Configuration.Type = use.List(types.ValueBucketInput(model));
            });
        }

        if (model.HasFunctions)
        {
            descriptor.Argument("having", a => a.Extend().Configuration.Type = use.List(types.ConditionInput(model)));
        }

        if (model.HasFunctions || model.KeyColumns.Length > 0 || model.HasElements)
        {
            descriptor.Argument("order", a => a.Extend().Configuration.Type = use.List(types.OrderInput(model)));
        }

        // The groups of a page have to be told apart by their keys, a subtotal has none (MIX-04).
        if (model.HasGrouping && !settings.Connection)
        {
            descriptor.Argument("grouping", a => a.Extend().Configuration.Type = use.Nullable(types.GroupingEnum(model)));
        }

        if (model.HasSets && !settings.Connection)
        {
            descriptor.Argument("groupingSets", a =>
            {
                a.Description("Groups by several sets of keys at once, e.g. [[ZONE, SPECIES], [ZONE], []]. An empty set is the total. A key a set does not have is null in its groups.");
                a.Extend().Configuration.Type = use.NestedList(types.KeyEnum(model));
            });
        }

        if (settings.Connection)
        {
            descriptor
                .Argument("first", a => a.Type<IntType>().Description("The number of groups of the page."))
                .Argument("after", a => a.Type<StringType>().Description("The cursor of the group the page follows."));
        }
        else
        {
            descriptor
                .Argument("skip", a => a.Type<IntType>())
                .Argument("take", a => a.Type<IntType>());
        }

        if (settings.FullScan)
        {
            descriptor.Argument(
                AthenaArgumentFields.FullScan,
                a => a.Type<BooleanType>().Description(AthenaArgumentFields.FullScanDescription));
        }

        if (settings.RequiredFiltering)
        {
            descriptor.UseFiltering<AthenaRequiredFilterInputType<T>>();
        }
        else
        {
            descriptor.UseFiltering<T>();
        }

        descriptor.Extend().Configuration.Features.Set(model);
    }

    /// <summary>
    /// The aggregate of the related rows of a parent (MIX-03): the aggregation of <typeparamref name="T"/> without groups, as one
    /// object. The client has no keys to choose: the rows are grouped by the key of the relation, which the resolver does.
    /// </summary>
    public static void ConfigureRelation<T>(
        IObjectFieldDescriptor descriptor,
        IDescriptorContext context,
        AthenaAggregationSettings settings,
        string defaultName,
        AthenaTable table)
        where T : class
    {
        // The table is the one of the relation, the weights of the cost analysis know it (HC-04).
        descriptor.Extend().Configuration.Features.Set(new AthenaFieldShape(typeof(T), table));

        settings.Name ??= defaultName;
        settings.GroupByFields = [];

        AthenaAggregationModel model;

        try
        {
            model = AthenaAggregationModel.Create(typeof(T), settings);
        }
        catch (ArgumentException ex)
        {
            throw AthenaAggregationTypes.Error($"The aggregate of the related `{typeof(T).Name}`: {ex.Message}");
        }

        var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

        // A parent that has no related rows has its counts as 0, so the object is there for each of them.
        descriptor.Extend().Configuration.Type = use.NonNull(AthenaAggregationTypes.For(context).Aggregate(model));
        descriptor.UseFiltering<T>();
        descriptor.Extend().Configuration.Features.Set(model);
    }
}

/// <summary>
/// The types of the aggregation fields of one schema by name: fields that allow the same things share
/// their types, fields that allow different things under one name are an error.
/// </summary>
internal sealed class AthenaAggregationTypes
{
    private static readonly ConditionalWeakTable<IDescriptorContext, AthenaAggregationTypes> s_schemas = new();

    private readonly Dictionary<string, (string Signature, AthenaTypeRef Type)> _types = new(StringComparer.Ordinal);

    public static AthenaAggregationTypes For(IDescriptorContext context) => s_schemas.GetValue(context, _ => new());

    public static SchemaException Error(string message)
        => new(SchemaErrorBuilder.New().SetMessage(message).Build());

    // The resolvers of the fields below are plain delegates: from a typed one the schema would infer a type
    // for the row class and prefer it to the named reference.
    /// <summary>A group of the aggregation, e.g. <c>OrderAggregate</c>.</summary>
    public AthenaTypeRef Aggregate(AthenaAggregationModel model)
        => Get($"{model.Name}Aggregate", model.Signature, name => new ObjectType(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);

            if (model.KeyColumns.Length > 0 || model.HasElements)
            {
                descriptor.Field("keys")
                    .Description("The values of the keys the rows are grouped by, other fields are null.")
                    .Resolve(context => new ValueTask<object?>(context.Parent<AthenaAggregateRow>()))
                    .Extend().Configuration.Type = use.NonNull(Keys(model));
            }

            if (model.Functions.Contains(AthenaAggregateFunction.Count))
            {
                var count = descriptor.Field("count")
                    .Description("The number of rows in the group.")
                    // The scalar bound to long: Long, or BigInt after AddAthenaLongAsString.
                    .Type(typeof(long?))
                    .Resolve(context => context.Parent<AthenaAggregateRow>()
                        .GetValue("count" + AthenaFieldFilters.Suffix(context.Selection, context), typeof(long)));

                AddWhere(model, count);
            }

            if (model.HasValueBuckets)
            {
                descriptor.Field("buckets")
                    .Description("The number of the bucket of `valueBuckets` the rows of the group fall into, null for a column the request does not put into buckets and for the rows without a value.")
                    .Resolve(context => new ValueTask<object?>(context.Parent<AthenaAggregateRow>()))
                    .Extend().Configuration.Type = use.Nullable(Buckets(model));
            }

            if (model.HasGrouping || model.HasSets)
            {
                descriptor.Field("rolledUp")
                    .Description("For each key: true when the key is aggregated away in this row, i.e. the row is a subtotal, false when the row is a group of the key, even when its value is null.")
                    .Resolve(context => new ValueTask<object?>(context.Parent<AthenaAggregateRow>()))
                    .Extend().Configuration.Type = use.Nullable(RolledUp(model));
            }

            foreach (var function in model.ColumnFunctions)
            {
                var field = descriptor.Field(AthenaAggregateSchema.FunctionFieldName(function));

                if (function == AthenaAggregateFunction.ApproxPercentile)
                {
                    field
                        .Description("The value below which the given share of the values of the group lies, computed approximately.")
                        .Argument("percentile", a => a
                            .Type<NonNullType<FloatType>>()
                            .DefaultValue(AthenaAggregateSchema.DefaultPercentile)
                            .Description("Within [0, 1]; 0.5 is the median."))
                        .Resolve(context => new ValueTask<object?>(new AthenaPercentileRow(
                            context.Parent<AthenaAggregateRow>(),
                            context.ArgumentValue<double>("percentile"))));
                }
                else
                {
                    field.Resolve(context => new ValueTask<object?>(context.Parent<AthenaAggregateRow>()));
                }

                field.Extend().Configuration.Type = use.NonNull(Fields(model, function));
            }
        }));

    /// <summary>The pages of the groups (MIX-04), e.g. <c>OrderAggregateConnection</c>.</summary>
    public AthenaTypeRef Connection(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateConnection", model.Signature, name => new ObjectType(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);

            // The page types of Hot Chocolate have totalCountCapped beside totalCount: it is added by the runtime type.
            descriptor.Extend().Configuration.RuntimeType = typeof(Connection<AthenaAggregateRow>);

            descriptor.Field("edges")
                .Description("The groups of the page, each with its cursor.")
                .Resolve(context => new ValueTask<object?>(context.Parent<Connection<AthenaAggregateRow>>().Edges))
                .Extend().Configuration.Type = use.List(Edge(model));

            descriptor.Field("nodes")
                .Description("The groups of the page.")
                .Resolve(context => new ValueTask<object?>(context.Parent<Connection<AthenaAggregateRow>>().Edges.Select(edge => edge.Node).ToArray()))
                .Extend().Configuration.Type = use.List(Aggregate(model));

            descriptor.Field("pageInfo")
                .Type<NonNullType<HotChocolate.Types.Pagination.PageInfoType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<Connection<AthenaAggregateRow>>().Info));

            descriptor.Field("totalCount")
                .Description("The number of the groups the filter leaves, those of the pages before this one included.")
                .Type<NonNullType<IntType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<Connection<AthenaAggregateRow>>().TotalCount));
        }));

    private AthenaTypeRef Edge(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateEdge", model.Signature, name => new ObjectType(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);

            descriptor.Field("cursor")
                .Description("Where the pages go on after this group.")
                .Type<NonNullType<StringType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<IEdge<AthenaAggregateRow>>().Cursor));

            descriptor.Field("node")
                .Resolve(context => new ValueTask<object?>(context.Parent<IEdge<AthenaAggregateRow>>().Node))
                .Extend().Configuration.Type = use.NonNull(Aggregate(model));
        }));

    /// <summary>Whether each key is aggregated away in a row, e.g. <c>OrderAggregateRolledUp</c>.</summary>
    private AthenaTypeRef RolledUp(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateRolledUp", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);

            foreach (var column in model.KeyColumns)
            {
                var alias = AthenaAggregateSchema.GroupingAlias(column);

                descriptor.Field(AthenaAggregateSchema.FieldName(column))
                    .Description("True in a subtotal that does not group by this key, false in a group of it, null when the request does not group by it.")
                    .Type(typeof(bool?))
                    .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, typeof(bool)));
            }
        }));

    /// <summary>The group keys, e.g. <c>OrderAggregateKeys</c>.</summary>
    private AthenaTypeRef Keys(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateKeys", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);

            foreach (var column in model.KeyColumns)
            {
                var alias = AthenaAggregateSchema.KeyAlias(column);
                var type = AthenaAggregateSchema.KeyType(column);

                descriptor.Field(AthenaAggregateSchema.FieldName(column))
                    .Type(type)
                    .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, type));
            }

            foreach (var column in model.ElementColumns)
            {
                var alias = AthenaAggregateSchema.KeyAlias(column);
                var type = AthenaAggregateSchema.ElementKeyType(column);

                descriptor.Field(AthenaAggregateSchema.FieldName(column))
                    .Description("An element of the array, when the groups are made of the elements of this array.")
                    .Type(type)
                    .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, type));
            }

            // The related rows of a group: the relations of the entity, matched by the keys the rows are grouped by (MIX-10).
            foreach (var property in model.Relations)
            {
                var field = ObjectFieldDescriptor.New(descriptor.Extend().Context, property, typeof(AthenaAggregateRow), property.PropertyType);

                // The descriptor of the type makes its own fields when it creates the configuration: this one is added after.
                descriptor.Extend().OnBeforeCreate(configuration => configuration.Fields.Add(field.CreateConfiguration()));
            }
        }));

    /// <summary>The values of one function per column, e.g. <c>OrderSumFields</c>.</summary>
    private AthenaTypeRef Fields(AthenaAggregationModel model, AthenaAggregateFunction function)
        => Get($"{model.Name}{function}Fields", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);

            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);
            var byName = model.ValueColumns.ToDictionary(AthenaAggregateSchema.Id);

            foreach (var column in model.Columns(function))
            {
                var type = AthenaAggregateSchema.ResultType(function, column);
                var field = descriptor.Field(AthenaAggregateSchema.FieldName(column)).Type(type);

                if (AthenaAggregateSchema.Describe(function) is { } description)
                {
                    field.Description(description);
                }

                if (AthenaAggregateSchema.IsPair(function))
                {
                    // The column of the field is `y`, the argument is the other column: the two make the alias.
                    field
                        .Argument(AthenaAggregateSchema.PairArgument, a => a.Extend().Configuration.Type = use.NonNull(NumericEnum(model)))
                        .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(
                            AthenaAggregateSchema.ByAlias(function, column, byName[context.ArgumentValue<string>(AthenaAggregateSchema.PairArgument)])
                                + AthenaFieldFilters.Suffix(context.Selection, context),
                            type));
                }
                else if (AthenaAggregateSchema.NeedsBy(function))
                {
                    field
                        .Description(function == AthenaAggregateFunction.MaxBy
                            ? "The value in the row where `by` is the biggest."
                            : "The value in the row where `by` is the smallest.")
                        .Argument("by", a => a.Extend().Configuration.Type = use.NonNull(ValueEnum(model)))
                        .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(
                            AthenaAggregateSchema.ByAlias(function, column, byName[context.ArgumentValue<string>("by")])
                                + AthenaFieldFilters.Suffix(context.Selection, context),
                            type));
                }
                else if (AthenaAggregateSchema.Collects(function))
                {
                    AddCollectedField(model, use, field, function, column, type);
                }
                else if (function == AthenaAggregateFunction.MapAgg)
                {
                    AddMapField(model, use, field, column);
                }
                else if (function == AthenaAggregateFunction.Histogram)
                {
                    AddHistogramField(model, use, field, column);
                }
                else if (function == AthenaAggregateFunction.NumericHistogram)
                {
                    AddNumericHistogramField(model, use, field, column);
                }
                else if (function == AthenaAggregateFunction.ApproxPercentile)
                {
                    field.Resolve(context =>
                    {
                        var parent = context.Parent<AthenaPercentileRow>();
                        return parent.Row.GetValue(
                            AthenaAggregateSchema.PercentileAlias(column, parent.Percentile) + AthenaFieldFilters.Suffix(context.Selection, context),
                            type);
                    });
                }
                else
                {
                    var alias = AthenaAggregateSchema.Alias(function, column);
                    field.Resolve(context => context.Parent<AthenaAggregateRow>()
                        .GetValue(alias + AthenaFieldFilters.Suffix(context.Selection, context), type));
                }

                AddWhere(model, field);
            }
        }));

    // The values of a group: a list or a text, in the order the client names, `limit` of them or all of the text.
    private void AddCollectedField(
        AthenaAggregationModel model,
        AthenaTypeUse use,
        IObjectFieldDescriptor field,
        AthenaAggregateFunction function,
        AthenaColumn column,
        Type type)
    {
        var byName = model.ValueColumns.ToDictionary(AthenaAggregateSchema.Id);
        var isArray = function == AthenaAggregateFunction.ArrayAgg;

        field
            .Description(isArray
                ? $"The values of the group that are not null, at most `limit` (up to {model.MaxCollected}) of them."
                : "The values of the group that are not null, joined into one text. A text longer than the engine holds is cut and ends with the number of values left out.")
            .Argument("orderBy", a => a.Extend().Configuration.Type = use.Nullable(ValueEnum(model)))
            .Argument("direction", a => a.Type<NonNullType<EnumType<AthenaSortDirection>>>().DefaultValue(AthenaSortDirection.Asc));

        if (isArray)
        {
            field.Argument("limit", a => a.Type<NonNullType<IntType>>().DefaultValue(model.MaxCollected));
        }
        else
        {
            field.Argument("separator", a => a.Type<NonNullType<StringType>>().DefaultValue(", "));
        }

        field.Resolve(context =>
        {
            var by = context.ArgumentValue<string?>("orderBy") is { } name ? byName[name] : null;
            var descending = context.ArgumentValue<AthenaSortDirection>("direction") == AthenaSortDirection.Desc;
            var alias = isArray
                ? AthenaAggregateSchema.ArrayAlias(column, by, descending, context.ArgumentValue<int>("limit"))
                : AthenaAggregateSchema.ListAlias(column, by, descending, context.ArgumentValue<string>("separator"));

            return context.Parent<AthenaAggregateRow>().GetValue(alias + AthenaFieldFilters.Suffix(context.Selection, context), type);
        });
    }

    // The entries of a group as pairs: the keys are text, the values have the type of the column.
    private void AddMapField(AthenaAggregationModel model, AthenaTypeUse use, IObjectFieldDescriptor field, AthenaColumn column)
    {
        var byName = model.ValueColumns.ToDictionary(AthenaAggregateSchema.Id);
        var type = AthenaAggregateSchema.MapType(column);

        field
            .Description($"The values of the group by the value of the column `key`, at most `limit` (up to {model.MaxCollected}) entries in the order of the keys. A row whose key is null is left out; a key that occurs in several rows has one of the values.")
            .Argument("key", a => a.Extend().Configuration.Type = use.NonNull(ValueEnum(model)))
            .Argument("limit", a => a.Type<NonNullType<IntType>>().DefaultValue(model.MaxCollected))
            .Resolve(context =>
            {
                var key = byName[context.ArgumentValue<string>("key")];
                var alias = AthenaAggregateSchema.MapAlias(column, key, context.ArgumentValue<int>("limit"))
                    + AthenaFieldFilters.Suffix(context.Selection, context);

                return context.Parent<AthenaAggregateRow>().GetValue(alias, type) is System.Collections.IDictionary entries
                    ? entries.Keys.Cast<string>()
                        .Order(StringComparer.Ordinal)
                        .Select(name => new AthenaMapPair(name, entries[name]))
                        .ToList()
                    : null;
            });

        field.Extend().Configuration.Type = use.List(MapEntry(model, column));
    }

    /// <summary>The pair of a key and a value, e.g. <c>OrderAmountMapEntry</c>.</summary>
    private AthenaTypeRef MapEntry(AthenaAggregationModel model, AthenaColumn column)
        => Get($"{model.Name}{AthenaAggregateSchema.Id(column).Replace(".", string.Empty, StringComparison.Ordinal)}MapEntry", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);
            descriptor.Description("An entry of a dictionary of one group: the key as text and the value.");

            descriptor.Field("key")
                .Type<NonNullType<StringType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaMapPair>().Key));

            descriptor.Field("value")
                .Type(AthenaAggregateSchema.KeyType(column))
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaMapPair>().Value));
        }));

    // How many rows of the group have each value: the values are text, the counts are numbers, in the order of the values.
    private void AddHistogramField(AthenaAggregationModel model, AthenaTypeUse use, IObjectFieldDescriptor field, AthenaColumn column)
    {
        field
            .Description($"How many rows of the group have each value of the column, at most `limit` (up to {model.MaxCollected}) entries in the order of the values as text. A row without a value is not counted.")
            .Argument("limit", a => a.Type<NonNullType<IntType>>().DefaultValue(model.MaxCollected))
            .Resolve(context =>
            {
                var alias = AthenaAggregateSchema.HistogramAlias(column, context.ArgumentValue<int>("limit"))
                    + AthenaFieldFilters.Suffix(context.Selection, context);

                return context.Parent<AthenaAggregateRow>().GetValue(alias, AthenaAggregateSchema.HistogramType) is Dictionary<string, long> counts
                    ? counts.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                        .Select(entry => new AthenaHistogramPair(entry.Key, entry.Value))
                        .ToList()
                    : null;
            });

        field.Extend().Configuration.Type = use.List(HistogramEntry(model));
    }

    // The values of a number in `buckets` buckets: the centre of each and what it weighs, from the smallest centre up.
    private void AddNumericHistogramField(AthenaAggregationModel model, AthenaTypeUse use, IObjectFieldDescriptor field, AthenaColumn column)
    {
        var byName = model.ValueColumns.ToDictionary(AthenaAggregateSchema.Id);

        field
            .Description($"The values of the column in `buckets` (2 to {model.MaxBuckets}) buckets: the centre of each bucket (the mean of its values, weighted) and its weight, the number of its values or the sum of their `weight`. The entries come from the smallest centre up. A row whose value or weight is null, and a value that is not finite, is left out.")
            .Argument("buckets", a => a.Type<NonNullType<IntType>>())
            .Argument("weight", a => a.Extend().Configuration.Type = use.Nullable(NumericEnum(model)))
            .Resolve(context =>
            {
                var weight = context.ArgumentValue<string?>("weight") is { } name ? byName[name] : null;
                var alias = AthenaAggregateSchema.NumericHistogramAlias(column, context.ArgumentValue<int>("buckets"), weight)
                    + AthenaFieldFilters.Suffix(context.Selection, context);

                return context.Parent<AthenaAggregateRow>().GetValue(alias, AthenaAggregateSchema.NumericHistogramType) is Dictionary<double, double?> entries
                    ? entries.OrderBy(entry => entry.Key)
                        .Select(entry => new AthenaNumericBucket(entry.Key, entry.Value))
                        .ToList()
                    : null;
            });

        field.Extend().Configuration.Type = use.List(NumericHistogramEntry(model));
    }

    /// <summary>The count of a value, e.g. <c>OrderHistogramEntry</c>.</summary>
    private AthenaTypeRef HistogramEntry(AthenaAggregationModel model)
        => Get($"{model.Name}HistogramEntry", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);
            descriptor.Description("An entry of the histogram of one group: a value as text and the number of rows that have it.");

            descriptor.Field("key")
                .Type<NonNullType<StringType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaHistogramPair>().Key));

            descriptor.Field("count")
                .Description("The number of rows of the group that have the value.")
                .Type(typeof(long))
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaHistogramPair>().Count));
        }));

    /// <summary>A bucket of the values of a number, e.g. <c>OrderNumericHistogramEntry</c>.</summary>
    private AthenaTypeRef NumericHistogramEntry(AthenaAggregationModel model)
        => Get($"{model.Name}NumericHistogramEntry", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);
            descriptor.Description("A bucket of the histogram of one group.");

            descriptor.Field("center")
                .Description("The mean of the values of the bucket, weighted.")
                .Type<NonNullType<FloatType>>()
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaNumericBucket>().Center));

            descriptor.Field("weight")
                .Description("The number of the values of the bucket, or the sum of their weights.")
                .Type<FloatType>()
                .Resolve(context => new ValueTask<object?>(context.Parent<AthenaNumericBucket>().Weight));
        }));

    /// <summary>The number of the bucket of each column of <c>valueBuckets</c>, e.g. <c>OrderAggregateBuckets</c> (AGG-14).</summary>
    private AthenaTypeRef Buckets(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateBuckets", model.Signature, name => new ObjectType(descriptor =>
        {
            descriptor.Name(name);

            foreach (var column in model.ValueBucketColumns)
            {
                var alias = AthenaAggregateSchema.BucketAlias(column);

                descriptor.Field(AthenaAggregateSchema.FieldName(column))
                    .Description("0 below `low`, 1 to `count` between the bounds, `count` + 1 from `high` on; null when the request does not put the column into buckets, and for a row without a value.")
                    // The scalar bound to long: Long, or BigInt after AddAthenaLongAsString.
                    .Type(typeof(long?))
                    .Resolve(context => context.Parent<AthenaAggregateRow>().GetValue(alias, typeof(long)));
            }
        }));

    // The condition the rows of the group have to satisfy for the function to see them.
    private static void AddWhere(AthenaAggregationModel model, IObjectFieldDescriptor field)
    {
        if (model.HasFieldFilters)
        {
            field.Argument("where", a => a
                .Type(typeof(HotChocolate.Data.Filters.FilterInputType<>).MakeGenericType(model.EntityType))
                .Description("Only the rows of the group that satisfy this condition are given to the function."));
        }
    }

    /// <summary>The columns the client may group by, e.g. <c>OrderField</c> or <c>SalesKeyField</c>.</summary>
    public AthenaTypeRef KeyEnum(AthenaAggregationModel model) => ColumnEnum(model, model.KeyColumns, "Key");

    /// <summary>The array columns the client may group by the elements of, e.g. <c>OrderElementField</c>.</summary>
    public AthenaTypeRef ElementEnum(AthenaAggregationModel model)
        => Columns($"{model.Name}ElementField", model.EntityType, model.ElementColumns);

    /// <summary>The columns the client may apply a function to, e.g. <c>OrderField</c> or <c>SalesValueField</c>.</summary>
    private AthenaTypeRef ValueEnum(AthenaAggregationModel model) => ColumnEnum(model, model.ValueColumns, "Value");

    /// <summary>
    /// The columns the client may name as <c>x</c> of a function of two columns: the numbers among the values, e.g.
    /// <c>SalesNumericField</c>; when all the values are numbers it is <see cref="ValueEnum"/>.
    /// </summary>
    private AthenaTypeRef NumericEnum(AthenaAggregationModel model)
        => model.NumericColumns.Length == model.ValueColumns.Length ? ValueEnum(model) : ColumnEnum(model, model.NumericColumns, "Numeric");

    // The enum of all columns keeps the plain name, a narrowed one says what it is for.
    private AthenaTypeRef ColumnEnum(AthenaAggregationModel model, AthenaColumn[] columns, string kind)
        => Columns(
            columns.Length == model.AllColumns.Length ? $"{model.Name}Field" : $"{model.Name}{kind}Field",
            model.EntityType,
            columns);

    private AthenaTypeRef Columns(string name, Type entityType, AthenaColumn[] columns)
        => Get(
            name,
            $"{entityType.FullName}|{string.Join(",", columns.Select(AthenaAggregateSchema.Id))}",
            _ => new EnumType(descriptor =>
            {
                descriptor.Name(name);

                foreach (var column in columns)
                {
                    descriptor.Value(AthenaAggregateSchema.Id(column)).Name(AthenaAggregateSchema.EnumName(column));
                }
            }));

    /// <summary>An item of <c>timeBuckets</c>, e.g. <c>OrderTimeBucketInput</c>.</summary>
    public AthenaTypeRef TimeBucketInput(AthenaAggregationModel model)
        => Get($"{model.Name}TimeBucketInput", model.Signature, name => new InputObjectType<AthenaTimeBucket>(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);
            descriptor.Field(b => b.Field).Extend().Configuration.Type = use.NonNull(Columns($"{model.Name}TimeField", model.EntityType, model.TimeColumns));
            descriptor.Field(b => b.Unit).Extend().Configuration.Type = use.NonNull(Values(model, "AthenaTimeUnit", "TimeUnit", model.TimeUnits));
            descriptor.Field(b => b.TimeZone)
                .Description("The zone the borders of the buckets are in: `Europe/Kyiv`, `+02:00`, `UTC`.");
        }));

    /// <summary>An item of <c>valueBuckets</c>, e.g. <c>OrderValueBucketInput</c> (AGG-14).</summary>
    public AthenaTypeRef ValueBucketInput(AthenaAggregationModel model)
        => Get($"{model.Name}ValueBucketInput", model.Signature, name => new InputObjectType<AthenaValueBucket>(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);
            descriptor.Field(b => b.Field).Extend().Configuration.Type = use.NonNull(ColumnEnum(model, model.ValueBucketColumns, "Bucket"));
            descriptor.Field(b => b.Low).Description("Where the first bucket starts.");
            descriptor.Field(b => b.High).Description("Where the last bucket ends; it is the start of the bucket after it. Bigger than `low`.");
            descriptor.Field(b => b.Count).Description($"The number of the buckets between `low` and `high`, 1 to {model.MaxBuckets}.");
        }));

    /// <summary>An item of <c>having</c>, e.g. <c>OrderAggregateConditionInput</c>.</summary>
    public AthenaTypeRef ConditionInput(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateConditionInput", model.Signature, name => new InputObjectType<AthenaAggregateCondition>(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);
            descriptor.Field(c => c.Function).Extend().Configuration.Type = use.NonNull(FunctionEnum(model));
            descriptor.Field(c => c.Field).Extend().Configuration.Type = use.Nullable(ValueEnum(model));
        }));

    /// <summary>An item of <c>order</c>, e.g. <c>OrderAggregateOrderInput</c>.</summary>
    public AthenaTypeRef OrderInput(AthenaAggregationModel model)
        => Get($"{model.Name}AggregateOrderInput", model.Signature, name => new InputObjectType<AthenaAggregateOrder>(descriptor =>
        {
            var use = new AthenaTypeUse(descriptor.Extend().Configuration.Dependencies);

            descriptor.Name(name);

            if (model.KeyColumns.Length > 0)
            {
                descriptor.Field(o => o.Key).Extend().Configuration.Type = use.Nullable(KeyEnum(model));
            }
            else
            {
                descriptor.Field(o => o.Key).Ignore();
            }

            if (model.HasElements)
            {
                descriptor.Field(o => o.Element).Extend().Configuration.Type = use.Nullable(ElementEnum(model));
            }
            else
            {
                descriptor.Field(o => o.Element).Ignore();
            }

            if (model.HasFunctions)
            {
                descriptor.Field(o => o.Function).Extend().Configuration.Type = use.Nullable(FunctionEnum(model));
                descriptor.Field(o => o.Field).Extend().Configuration.Type = use.Nullable(ValueEnum(model));
            }
            else
            {
                descriptor.Field(o => o.Function).Ignore();
                descriptor.Field(o => o.Field).Ignore();
                descriptor.Field(o => o.Percentile).Ignore();
            }

            descriptor.Field(o => o.Direction).DefaultValue(AthenaSortDirection.Asc);
        }));

    public AthenaTypeRef GroupingEnum(AthenaAggregationModel model)
        => Values(model, "AthenaGroupingMode", "GroupingMode", model.Groupings);

    // The functions an entity without a boolean column gets (the statistics of AGG-13 are among them): the enum of all of them keeps its name.
    private static readonly AthenaAggregateFunction[] s_numericFunctions =
    [
        AthenaAggregateFunction.Count, AthenaAggregateFunction.CountDistinct, AthenaAggregateFunction.ApproxDistinct,
        AthenaAggregateFunction.Sum, AthenaAggregateFunction.Avg, AthenaAggregateFunction.Min,
        AthenaAggregateFunction.Max, AthenaAggregateFunction.ApproxPercentile,
        AthenaAggregateFunction.StddevSamp, AthenaAggregateFunction.StddevPop, AthenaAggregateFunction.VarSamp,
        AthenaAggregateFunction.VarPop, AthenaAggregateFunction.Skewness, AthenaAggregateFunction.Kurtosis,
        AthenaAggregateFunction.GeometricMean
    ];

    private AthenaTypeRef FunctionEnum(AthenaAggregationModel model)
        => Values(
            model,
            "AthenaAggregateFunction",
            "AggregateFunction",
            model.ConditionFunctions,
            s_numericFunctions);

    // All values of an enum are one type for the whole schema, a part of them belongs to the aggregation.
    private AthenaTypeRef Values<TEnum>(
        AthenaAggregationModel model,
        string fullName,
        string kind,
        TEnum[] values,
        TEnum[]? plain = null)
        where TEnum : struct, Enum
    {
        var name = values.SequenceEqual(plain ?? Enum.GetValues<TEnum>()) ? fullName : $"{model.Name}{kind}";

        return Get(name, string.Join(",", values), _ => new EnumType<TEnum>(descriptor =>
        {
            descriptor.Name(name);
            descriptor.BindValuesExplicitly();

            foreach (var value in values)
            {
                descriptor.Value(value);
            }
        }));
    }

    private AthenaTypeRef Get(string name, string signature, Func<string, ITypeSystemMember> create)
    {
        lock (_types)
        {
            if (!_types.TryGetValue(name, out var existing))
            {
                var type = new AthenaTypeRef(name, create(name));
                _types.Add(name, (signature, type));
                return type;
            }

            if (existing.Signature != signature)
            {
                throw Error(
                    $"Two aggregation fields need a type named `{name}` and allow different things. "
                    + "Give one of them a name of its own: `[UseAthenaAggregation<T>(Name = \"...\")]`.");
            }

            return existing.Type;
        }
    }
}

/// <summary>A generated type and the name it is referred to by.</summary>
internal sealed record AthenaTypeRef(string Name, ITypeSystemMember Type);

/// <summary>
/// Refers to generated types by name and makes the schema know the instances: wrappers around a type
/// instance are not resolved, a named reference with a dependency on the instance is.
/// </summary>
internal sealed class AthenaTypeUse(IList<TypeDependency> dependencies)
{
    public TypeReference Nullable(AthenaTypeRef type) => Use(type, new NamedTypeNode(type.Name));

    public TypeReference NonNull(AthenaTypeRef type) => Use(type, NonNullNode(type));

    public TypeReference List(AthenaTypeRef type) => Use(type, new ListTypeNode(NonNullNode(type)));

    public TypeReference NestedList(AthenaTypeRef type)
        => Use(type, new ListTypeNode(new NonNullTypeNode(new ListTypeNode(NonNullNode(type)))));

    public TypeReference NonNullList(AthenaTypeRef type) => Use(type, new NonNullTypeNode(new ListTypeNode(NonNullNode(type))));

    private static NonNullTypeNode NonNullNode(AthenaTypeRef type) => new(new NamedTypeNode(type.Name));

    // The type of a field is set as it is: `Type(ITypeNode)` keeps the type inferred from a member or a property.
    private TypeReference Use(AthenaTypeRef type, ITypeNode node)
    {
        dependencies.Add(new TypeDependency(TypeReference.Create(type.Type)));
        return TypeReference.Create(node);
    }
}
