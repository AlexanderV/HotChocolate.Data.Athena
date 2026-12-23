using System.Collections;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The names of the values in the log scope of a statement (OBS-09, <see cref="AthenaOptions.LogScopes"/>). The scope is a list of
/// <c>KeyValuePair&lt;string, object?&gt;</c>, which is what logging providers that print or forward scopes (the console with
/// <c>IncludeScopes</c>, Serilog, OpenTelemetry) know how to read; a value that does not exist is left out, not set to <c>null</c>.
/// </summary>
public static class AthenaLogScopeKeys
{
    /// <summary>The name of the GraphQL operation, as in the OpenTelemetry conventions for GraphQL; left out for an anonymous operation.</summary>
    public const string OperationName = "graphql.operation.name";

    /// <summary><c>query</c>, <c>mutation</c> or <c>subscription</c>, as in the OpenTelemetry conventions for GraphQL.</summary>
    public const string OperationType = "graphql.operation.type";

    /// <summary>The coordinates of the field the statement is made for: <c>Query.orders</c>.</summary>
    public const string Field = "athena.field";

    /// <summary>The names from the root of the response down to the field, without indexes: <c>orders.items</c>.</summary>
    public const string Path = "athena.path";

    /// <summary>The workgroup the statement runs in; left out when the statement names none and the options name none.</summary>
    public const string WorkGroup = "athena.workgroup";

    /// <summary>The tenant or user of <c>AddAthenaPrincipal</c>; only with <see cref="AthenaOptions.LogScopePrincipal"/>.</summary>
    public const string Principal = "athena.principal";

    /// <summary>
    /// The longest a value of the scope is: a longer one is cut and ends with <c>…</c>. The operation name and the path come from
    /// the document of the client, the principal from the application.
    /// </summary>
    public const int MaxValueLength = 256;
}

/// <summary>
/// What the log lines of the gateway say about the statement they are written for: the operation, the field, the workgroup and, when
/// the server wants it, the principal. Opened with <c>ILogger.BeginScope</c> around the execution of a statement; lines written below it
/// in the same flow, the ones of the runner and of the cache among them, carry it.
/// </summary>
internal sealed class AthenaLogScope : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly KeyValuePair<string, object?>[] _items;

    private AthenaLogScope(KeyValuePair<string, object?>[] items) => _items = items;

    public int Count => _items.Length;

    public KeyValuePair<string, object?> this[int index] => _items[index];

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>What a provider that cannot read the pairs prints: <c>key=value, key=value</c>.</summary>
    public override string ToString() => string.Join(", ", _items.Select(item => $"{item.Key}={item.Value}"));

    /// <summary>
    /// Whether a scope is worth opening: it is switched on and the logger writes something at all. The gateway logs nothing above
    /// <see cref="LogLevel.Error"/>, so a logger that is off for it has no line to put the scope on, and nothing is made.
    /// </summary>
    internal static bool IsEnabled(ILogger? logger, AthenaOptions options)
        => options.LogScopes && logger is not null && logger.IsEnabled(LogLevel.Error);

    /// <summary>
    /// Opens the scope of a statement; <c>null</c> when there is none to open: scopes are off, the logger is off, or nothing is known
    /// about the statement. A statement without an origin (a query of the factory, outside of a field) has the workgroup and the principal.
    /// </summary>
    internal static IDisposable? Begin(ILogger? logger, AthenaOptions options, AthenaAuditOrigin? origin, string? workGroup, string? principal)
    {
        if (!IsEnabled(logger, options))
        {
            return null;
        }

        var items = new List<KeyValuePair<string, object?>>(6);

        if (origin is not null)
        {
            if (origin.Operation is { } operation)
            {
                items.Add(new(AthenaLogScopeKeys.OperationName, Shorten(operation)));
            }

            if (origin.OperationType is { } operationType)
            {
                items.Add(new(AthenaLogScopeKeys.OperationType, operationType));
            }

            items.Add(new(AthenaLogScopeKeys.Field, Shorten(origin.Field)));
            items.Add(new(AthenaLogScopeKeys.Path, Shorten(origin.Path)));
        }

        if (workGroup is not null)
        {
            items.Add(new(AthenaLogScopeKeys.WorkGroup, Shorten(workGroup)));
        }

        // The principal may be personal data, and the logs go further than the audit does.
        if (options.LogScopePrincipal && principal is not null)
        {
            items.Add(new(AthenaLogScopeKeys.Principal, Shorten(principal)));
        }

        if (items.Count == 0)
        {
            return null;
        }

        try
        {
            return logger!.BeginScope(new AthenaLogScope([.. items]));
        }
        catch (Exception)
        {
            // A provider that cannot open a scope must not take the query down with it.
            return null;
        }
    }

    // A value is one line of at most MaxValueLength characters: the client chooses the name of the operation and the aliases of the path.
    internal static string Shorten(string value)
    {
        var text = value.Any(char.IsControl) ? string.Concat(value.Select(c => char.IsControl(c) ? '?' : c)) : value;

        if (text.Length <= AthenaLogScopeKeys.MaxValueLength)
        {
            return text;
        }

        var length = AthenaLogScopeKeys.MaxValueLength - 1;

        // A pair of surrogates is one character: it is not cut in two.
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return string.Concat(text.AsSpan(0, length), "…");
    }
}
