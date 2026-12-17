using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Which tables of the catalog are fields of the schema and how they are named (HC-11), see
/// <see cref="AthenaDynamicSchemaExtensions.AddAthenaDynamicSchema"/>.
/// </summary>
public sealed class AthenaDynamicSchemaOptions
{
    private readonly List<string> _include = [];
    private readonly List<string> _exclude = [];
    private readonly Dictionary<string, AthenaDynamicTableOptions> _tables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The database whose tables are read; by default <see cref="AthenaOptions.Database"/>.</summary>
    public string? Database { get; set; }

    /// <summary>The data catalog; by default <see cref="AthenaOptions.Catalog"/>.</summary>
    public string? Catalog { get; set; }

    /// <summary>
    /// How often the catalog is read to see whether the tables changed, and the schema is replaced when they did. Without it the catalog is
    /// read when the schema is built, and again by <see cref="IAthenaSchemaRefresher.RefreshAsync"/> only.
    /// </summary>
    public TimeSpan? RefreshInterval { get; set; }

    /// <summary>The name of the type of a table in the schema; by default the name of the table with a capital for each word: <c>sales_orders</c> is <c>SalesOrders</c>.</summary>
    public Func<AthenaTable, string>? TypeName { get; set; }

    /// <summary>The name of the list field of a table; by default the name of its type with a lower case letter first: <c>salesOrders</c>.</summary>
    public Func<AthenaTable, string>? FieldName { get; set; }

    /// <summary>
    /// Chooses the fields and their arguments for every table, the same as <see cref="AthenaEntityOptions"/> of <c>AddAthenaEntity</c>.
    /// Its <see cref="AthenaEntityOptions.Settings"/> are not for tables that are not known yet: set them in <see cref="AthenaOptions.Entities"/>
    /// under the name of the type.
    /// </summary>
    public Action<AthenaEntityOptions>? Entity { get; set; }

    internal IReadOnlyList<string> Included => _include;

    internal IReadOnlyDictionary<string, AthenaDynamicTableOptions> Tables => _tables;

    /// <summary>
    /// Takes the tables whose names match: <c>orders</c>, <c>sales_*</c> (a <c>*</c> stands for any characters; letters are not case sensitive).
    /// The tables that are in the schema are only those that are named; every other table of the database stays out of it.
    /// </summary>
    public AthenaDynamicSchemaOptions Include(params string[] patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);

        foreach (var pattern in patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
            _include.Add(pattern);
        }

        return this;
    }

    /// <summary>Takes every table of the database. The schema then shows whatever the database has, now and later: think about what that is.</summary>
    public AthenaDynamicSchemaOptions IncludeAll() => Include("*");

    /// <summary>Leaves out the tables whose names match, whatever <see cref="Include"/> says.</summary>
    public AthenaDynamicSchemaOptions Exclude(params string[] patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);

        foreach (var pattern in patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
            _exclude.Add(pattern);
        }

        return this;
    }

    /// <summary>Takes one table by its name and sets what is its own: the names, the key, the fields.</summary>
    public AthenaDynamicSchemaOptions Table(string name, Action<AthenaDynamicTableOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!_tables.TryGetValue(name, out var table))
        {
            _tables.Add(name, table = new AthenaDynamicTableOptions());
        }

        configure?.Invoke(table);

        return this;
    }

    internal bool IsExcluded(string table) => _exclude.Any(p => Matches(p, table));

    internal bool IsIncluded(string table)
        => (_include.Any(p => Matches(p, table)) || _tables.ContainsKey(table)) && !IsExcluded(table);

    private static bool Matches(string pattern, string name)
        => Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>What one table of <see cref="AthenaDynamicSchemaOptions.Table"/> has of its own (HC-11).</summary>
public sealed class AthenaDynamicTableOptions
{
    /// <summary>The name of the type of the table in the schema.</summary>
    public string? TypeName { get; set; }

    /// <summary>The name of the list field; the others are <c>{name}Page</c>, <c>{name}Connection</c>, <c>{name}Aggregate</c>.</summary>
    public string? FieldName { get; set; }

    /// <summary>The column that identifies a row, for the connection and the field by key; without it the column <c>id</c> is the key, when the table has one.</summary>
    public string? Key { get; set; }

    /// <summary>The name of the field that reads one row by its key (<c>order(id: …)</c>); without it there is none.</summary>
    public string? SingularName { get; set; }

    /// <summary>Chooses the fields and their arguments of this table, after <see cref="AthenaDynamicSchemaOptions.Entity"/>.</summary>
    public Action<AthenaEntityOptions>? Entity { get; set; }
}

/// <summary>
/// Reads the catalog again and replaces the schema when the tables of the dynamic schema changed (HC-11). The request that is
/// running finishes on the schema it began on; the next one is served by the new one.
/// </summary>
public interface IAthenaSchemaRefresher
{
    /// <summary>
    /// Reads the tables from the catalog; when their columns or their set differ from those the schema was built of, Hot Chocolate builds a
    /// new schema. Returns whether they differ.
    /// </summary>
    /// <exception cref="InvalidOperationException">The catalog could not be read; the schema stays as it is.</exception>
    Task<bool> RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>Puts the tables of the catalog in the schema as <c>AddAthenaEntity</c> would, without a class for each (HC-11).</summary>
public static class AthenaDynamicSchemaExtensions
{
    /// <summary>
    /// Makes a field set (<c>orders</c>, <c>ordersPage</c>, <c>ordersConnection</c>, <c>ordersAggregate</c>, <c>order(id)</c>) of every table that
    /// <paramref name="configure"/> names and the catalog has, with a type made of its columns (HC-10). Needs <c>AddFiltering()</c> and
    /// <c>AddSorting()</c> (or <c>AddAthenaFiltering()</c> and <c>AddAthenaSorting()</c>), as <c>AddAthenaEntity</c> does. The fields go to the type
    /// named <c>Query</c>.
    /// </summary>
    /// <param name="builder">The schema builder.</param>
    /// <param name="configure">Names the tables, and the database they are in.</param>
    public static IRequestExecutorBuilder AddAthenaDynamicSchema(
        this IRequestExecutorBuilder builder,
        Action<AthenaDynamicSchemaOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AthenaDynamicSchemaOptions();
        configure(options);

        if (options.Included.Count == 0 && options.Tables.Count == 0)
        {
            throw new ArgumentException(
                "Name the tables of the schema: Include(\"orders\", \"sales_*\"), Table(\"orders\"), or IncludeAll() for every table of the database.",
                nameof(configure));
        }

        var holder = new AthenaSchemaModuleHolder(options);

        builder.Services.AddSingleton<IAthenaSchemaRefresher>(holder.Get);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AthenaSchemaRefreshService>());

        return builder
            .AddTypeModule(holder.Get)
            .ConfigureOnRequestExecutorCreated(executor => holder.Module?.Verify(executor.Schema));
    }
}

// The module is made once, when the services are there, and is the same one whenever Hot Chocolate asks for it.
internal sealed class AthenaSchemaModuleHolder(AthenaDynamicSchemaOptions options)
{
    private readonly object _gate = new();
    private AthenaSchemaModule? _module;

    public AthenaSchemaModule? Module => _module;

    public AthenaSchemaModule Get(IServiceProvider services)
    {
        lock (_gate)
        {
            return _module ??= new AthenaSchemaModule(
                options,
                services.GetRequiredService<IAthenaTableCatalog>(),
                services.GetRequiredService<IOptions<AthenaOptions>>().Value,
                services.GetService<ILoggerFactory>()?.CreateLogger<AthenaSchemaModule>() ?? NullLogger<AthenaSchemaModule>.Instance);
        }
    }
}

internal sealed partial class AthenaSchemaModule(
    AthenaDynamicSchemaOptions options,
    IAthenaTableCatalog catalog,
    AthenaOptions athena,
    ILogger<AthenaSchemaModule> logger) : TypeModule, IAthenaSchemaRefresher
{
    private static readonly MethodInfo s_configure = typeof(AthenaEntityFieldBuilder).GetMethod(nameof(AthenaEntityFieldBuilder.Configure))!;

    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly object _gate = new();
    private Snapshot? _snapshot;
    private Snapshot? _built;

    public TimeSpan? Interval => options.RefreshInterval;

    public override async ValueTask<IReadOnlyCollection<ITypeSystemMember>> CreateTypesAsync(
        IDescriptorContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = _snapshot ?? await ReadFirstAsync(cancellationToken);

        // What the schema that is being built has, which is what it is checked against: a refresh may already have changed the snapshot.
        _built = snapshot;

        return snapshot.Registrations
            .Select(registration => (ITypeSystemMember)new ObjectTypeExtension(descriptor =>
            {
                descriptor.Name(OperationTypeNames.Query);
                s_configure.MakeGenericMethod(registration.EntityType).Invoke(null, [descriptor, registration]);
            }))
            .ToArray();
    }

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var fresh = await ReadAsync(cancellationToken);

        lock (_gate)
        {
            if (_snapshot is { } current && current.Signature == fresh.Signature)
            {
                return false;
            }

            _snapshot = fresh;
        }

        logger.LogInformation("The tables of the catalog changed: the schema is replaced ({Tables})", string.Join(", ", fresh.Registrations.Select(r => r.Table.Name)));
        OnTypesChanged();

        return true;
    }

    // The fields have to be on the query type of the schema, which is named so.
    public void Verify(HotChocolate.ISchemaDefinition schema)
    {
        foreach (var registration in _built?.Registrations ?? [])
        {
            AthenaEntityFieldBuilder.Verify(schema, registration);
        }
    }

    private async Task<Snapshot> ReadFirstAsync(CancellationToken cancellationToken)
    {
        await _reading.WaitAsync(cancellationToken);

        try
        {
            if (_snapshot is { } known)
            {
                return known;
            }

            var fresh = await ReadAsync(cancellationToken);

            // A refresh that came first keeps its snapshot.
            lock (_gate)
            {
                return _snapshot ??= fresh;
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    private async Task<Snapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var database = options.Database ?? athena.Database
            ?? throw new InvalidOperationException(
                $"The database of the dynamic schema is not named: set AthenaDynamicSchemaOptions.Database or {nameof(AthenaOptions)}.{nameof(AthenaOptions.Database)}.");

        var definitions = (await catalog.ListTablesAsync(database, options.Catalog ?? athena.Catalog, cancellationToken))
            .Where(definition => options.IsIncluded(definition.Table.Name))
            .Select(definition => options.Tables.TryGetValue(definition.Table.Name, out var own) && own.Key is { } key
                ? definition.WithKey(key)
                : definition)
            .OrderBy(definition => definition.Table.Name, StringComparer.Ordinal)
            .ToArray();

        foreach (var table in options.Tables.Keys.Where(name => definitions.All(d => !string.Equals(d.Table.Name, name, StringComparison.OrdinalIgnoreCase)) && !options.IsExcluded(name)))
        {
            logger.LogWarning("The table `{Table}` of the dynamic schema is not in the database `{Database}`", table, database);
        }

        var registrations = new List<AthenaEntityRegistration>();
        var typeNames = new Dictionary<string, AthenaTable>(StringComparer.Ordinal);
        var fieldNames = new Dictionary<string, AthenaTable>(StringComparer.Ordinal);

        foreach (var definition in definitions)
        {
            var own = options.Tables.GetValueOrDefault(definition.Table.Name);
            var typeName = own?.TypeName ?? options.TypeName?.Invoke(definition.Table) ?? AthenaRowTypes.NameOf(definition.Table);
            var fieldName = own?.FieldName ?? options.FieldName?.Invoke(definition.Table) ?? char.ToLowerInvariant(typeName[0]) + typeName[1..];

            Claim(typeNames, typeName, definition.Table, "type");
            Claim(fieldNames, fieldName, definition.Table, "field");

            var entity = new AthenaEntityOptions();
            options.Entity?.Invoke(entity);
            own?.Entity?.Invoke(entity);

            if (own?.SingularName is { } singular)
            {
                entity.SingularName = singular;
            }

            if (entity.Settings is not null)
            {
                throw new InvalidOperationException(
                    $"The settings of a table of the dynamic schema are {nameof(AthenaOptions)}.{nameof(AthenaOptions.Entities)}[\"{typeName}\"], not AthenaEntityOptions.Settings: the table is not known when the options are set.");
            }

            var type = AthenaRowTypes.For(definition, typeName);
            CheckNames(type, definition.Table);

            if (entity.SingularName is { } name)
            {
                Claim(fieldNames, name, definition.Table, "field");
            }

            registrations.Add(AthenaEntityRegistration.Create(type, fieldName, definition.Table, entity));
        }

        return new Snapshot(registrations, string.Join("\n", definitions.Select(d => d.Signature + "|" + string.Join(",", registrations.Where(r => r.Table == d.Table).Select(r => r.Name)))));
    }

    private static void Claim(Dictionary<string, AthenaTable> taken, string name, AthenaTable table, string what)
    {
        if (!IsName(name))
        {
            throw new InvalidOperationException($"`{name}`, the {what} of the table `{table.Name}`, is not a name in GraphQL: letters, digits and `_`, not beginning with a digit.");
        }

        if (!taken.TryAdd(name, table))
        {
            throw new InvalidOperationException(
                $"The tables `{taken[name].Name}` and `{table.Name}` have the same {what} `{name}` in the schema: name one of them with AthenaDynamicSchemaOptions.Table(...).");
        }
    }

    // The names of the columns are the names of the fields: one that is no name in GraphQL cannot be a field.
    private static void CheckNames(Type type, AthenaTable table)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.CanWrite))
        {
            if (!IsName(property.Name))
            {
                throw new InvalidOperationException(
                    $"The column `{property.GetCustomAttribute<AthenaColumnAttribute>()?.Name ?? property.Name}` of `{table.Name}` is the field `{property.Name}`, which is not a name in GraphQL: leave the column out of the table or rename it in the catalog.");
            }
        }
    }

    private static bool IsName(string name)
        => name.Length > 0 && (name[0] is '_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) && name.All(c => c is '_' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    private sealed record Snapshot(IReadOnlyList<AthenaEntityRegistration> Registrations, string Signature);
}

// Looks at the catalog at the time the options say, for every dynamic schema that has one.
internal sealed class AthenaSchemaRefreshService(IEnumerable<IAthenaSchemaRefresher> refreshers, ILogger<AthenaSchemaRefreshService>? logger = null) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(refreshers.OfType<AthenaSchemaModule>().Where(m => m.Interval is not null).Select(module => RunAsync(module, stoppingToken)));

    private async Task RunAsync(AthenaSchemaModule module, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(module.Interval!.Value);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await module.RefreshAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The schema that is there keeps serving; the next time may see the catalog again.
                    logger?.LogWarning(ex, "The tables of the dynamic schema could not be read from the catalog: the schema stays as it is");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
