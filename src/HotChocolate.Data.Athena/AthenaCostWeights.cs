using System.Collections.Concurrent;
using HotChocolate.Configuration;
using HotChocolate.CostAnalysis.Types;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>What is known of the size of a table.</summary>
/// <param name="Table">The table.</param>
/// <param name="Bytes">The bytes the table occupies; <c>null</c> when nothing says.</param>
/// <param name="Rows">The rows of the table; <c>null</c> when nothing says.</param>
/// <param name="Source">Where it was read: <c>catalog</c> (the properties of the table), <c>iceberg</c> (the files of the table) or a name of your own.</param>
public readonly record struct AthenaTableSize(AthenaTable Table, long? Bytes, long? Rows, string? Source);

/// <summary>
/// The size of a table, for the weights of the cost analysis (<see cref="AthenaCostWeightOptions.FromTableSizes"/>, HC-04).
/// Replace it to take the size from somewhere else, such as an inventory of your own.
/// </summary>
public interface IAthenaTableSizes
{
    /// <summary>
    /// Reads what is known of the size of <paramref name="table"/>. A table whose size is not known gives a size without
    /// <see cref="AthenaTableSize.Bytes"/>, not an error.
    /// </summary>
    Task<AthenaTableSize> GetAsync(AthenaTable table, CancellationToken cancellationToken = default);
}

/// <summary>
/// How a weight follows the size of the table, see <see cref="AthenaCostWeightOptions.FromTableSizes"/>:
/// <c>ceil(bytes / BytesPerWeight)</c>, not less than <see cref="MinWeight"/> and not more than <see cref="MaxWeight"/>.
/// </summary>
public sealed class AthenaTableSizeWeights
{
    /// <summary>The bytes of one unit of weight. A gigabyte by default.</summary>
    public long BytesPerWeight { get; set; } = 1_073_741_824;

    /// <summary>
    /// The least weight of a table that has a size. 10 by default: what Hot Chocolate gives any field with a resolver, so a
    /// small table is not made lighter than a field that reads nothing.
    /// </summary>
    public double MinWeight { get; set; } = 10;

    /// <summary>
    /// The most the size can make the weight. Not limited by default: a table of 5 TB is 5120 and no query to it passes
    /// the <c>MaxFieldCost</c> of 1000, which is the point; cap it to keep the table reachable.
    /// </summary>
    public double MaxWeight { get; set; } = double.PositiveInfinity;

    /// <summary>
    /// The weight of a table whose size is not known (no property in the catalog, no files). Without a value the field keeps
    /// the weight Hot Chocolate gives it.
    /// </summary>
    public double? UnknownWeight { get; set; }

    /// <summary>
    /// Gives the weight in a way of your own instead of the formula; <c>null</c> leaves the weight Hot Chocolate gives.
    /// It is called for a table that has a size only.
    /// </summary>
    public Func<AthenaTableSize, double?>? Weight { get; set; }

    internal double? WeightOf(AthenaTableSize size)
    {
        if (size.Bytes is not { } bytes)
        {
            return UnknownWeight;
        }

        if (Weight is { } custom)
        {
            return custom(size);
        }

        return Math.Clamp(Math.Ceiling((double)bytes / Math.Max(1, BytesPerWeight)), MinWeight, MaxWeight);
    }
}

/// <summary>
/// The weights of the cost analysis of Hot Chocolate for the fields that read Athena (HC-04). Hot Chocolate gives every field
/// with a resolver the same weight, 10, whatever it reads; a query of a table of five terabytes weighs what a query of a
/// lookup table of five rows does. Here a table has a weight of its own, given or derived from its size, and so has a field.
/// </summary>
public sealed class AthenaCostWeightOptions
{
    internal Dictionary<AthenaTable, double> TableValues { get; } = [];

    internal Dictionary<string, double> Fields { get; } = new(StringComparer.Ordinal);

    internal AthenaTableSizeWeights? Sizes { get; private set; }

    /// <summary>
    /// Gives every field that reads <paramref name="table"/> the weight. The table is written as the fields write it
    /// (<c>table</c>, <c>database.table</c> or <c>catalog.database.table</c>, in any case); a part left out is the one of
    /// <see cref="AthenaOptions"/>. A field you resolve yourself is found by the <see cref="AthenaTableAttribute"/> of its
    /// entity, as its resolver names the table too late for the schema. A weight of the author on a field
    /// (<c>[Cost]</c>) stays.
    /// </summary>
    public AthenaCostWeightOptions Table(AthenaTable table, double weight)
    {
        TableValues[table] = Check(weight);
        return this;
    }

    /// <summary>
    /// Gives one field the weight, by its coordinates in the schema: <c>Query.orders</c>. It beats every other weight,
    /// <c>[Cost]</c> of the author included. A name that matches no field is an error.
    /// </summary>
    public AthenaCostWeightOptions Field(string coordinates, double weight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(coordinates);

        Fields[coordinates] = Check(weight);
        return this;
    }

    /// <summary>
    /// Derives the weight of a table that has none of its own from its size, as <see cref="AthenaTableSizeWeights"/> says. The
    /// size comes from <see cref="IAthenaTableSizes"/>: the properties of the table in the catalog (<c>totalSize</c>,
    /// <c>sizeKey</c>) and, for an Iceberg table, the sum over <c>"table$files"</c>. It is read once for each table when the
    /// schema is built, which stops while Athena answers; an error stops the schema and names the table.
    /// </summary>
    public AthenaCostWeightOptions FromTableSizes(Action<AthenaTableSizeWeights>? configure = null)
    {
        Sizes = new AthenaTableSizeWeights();
        configure?.Invoke(Sizes);

        return this;
    }

    private static double Check(double weight)
        => double.IsNaN(weight) || weight < 0
            ? throw new ArgumentOutOfRangeException(nameof(weight), weight, "A weight is a number, not less than zero.")
            : weight;
}

/// <summary>Puts the weights of <see cref="AthenaCostWeightOptions"/> on the fields when the schema is built.</summary>
internal sealed class AthenaCostWeightInterceptor(AthenaCostWeightOptions options) : TypeInterceptor
{
    private readonly ConcurrentDictionary<string, AthenaTableSize> _sizes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _named = new(StringComparer.Ordinal);

    public override void OnBeforeDiscoverTypes()
    {
        lock (_named)
        {
            _named.Clear();
        }
    }

    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not ObjectTypeConfiguration type)
        {
            return;
        }

        // The schema has services of its own, which do not hold what AddAthenaGateway registered.
        var schemaServices = discoveryContext.DescriptorContext.Services;
        var services = schemaServices.GetService<IRootServiceProviderAccessor>()?.ServiceProvider ?? schemaServices;
        var athena = services.GetService<IOptions<AthenaOptions>>()?.Value;
        var tables = options.TableValues.ToDictionary(pair => Key(pair.Key, athena), pair => pair.Value, StringComparer.Ordinal);

        for (var i = 0; i < type.Fields.Count; i++)
        {
            var field = type.Fields[i];
            var coordinates = $"{type.Name}.{field.Name}";
            var existing = field.Directives.FirstOrDefault(d => d.Value is CostDirective);

            if (options.Fields.TryGetValue(coordinates, out var named))
            {
                lock (_named)
                {
                    _named.Add(coordinates);
                }

                if (existing is not null)
                {
                    field.Directives.Remove(existing);
                }

                type.Fields[i] = Weigh(discoveryContext, field, named);
                continue;
            }

            // The author weighed the field: that stays.
            if (existing is not null || TableOf(field) is not { } table)
            {
                continue;
            }

            var weight = tables.TryGetValue(Key(table, athena), out var given) ? given : Derived(services, table);

            if (weight is { } value)
            {
                type.Fields[i] = Weigh(discoveryContext, field, value);
            }
        }
    }

    // The names that match no field are mistakes of the author: a typo leaves the field as heavy as any other.
    public override void OnAfterCompleteTypes()
    {
        string[] missing;

        lock (_named)
        {
            missing = [.. options.Fields.Keys.Where(name => !_named.Contains(name))];
        }

        if (missing.Length > 0)
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage(
                    $"AddAthenaCostWeights names {string.Join(", ", missing.Select(name => $"`{name}`"))}, which matches no field of the schema: "
                    + "write the type and the field as the schema has them, `Query.orders`.")
                .Build());
        }
    }

    private double? Derived(IServiceProvider services, AthenaTable table)
    {
        if (options.Sizes is not { } sizes)
        {
            return null;
        }

        var athena = services.GetService<IOptions<AthenaOptions>>()?.Value;
        var key = Key(table, athena);

        if (!_sizes.TryGetValue(key, out var size))
        {
            var source = services.GetService<IAthenaTableSizes>()
                ?? throw Error($"The size of the table `{Named(table)}` is asked for, and there is no {nameof(IAthenaTableSizes)}: call AddAthenaGateway().");

            try
            {
                // The schema is built on a thread that may wait for nobody else, so the call does not capture its context.
                size = Task.Run(() => source.GetAsync(table)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not SchemaException)
            {
                throw Error($"The size of the table `{Named(table)}` cannot be read for its weight in the cost analysis: {ex.Message}", ex);
            }

            _sizes[key] = size;

            if (size.Bytes is null && sizes.UnknownWeight is null)
            {
                services.GetService<ILoggerFactory>()?.CreateLogger<AthenaCostWeightInterceptor>().LogWarning(
                    "The size of the table {Table} is not known: its fields keep the weight Hot Chocolate gives.", Named(table));
            }
        }

        return sizes.WeightOf(size);
    }

    private static ObjectFieldConfiguration Weigh(ITypeDiscoveryContext context, ObjectFieldConfiguration field, double weight)
    {
        var descriptor = ObjectFieldDescriptor.From(context.DescriptorContext, field);
        descriptor.Cost(weight);

        return descriptor.CreateConfiguration();
    }

    // The table a field reads, as far as the schema knows it before any query runs.
    private static AthenaTable? TableOf(ObjectFieldConfiguration field)
    {
        var shape = field.Features.Get<AthenaFieldShape>();

        if (shape?.Table is { } table)
        {
            return table;
        }

        foreach (var directive in field.Directives)
        {
            if (directive.Value is DirectiveNode { Name.Value: AthenaTableDirective.Name } node
                && node.Arguments.FirstOrDefault(a => a.Name.Value == AthenaTableDirective.TableArgument)?.Value is StringValueNode name)
            {
                return AthenaTable.Parse(name.Value);
            }
        }

        var entity = shape?.Entity ?? AthenaEntityOf(field);

        // `condition ? table : null` would turn the null into a table: a string converts to AthenaTable.
        if (entity?.GetCustomAttributes(typeof(AthenaTableAttribute), inherit: true).FirstOrDefault() is AthenaTableAttribute attribute)
        {
            return attribute.Table;
        }

        return null;
    }

    private static Type? AthenaEntityOf(ObjectFieldConfiguration field) => AthenaDefaultsInterceptor.ExecutableEntityOf(field);

    // The same table written differently is one table: the parts left out are those of the options, and case does not count.
    internal static string Key(AthenaTable table, AthenaOptions? options)
        => string.Join(
            '\u0001',
            (table.Catalog ?? options?.Catalog)?.ToLowerInvariant(),
            (table.Database ?? options?.Database)?.ToLowerInvariant(),
            table.Name.ToLowerInvariant());

    // The table as it is written in a call, not as SQL.
    private static string Named(AthenaTable table)
        => string.Join('.', new[] { table.Catalog, table.Database, table.Name }.Where(part => part is not null));

    private static SchemaException Error(string message, Exception? inner = null)
        => new(SchemaErrorBuilder.New().SetMessage(message).SetException(inner).Build());
}
