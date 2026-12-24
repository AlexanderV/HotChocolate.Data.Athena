using System.Text.RegularExpressions;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HotChocolate.Data.Athena;

/// <summary>Who asks for a table of a set: told to the rule that may close a table to some principals.</summary>
/// <param name="Principal">The tenant or user of the request, <c>null</c> for nobody in particular.</param>
/// <param name="Services">The services of the request.</param>
public sealed record AthenaTableAccess(string? Principal, IServiceProvider Services);

/// <summary>
/// The tables a server allows a query to read in place of one another: one table for each tenant, or the data sets
/// (<c>EU</c>, <c>US</c>) a client may choose from. The names are written by the server; what a client sends is only
/// compared with the keys, and never becomes a part of a name.
/// </summary>
public sealed class AthenaTableSet
{
    internal AthenaTableSet(
        string name,
        IReadOnlyDictionary<string, AthenaTableSetBuilder.Entry> entries,
        string? defaultKey,
        Func<string, string?> principalKey)
    {
        Name = name;
        Entries = entries;
        DefaultKey = defaultKey;
        PrincipalKey = principalKey;
    }

    /// <summary>The name of the set, as <c>context.AthenaDataset("orders")</c> says it.</summary>
    public string Name { get; }

    /// <summary>The keys, in the order they were declared: the values a client may choose from.</summary>
    public IReadOnlyCollection<string> Keys => [.. Entries.Keys];

    internal IReadOnlyDictionary<string, AthenaTableSetBuilder.Entry> Entries { get; }

    internal string? DefaultKey { get; }

    internal Func<string, string?> PrincipalKey { get; }

    /// <summary>The name of the enum type of the schema that lists <see cref="Keys"/>.</summary>
    public string TypeName => AthenaTableSetBuilder.TypeNameOf(Name);
}

/// <summary>Declares the tables of an <see cref="AthenaTableSet"/>.</summary>
public sealed partial class AthenaTableSetBuilder
{
    internal sealed record Entry(AthenaTable Table, Func<AthenaTableAccess, bool>? Allow);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private string? _default;
    private Func<string, string?> _principalKey = principal => principal;

    /// <summary>
    /// Adds a table. <paramref name="key"/> is what a client names in the argument and a principal is compared with:
    /// it has to be a name of a value of GraphQL (letters, digits and underscores, not starting with a digit).
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="table">The table.</param>
    /// <param name="allow">
    /// Closes the table to some principals: it is told who asks and returns whether they may use the table.
    /// A closed table is refused like one that is not in the set.
    /// </param>
    public AthenaTableSetBuilder Table(string key, AthenaTable table, Func<AthenaTableAccess, bool>? allow = null)
    {
        if (string.IsNullOrEmpty(key) || !KeyName().IsMatch(key))
        {
            throw new ArgumentException(
                $"The key \"{key}\" is not a name of a value of GraphQL: use letters, digits and underscores, and do not start with a digit.",
                nameof(key));
        }

        if (!_entries.TryAdd(key, new Entry(table, allow)))
        {
            throw new ArgumentException($"The key \"{key}\" is declared twice.", nameof(key));
        }

        return this;
    }

    /// <summary>
    /// The key of the table for a request that names none and whose principal has none (also a request without a
    /// principal). Without it such a request is refused.
    /// </summary>
    public AthenaTableSetBuilder Default(string key)
    {
        _default = key;

        return this;
    }

    /// <summary>
    /// How a principal maps to a key when the client names none: the principal itself unless this says otherwise.
    /// Returns <c>null</c> for a principal that has no table of its own.
    /// </summary>
    public AthenaTableSetBuilder ForPrincipal(Func<string, string?> keyOf)
    {
        ArgumentNullException.ThrowIfNull(keyOf);
        _principalKey = keyOf;

        return this;
    }

    internal AthenaTableSet Build(string name)
    {
        if (string.IsNullOrEmpty(name) || !SetName().IsMatch(name))
        {
            throw new ArgumentException(
                $"The name \"{name}\" of the set is not usable: it makes the name of a type of the schema, use letters, digits and underscores.",
                nameof(name));
        }

        if (_entries.Count == 0)
        {
            throw new InvalidOperationException($"The set \"{name}\" has no table.");
        }

        if (_default is not null && !_entries.ContainsKey(_default))
        {
            throw new InvalidOperationException($"The default key \"{_default}\" of the set \"{name}\" is not one of its keys.");
        }

        return new AthenaTableSet(name, new Dictionary<string, Entry>(_entries, StringComparer.Ordinal), _default, _principalKey);
    }

    // OrdersDataset, SalesOrdersDataset.
    internal static string TypeNameOf(string setName)
        => string.Concat(setName.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part[1..])) + "Dataset";

    [GeneratedRegex("^[_A-Za-z][_0-9A-Za-z]*$")]
    private static partial Regex KeyName();

    [GeneratedRegex("^[A-Za-z][_0-9A-Za-z]*$")]
    private static partial Regex SetName();
}

/// <summary>Picks the table of a query from the sets the server declared.</summary>
public interface IAthenaTables
{
    /// <summary>
    /// The table a query of the current request reads from <paramref name="set"/>: the one <paramref name="dataset"/> names,
    /// else the one of the principal, else the default of the set.
    /// </summary>
    /// <param name="set">The name of the set; the server wrote it, a client does not choose it.</param>
    /// <param name="dataset">The key the client chose from the list of the set, <c>null</c> when it chose none.</param>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.DatasetNotAvailable"/>: there is no such key, the table is closed to the principal, or there is no table for the request.
    /// </exception>
    /// <exception cref="InvalidOperationException">The server declared no set with this name.</exception>
    AthenaTable Select(string set, string? dataset = null);
}

internal sealed class AthenaTables : IAthenaTables
{
    private readonly Dictionary<string, AthenaTableSet> _sets = new(StringComparer.Ordinal);
    private readonly AthenaRequestScope? _scope;
    private readonly IServiceProvider _services;

    public AthenaTables(IEnumerable<AthenaTableSet> sets, IServiceProvider services, AthenaRequestScope? scope = null)
    {
        _services = services;
        _scope = scope;

        foreach (var set in sets)
        {
            if (!_sets.TryAdd(set.Name, set))
            {
                throw new InvalidOperationException($"The table set \"{set.Name}\" is declared twice.");
            }
        }
    }

    public AthenaTable Select(string set, string? dataset = null)
    {
        if (!_sets.TryGetValue(set, out var tableSet))
        {
            throw new InvalidOperationException($"No table set named \"{set}\" is declared: use AddAthenaTableSet.");
        }

        var principal = _scope?.Principal;
        var key = dataset;

        if (key is null)
        {
            // A principal that has no table of its own is a request that names none: the default of the set.
            var own = principal is null ? null : tableSet.PrincipalKey(principal);

            key = own is not null && tableSet.Entries.ContainsKey(own) ? own : tableSet.DefaultKey;
        }

        // The same answer for a key that is not in the list, a table that is closed to the principal and a request that
        // has no table: nobody learns which keys or names exist.
        if (key is null
            || !tableSet.Entries.TryGetValue(key, out var entry)
            || entry.Allow is { } allow && !allow(new AthenaTableAccess(principal, _services)))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The data set is not available.")
                .SetCode(AthenaErrorCodes.DatasetNotAvailable)
                .Build());
        }

        return entry.Table;
    }
}

/// <summary>
/// Gives a field the argument <c>dataset</c>, an enum of the keys of a table set (<see cref="AthenaTableSet.TypeName"/>),
/// so that a client chooses a table from the list the server declared and nothing else.
/// <c>context.AthenaDataset("orders")</c> reads it. The set has to be declared on the schema builder with
/// <c>AddAthenaTableSet</c>, which adds the enum.
/// </summary>
/// <param name="set">The name of the set.</param>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class AthenaDatasetAttribute(string set) : ObjectFieldDescriptorAttribute
{
    /// <summary>The argument of the field.</summary>
    public const string ArgumentName = "dataset";

    /// <summary>The name of the set.</summary>
    public string Set { get; } = set;

    protected override void OnConfigure(IDescriptorContext context, IObjectFieldDescriptor descriptor, System.Reflection.MemberInfo? member)
        => descriptor.Argument(
            ArgumentName,
            argument => argument
                .Type(new HotChocolate.Language.NamedTypeNode(AthenaTableSetBuilder.TypeNameOf(Set)))
                .Description("The data set to read: one of the values the server offers. Without it the data set of the caller is read."));
}

/// <summary>Reads the table of a field from a table set.</summary>
public static class AthenaTableSetResolverExtensions
{
    /// <summary>
    /// The table of the query of this field: the data set the client chose with the argument of
    /// <see cref="AthenaDatasetAttribute"/>, else the one of the principal, else the default of the set.
    /// </summary>
    /// <exception cref="GraphQLException"><see cref="AthenaErrorCodes.DatasetNotAvailable"/></exception>
    public static AthenaTable AthenaDataset(this IResolverContext context, string set)
    {
        var dataset = context.Selection.Field.Arguments.ContainsField(AthenaDatasetAttribute.ArgumentName)
            ? context.ArgumentValue<string?>(AthenaDatasetAttribute.ArgumentName)
            : null;

        return context.RequestServices.GetRequiredService<IAthenaTables>().Select(set, dataset);
    }
}

internal static class AthenaTableSetRegistration
{
    public static IServiceCollection Add(IServiceCollection services, string name, Action<AthenaTableSetBuilder> configure)
        => Add(services, name, configure, out _);

    public static IServiceCollection Add(IServiceCollection services, string name, Action<AthenaTableSetBuilder> configure, out AthenaTableSet set)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new AthenaTableSetBuilder();
        configure(builder);
        set = builder.Build(name);

        services.AddSingleton(set);
        services.TryAddScoped<IAthenaTables>(sp => ActivatorUtilities.CreateInstance<AthenaTables>(sp, sp.GetRequiredService<AthenaScopeLink>().Scope));

        return services;
    }
}
