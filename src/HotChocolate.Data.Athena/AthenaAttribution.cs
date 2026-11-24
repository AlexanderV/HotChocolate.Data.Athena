using System.Text;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the comment at the start of a query tells about who asked, see <see cref="AthenaOptions.Attribution"/>.
/// The comment shows in the history of queries of Athena and in CloudTrail, where the query text is the only
/// thing that links a query to a user, an operation and a request.
/// </summary>
/// <remarks>
/// Athena reuses the result of a query only when the text of the new one is the same, comment included
/// (<see cref="AthenaOptions.ResultReuseMaxAge"/>). <see cref="Application"/>, <see cref="Operation"/> and
/// <see cref="Field"/> are the same for every request of a kind and keep the reuse; <see cref="Principal"/>
/// splits it by tenant, <see cref="User"/> and <see cref="TraceId"/> end it, because they differ for every user or
/// request. The cache and the merging of equal queries in the gateway do not look at the comment.
/// </remarks>
[Flags]
public enum AthenaAttribution
{
    /// <summary>No comment.</summary>
    None = 0,

    /// <summary><see cref="AthenaOptions.AttributionApplication"/>.</summary>
    Application = 1,

    /// <summary>The name of the GraphQL operation, when it has one.</summary>
    Operation = 2,

    /// <summary>The field of the query, like <c>Query.orders</c>.</summary>
    Field = 4,

    /// <summary>The tenant or user the request runs for, see <see cref="IAthenaPrincipalProvider"/>.</summary>
    Principal = 8,

    /// <summary>The name of the authenticated user (<c>ClaimsPrincipal.Identity.Name</c>).</summary>
    User = 16,

    /// <summary>The id of the W3C trace of the request, to find the request that sent the query.</summary>
    TraceId = 32,

    /// <summary>The parts that do not end the reuse of results: <see cref="Application"/>, <see cref="Operation"/> and <see cref="Field"/>.</summary>
    Stable = Application | Operation | Field,

    /// <summary>Everything.</summary>
    All = Stable | Principal | User | TraceId
}

internal static class AthenaAttributionComment
{
    /// <summary>The longest a value is; a client chooses the name of an operation.</summary>
    public const int MaxValueLength = 64;

    public static string? Create(
        AthenaAttribution parts,
        string? application,
        string? operation,
        string? field,
        string? principal,
        string? user,
        string? traceId)
    {
        var text = new StringBuilder();

        Add(text, parts, AthenaAttribution.Application, "app", application);
        Add(text, parts, AthenaAttribution.Operation, "op", operation);
        Add(text, parts, AthenaAttribution.Field, "field", field);
        Add(text, parts, AthenaAttribution.Principal, "principal", principal);
        Add(text, parts, AthenaAttribution.User, "user", user);
        Add(text, parts, AthenaAttribution.TraceId, "trace", traceId);

        return text.Length == 0 ? null : $"/* athena-gateway{text} */";
    }

    private static void Add(StringBuilder text, AthenaAttribution parts, AthenaAttribution part, string name, string? value)
    {
        if ((parts & part) == 0 || string.IsNullOrEmpty(value))
        {
            return;
        }

        text.Append(' ').Append(name).Append('=');

        // A value may come from a client, and the comment must not end before its own end: letters, digits and a few
        // marks are kept, everything else, spaces and the characters of comments and quotes included, becomes '_'.
        foreach (var c in value.Length > MaxValueLength ? value[..MaxValueLength] : value)
        {
            text.Append(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or ':' or '@' or '-' ? c : '_');
        }
    }
}
