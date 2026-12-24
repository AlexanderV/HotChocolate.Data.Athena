using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A class of queries in the queue of the gateway (PERF-14, <see cref="AthenaOptions.PriorityClasses"/>): <c>INTERACTIVE</c> for what
/// a person waits for, <c>REPORT</c> for what may take its time. The server says which workgroup the queries of the class run in
/// and where they stand in the queue; it assigns the class to an entity, a field, an operation or a user
/// (<see cref="AthenaSettings.Priority"/>); a client may choose a less urgent class for its request (<c>@athena(priority: REPORT)</c>).
/// </summary>
public sealed class AthenaPriorityClass
{
    /// <summary>
    /// The workgroup the queries of the class run in instead of <see cref="AthenaOptions.WorkGroup"/>; <c>null</c> keeps it.
    /// A workgroup that <c>WithWorkGroup</c> names for the query stays before this one. The client has no other way to change the workgroup.
    /// </summary>
    public string? WorkGroup { get; set; }

    /// <summary>
    /// The place in the queue: a free place goes to the waiting query of the class with the smallest rank first, the principals
    /// take turns among the same rank (<see cref="AthenaOptions.MaxConcurrentQueriesPerPrincipal"/>). A query without a class has rank 0.
    /// </summary>
    public int Rank { get; set; }

    /// <summary>
    /// How many queries of the class may run at once; the rest wait even when places are free, so the places beyond the cap stay for the
    /// other classes. <c>null</c>: no cap.
    /// </summary>
    public int? MaxConcurrentQueries { get; set; }

    /// <summary>
    /// A client may choose the class with <c>@athena(priority:)</c>. Off by default: a class is the server's. A client can still
    /// choose only a class that is not more urgent than the one the server assigned (a rank not smaller).
    /// </summary>
    public bool ClientSelectable { get; set; }
}

internal static partial class AthenaPriorities
{
    public const string TypeName = "AthenaPriority";

    // A name of a class is a name in the schema too.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    public static partial Regex ValidName();

    /// <summary>The class the server declared with this name, with the name it was declared with; both <c>null</c> for no name.</summary>
    /// <exception cref="InvalidOperationException">A name that is not declared.</exception>
    public static (string? Name, AthenaPriorityClass? Class) Find(AthenaOptions options, string? name)
    {
        if (name is null)
        {
            return (null, null);
        }

        foreach (var (declared, priority) in options.PriorityClasses)
        {
            if (string.Equals(declared, name, StringComparison.OrdinalIgnoreCase))
            {
                return (declared, priority);
            }
        }

        throw new InvalidOperationException($"The priority class \"{name}\" is not declared in {nameof(AthenaOptions)}.{nameof(AthenaOptions.PriorityClasses)}.");
    }

    /// <summary>
    /// The class of a query: <paramref name="assigned"/> (the server's: a layer, <c>WithPriority</c>) or, when the client chose
    /// <paramref name="chosen"/>, that one if the client may and it is not more urgent.
    /// </summary>
    /// <exception cref="GraphQLException">The client chose a class it may not.</exception>
    public static (string? Name, AthenaPriorityClass? Class) Resolve(AthenaOptions options, string? assigned, string? chosen)
    {
        var own = Find(options, assigned);

        if (chosen is null)
        {
            return own;
        }

        (string? Name, AthenaPriorityClass? Class) wanted;

        try
        {
            wanted = Find(options, chosen);
        }
        catch (InvalidOperationException)
        {
            throw Refused(AthenaErrorCodes.ArgumentOutOfRange, $"`@athena(priority:)` names a class that does not exist: {chosen}.");
        }

        if (!wanted.Class!.ClientSelectable)
        {
            throw Refused(AthenaErrorCodes.ArgumentNotAllowed, $"`@athena(priority: {chosen})` is not allowed: the class is not for clients to choose.");
        }

        if (wanted.Class.Rank < (own.Class?.Rank ?? 0))
        {
            throw Refused(
                AthenaErrorCodes.ArgumentNotAllowed,
                $"`@athena(priority: {chosen})` is not allowed: it is more urgent than the class the server gave the query.");
        }

        return wanted;
    }

    /// <summary>The classes a client may choose, with the names the schema has for them.</summary>
    public static IReadOnlyList<string> Selectable(IServiceProvider? schemaServices)
    {
        // The schema has services of its own, which do not hold what AddAthenaGateway registered.
        var services = schemaServices?.GetService(typeof(IRootServiceProviderAccessor)) is IRootServiceProviderAccessor root ? root.ServiceProvider : schemaServices;

        return services?.GetService(typeof(IOptions<AthenaOptions>)) is IOptions<AthenaOptions> options
            ? [.. options.Value.PriorityClasses.Where(c => c.Value.ClientSelectable).Select(c => EnumName(c.Key))]
            : [];
    }

    public static string EnumName(string name) => name.ToUpperInvariant();

    private static AthenaException Refused(string code, string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(code).Build());
}

/// <summary>The classes a client may choose, as the enum of <c>@athena(priority:)</c>; the server's classes make its values.</summary>
internal sealed class AthenaPriorityType : EnumType
{
    protected override void Configure(IEnumTypeDescriptor descriptor)
    {
        descriptor.Name(AthenaPriorities.TypeName).Description("A class of queries in the queue of the gateway that a client may choose.");

        foreach (var name in AthenaPriorities.Selectable(descriptor.Extend().Context.Services))
        {
            descriptor.Value(name);
        }
    }
}
