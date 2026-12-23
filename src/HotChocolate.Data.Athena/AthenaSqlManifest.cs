using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.PersistedOperations;

namespace HotChocolate.Data.Athena;

/// <summary>What the manifest does besides what the operations say (SEC-16).</summary>
public sealed class AthenaSqlManifestOptions
{
    /// <summary>
    /// Show the SQL as it would be sent, with the values of filters, row filters and masks, and the execution parameters. Off by default:
    /// the manifest is meant to be committed, and a statement holds what the server put into it (the tenant of a row filter, the salt of a
    /// mask), so every value is replaced by <c>?</c>, the way the logs show statements (<see cref="AthenaExplainAccess.Statements"/>).
    /// </summary>
    public bool IncludeValues { get; set; }

    /// <summary>
    /// An operation that has an id and a text is sent by its id, so that the store of persisted operations of the schema is what is checked.
    /// Off by default: the operation is sent by its text.
    /// </summary>
    public bool ById { get; set; }
}

/// <summary>How an operation of the manifest stands (SEC-16).</summary>
public static class AthenaManifestStatus
{
    /// <summary>The guards let every field of the operation through, for these variables and this user.</summary>
    public const string Allowed = "allowed";

    /// <summary>The guards refused a field of the operation: its entry has the code.</summary>
    public const string Refused = "refused";

    /// <summary>The operation could not be made into a request: the document is not valid for the schema, the persisted operation is not in the store, a variable is missing.</summary>
    public const string Invalid = "invalid";
}

/// <summary>The manifest of the SQL the gateway builds for the operations of an application (SEC-16).</summary>
public sealed class AthenaSqlManifest
{
    /// <summary>The value of <see cref="Format"/>.</summary>
    public const string FormatName = "athena-sql-manifest";

    /// <summary>The version of the layout of the manifest.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The key of the global state that tells a request it makes the manifest; only the server writes it.</summary>
    internal const string StateKey = "HotChocolate.Data.Athena.Manifest";

    private const string UserKey = "ClaimsPrincipal";

    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // `'acme'` stays `'acme'`: the text is read in a review.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Always <see cref="FormatName"/>.</summary>
    public string Format { get; init; } = FormatName;

    /// <summary>The version of the layout, <see cref="CurrentVersion"/>.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>The operations, ordered by name.</summary>
    public IReadOnlyList<AthenaManifestOperationEntry> Operations { get; init; } = [];

    /// <summary>
    /// Makes the manifest of <paramref name="operations"/> on the schema of <paramref name="executor"/>: every operation is run as a
    /// request that goes through all the guards of the gateway (the rights to columns, filters of rows, the partition check, the limits of
    /// filters and arguments, the budget of the request), builds its statements and stops there. Nothing is sent to Athena, not even
    /// <c>EXPLAIN</c>, the cache is not read or written, and there is no audit entry. The operations of the manifest are ordered by name, and
    /// everything below them in an order that does not depend on how the fields happened to run, so that the text can be committed and
    /// compared.
    /// </summary>
    /// <param name="executor">The executor of the schema of the application, built as the application builds it.</param>
    /// <param name="operations">The operations.</param>
    /// <param name="options">What the manifest shows; the defaults when <c>null</c>.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <exception cref="ArgumentException">An operation has neither an id nor a text, or two operations have the same name.</exception>
    public static async Task<AthenaSqlManifest> GenerateAsync(
        IRequestExecutor executor,
        IEnumerable<AthenaManifestOperation> operations,
        AthenaSqlManifestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(operations);

        options ??= new AthenaSqlManifestOptions();
        var list = operations.ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id is null && list[i].Query is null)
            {
                throw new ArgumentException($"The operation `{list[i].Key(i)}` has neither an id nor a text.", nameof(operations));
            }

            if (!seen.Add(list[i].Key(i)))
            {
                throw new ArgumentException($"Two operations are named `{list[i].Key(i)}`: give them names of their own (`Name`).", nameof(operations));
            }
        }

        var entries = new List<AthenaManifestOperationEntry>();

        for (var i = 0; i < list.Count; i++)
        {
            entries.Add(await RunAsync(executor, list[i], list[i].Key(i), options, cancellationToken));
        }

        return new AthenaSqlManifest { Operations = [.. entries.OrderBy(e => e.Name, StringComparer.Ordinal)] };
    }

    /// <summary>The manifest as JSON: indented, with LF line ends, properties in a fixed order and without what is empty.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, s_json).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    /// <summary>
    /// Compares a manifest that was written earlier (<paramref name="expected"/>, for example the file in the repository) with the one
    /// that was made now (<paramref name="actual"/>). Operations are matched by name, fields by path, statements by their SQL, so that one
    /// change is one difference.
    /// </summary>
    /// <returns>The differences, in the order of the manifest; empty when the manifests say the same.</returns>
    /// <exception cref="InvalidOperationException">A text is not JSON.</exception>
    public static IReadOnlyList<AthenaManifestDifference> Compare(string expected, string actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        var differences = new List<AthenaManifestDifference>();
        AthenaManifestComparer.Compare(Parse(expected, "the expected manifest"), Parse(actual, "the manifest that was made"), string.Empty, null, differences);

        return differences;
    }

    private static JsonNode? Parse(string json, string what)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{what} is not JSON: {ex.Message}", ex);
        }
    }

    private static async Task<AthenaManifestOperationEntry> RunAsync(
        IRequestExecutor executor,
        AthenaManifestOperation operation,
        string name,
        AthenaSqlManifestOptions options,
        CancellationToken cancellationToken)
    {
        var collector = new AthenaManifestCollector(options.IncludeValues);
        var variables = operation.Variables is { Count: > 0 } ? Canonical(JsonSerializer.SerializeToNode(operation.Variables)) : null;
        var builder = OperationRequestBuilder.New();

        if (operation.Query is not null && !(options.ById && operation.Id is not null))
        {
            builder.SetDocument(operation.Query);
        }
        else
        {
            builder.SetDocumentId(new OperationDocumentId(operation.Id!));
        }

        if (operation.OperationName is not null)
        {
            builder.SetOperationName(operation.OperationName);
        }

        if (variables is not null)
        {
            builder.SetVariableValues(variables.ToJsonString());
        }

        builder.SetGlobalState(StateKey, collector);

        if (operation.Principal is { } principal)
        {
            builder.SetGlobalState(AthenaCacheWarmup.PrincipalKey, principal);
        }

        if (operation.User is { } user)
        {
            builder.SetGlobalState(UserKey, user);
        }

        operation.Configure?.Invoke(builder);

        var errors = new List<(string? Path, string? Code, string Message)>();
        JsonElement? data = null;
        JsonDocument? response = null;

        var result = await executor.ExecuteAsync(builder.Build(), cancellationToken);

        try
        {
            switch (result)
            {
                case OperationResult single:
                    Add(errors, single.Errors);
                    response = JsonDocument.Parse(single.ToJson());
                    data = response.RootElement.TryGetProperty("data", out var root) && root.ValueKind == JsonValueKind.Object ? root : null;
                    break;

                case ResponseStream stream:
                    // A response in parts (`@defer`): the statements of every part are collected, what is below a list is not looked for.
                    await foreach (var part in stream.ReadResultsAsync().WithCancellation(cancellationToken))
                    {
                        Add(errors, part.Errors);
                    }

                    break;
            }
        }
        finally
        {
            await result.DisposeAsync();
        }

        using (response)
        {
            var statements = collector.Statements;
            var budget = collector.Scope?.ManifestBudget;
            var notReached = data is { } body ? await NotReachedAsync(executor, operation, body, cancellationToken) : null;

            return Entry(operation, name, variables, collector, statements, errors, budget, notReached);
        }
    }

    private static void Add(List<(string? Path, string? Code, string Message)> errors, IEnumerable<IError>? found)
    {
        foreach (var error in found ?? [])
        {
            // The indices of a list are left out: the same field of every row is one field.
            var path = error.Path is { } p ? string.Join('.', p.ToList().OfType<string>()) : null;

            errors.Add((path is { Length: > 0 } ? path : null, error.Code, error.Message));
        }
    }

    private static AthenaManifestOperationEntry Entry(
        AthenaManifestOperation operation,
        string name,
        JsonNode? variables,
        AthenaManifestCollector collector,
        IReadOnlyList<AthenaManifestStatementRecord> statements,
        List<(string? Path, string? Code, string Message)> errors,
        (long? MaxScannedBytes, int? MaxQueries, string? OperationHash, bool Known)? budget,
        IReadOnlyList<string>? notReached)
    {
        // What went wrong without a field to blame: the request could not be made (validation, a missing variable, an unknown id).
        var requestErrors = errors.Where(e => e.Path is null).Select(e => new AthenaManifestError { Code = e.Code, Message = e.Message }).ToArray();

        var fields = new List<AthenaManifestField>();

        foreach (var group in statements.GroupBy(s => s.Path).Select(g => (g.Key, Statements: g.AsEnumerable()))
            .Concat(errors.Where(e => e.Path is not null && statements.All(s => s.Path != e.Path)).Select(e => e.Path).Distinct().Select(p => (Key: p, Statements: Enumerable.Empty<AthenaManifestStatementRecord>()))))
        {
            var fieldErrors = errors
                .Where(e => e.Path is not null && e.Path == group.Key)
                .Select(e => new AthenaManifestError { Code = e.Code, Message = e.Message })
                .DistinctBy(e => (e.Code, e.Message))
                .OrderBy(e => e.Code, StringComparer.Ordinal)
                .ThenBy(e => e.Message, StringComparer.Ordinal)
                .ToArray();

            fields.Add(new AthenaManifestField
            {
                Path = group.Key,
                Verdict = fieldErrors.Length == 0 ? AthenaManifestStatus.Allowed : AthenaManifestStatus.Refused,
                Errors = fieldErrors.Length == 0 ? null : fieldErrors,
                Statements = [.. group.Statements
                    .Select(s => new AthenaManifestStatement
                    {
                        Sql = s.Sql,
                        Parameters = s.Parameters.Count == 0 ? null : [.. s.Parameters],
                        WorkGroup = s.WorkGroup,
                        Tables = s.Tables.Count == 0 ? null : [.. s.Tables],
                        PartitionColumns = s.PartitionColumns.Count == 0 ? null : [.. s.PartitionColumns],
                        RestrictedPartitionColumns = s.PartitionColumns.Count == 0 ? null : [.. s.RestrictedPartitionColumns],
                        FullScan = s.FullScan ? true : null,
                        EstimatedScanBytes = s.EstimatedScanBytes
                    })
                    .OrderBy(s => s.Sql, StringComparer.Ordinal)
                    .ThenBy(s => string.Join('\u001f', s.Parameters ?? []), StringComparer.Ordinal)]
            });
        }

        var ordered = fields.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var statementCount = ordered.Sum(f => f.Statements.Count);
        var estimates = ordered.SelectMany(f => f.Statements).Select(s => s.EstimatedScanBytes).Where(e => e is not null).ToArray();

        return new AthenaManifestOperationEntry
        {
            Name = name,
            Id = operation.Id,
            OperationName = operation.OperationName,
            Hash = budget?.OperationHash is { Length: > 0 } hash ? hash : null,
            Principal = operation.Principal,
            User = operation.User is { } user ? Describe(user) : null,
            Variables = variables,
            Status = requestErrors.Length > 0 ? AthenaManifestStatus.Invalid
                : ordered.Any(f => f.Verdict != AthenaManifestStatus.Allowed) ? AthenaManifestStatus.Refused
                : AthenaManifestStatus.Allowed,
            Errors = requestErrors.Length == 0 ? null : [.. requestErrors.OrderBy(e => e.Code, StringComparer.Ordinal).ThenBy(e => e.Message, StringComparer.Ordinal)],
            Fields = ordered.Length == 0 ? null : ordered,
            NotReached = notReached is { Count: > 0 } ? notReached : null,
            Budget = budget is { Known: true } known
                ? new AthenaManifestBudget
                {
                    MaxScannedBytes = known.MaxScannedBytes,
                    MaxQueries = known.MaxQueries,
                    Statements = statementCount,
                    EstimatedScanBytes = estimates.Length == 0 ? null : estimates.Aggregate(0L, (sum, e) => e!.Value > long.MaxValue - sum ? long.MaxValue : sum + e.Value)
                }
                : null
        };
    }

    // What the dry run did not reach: the fields below a list. The lists of a dry run are empty, so the document is read next to the
    // data it got, and a field that has fields of its own and sits under an empty list is one that was not run.
    private static async Task<IReadOnlyList<string>?> NotReachedAsync(
        IRequestExecutor executor,
        AthenaManifestOperation operation,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        var text = operation.Query ?? await ReadStoredAsync(executor, operation.Id, cancellationToken);

        if (text is null)
        {
            return null;
        }

        DocumentNode document;

        try
        {
            document = Utf8GraphQLParser.Parse(text);
        }
        catch (SyntaxException)
        {
            return null;
        }

        var operations = document.Definitions.OfType<OperationDefinitionNode>().ToArray();
        var chosen = operation.OperationName is { } wanted
            ? operations.FirstOrDefault(o => o.Name?.Value == wanted)
            : operations.Length == 1 ? operations[0] : null;

        if (chosen is null)
        {
            return null;
        }

        var found = new SortedSet<string>(StringComparer.Ordinal);
        new AthenaNotReached(document.Definitions.OfType<FragmentDefinitionNode>().ToDictionary(f => f.Name.Value, StringComparer.Ordinal), found)
            .Walk(chosen.SelectionSet, data, string.Empty);

        return [.. found];
    }

    private static async Task<string?> ReadStoredAsync(IRequestExecutor executor, string? id, CancellationToken cancellationToken)
    {
        if (id is null || executor.Schema.Services.GetService(typeof(IOperationDocumentStorage)) is not IOperationDocumentStorage storage)
        {
            return null;
        }

        try
        {
            return await storage.TryReadAsync(new OperationDocumentId(id), cancellationToken) switch
            {
                OperationDocumentSourceText source => source.AsSpan().ToString(),
                OperationDocument stored => stored.Document.ToString(),
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static AthenaManifestUser Describe(ClaimsPrincipal user)
    {
        var claims = user.Claims.ToArray();
        var roleType = user.Identities.FirstOrDefault()?.RoleClaimType ?? ClaimTypes.Role;
        var roles = claims.Where(c => c.Type == roleType).Select(c => c.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var others = claims
            .Where(c => c.Type != roleType && c.Type != ClaimTypes.Name)
            .GroupBy(c => c.Type, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

        return new AthenaManifestUser
        {
            Name = user.Identity?.Name,
            Roles = roles.Length == 0 ? null : roles,
            Claims = others.Count == 0 ? null : others
        };
    }

    // The keys of an object in the order of their names, at every depth: the same variables are the same text.
    private static JsonNode? Canonical(JsonNode? node)
        => node switch
        {
            JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value?.DeepClone())))),
            JsonArray a => new JsonArray([.. a.Select(i => Canonical(i?.DeepClone()))]),
            _ => node?.DeepClone()
        };
}

/// <summary>One operation in the manifest (SEC-16).</summary>
public sealed class AthenaManifestOperationEntry
{
    /// <summary>The name of the operation: what the manifest is matched by.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The id of the persisted operation.</summary>
    public string? Id { get; init; }

    /// <summary>The operation of the document that was run.</summary>
    public string? OperationName { get; init; }

    /// <summary>
    /// The hash Hot Chocolate gives the document, the key of <see cref="AthenaOptions.Operations"/> (COST-18). Known when a field of the
    /// operation made a query: before that the gateway has not read the operation.
    /// </summary>
    public string? Hash { get; init; }

    /// <summary>The principal of the gateway the operation was checked for.</summary>
    public string? Principal { get; init; }

    /// <summary>The user the operation was checked for.</summary>
    public AthenaManifestUser? User { get; init; }

    /// <summary>The variables the operation was run with, keys in the order of their names.</summary>
    public JsonNode? Variables { get; init; }

    /// <summary>One of <see cref="AthenaManifestStatus"/>.</summary>
    public string Status { get; init; } = AthenaManifestStatus.Allowed;

    /// <summary>What went wrong with the request as a whole, with no field to blame: the operation is <see cref="AthenaManifestStatus.Invalid"/>.</summary>
    public IReadOnlyList<AthenaManifestError>? Errors { get; init; }

    /// <summary>The fields that made statements or were refused, by path.</summary>
    public IReadOnlyList<AthenaManifestField>? Fields { get; init; }

    /// <summary>
    /// The fields of the selection that have fields of their own and sit under a list, which a dry run returns empty: what they read (a
    /// relation, a nested connection) is not built, so it is not in <see cref="Fields"/>. A field of a row that is a structure is among them too.
    /// </summary>
    public IReadOnlyList<string>? NotReached { get; init; }

    /// <summary>What the operation may spend and what is known of its statements.</summary>
    public AthenaManifestBudget? Budget { get; init; }
}

/// <summary>The user an operation was checked for (SEC-16).</summary>
public sealed class AthenaManifestUser
{
    /// <summary>The name of the user.</summary>
    public string? Name { get; init; }

    /// <summary>The roles of the user, in the order of their names.</summary>
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>The other claims of the user by type, values in the order of their names.</summary>
    public IReadOnlyDictionary<string, string[]>? Claims { get; init; }
}

/// <summary>A refusal or an error of the request (SEC-16).</summary>
public sealed class AthenaManifestError
{
    /// <summary>The code of the error, such as <see cref="AthenaErrorCodes.PartitionFilterRequired"/>; <c>null</c> for an error without one.</summary>
    public string? Code { get; init; }

    /// <summary>The message of the error.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>A field of an operation that made statements or was refused (SEC-16).</summary>
public sealed class AthenaManifestField
{
    /// <summary>The path of the field in the response (aliases, no indices); <c>null</c> for statements that came from a factory (<see cref="IAthenaQueryFactory"/>), which have no field.</summary>
    public string? Path { get; init; }

    /// <summary><see cref="AthenaManifestStatus.Allowed"/>, or <see cref="AthenaManifestStatus.Refused"/> when the field has an error.</summary>
    public string Verdict { get; init; } = AthenaManifestStatus.Allowed;

    /// <summary>Why the field was refused.</summary>
    public IReadOnlyList<AthenaManifestError>? Errors { get; init; }

    /// <summary>The statements the field made, by their SQL; a statement the field made before it was refused is here too.</summary>
    public IReadOnlyList<AthenaManifestStatement> Statements { get; init; } = [];
}

/// <summary>A statement the gateway builds for a field (SEC-16).</summary>
public sealed class AthenaManifestStatement
{
    /// <summary>The SQL; the values of the filters are <c>?</c> unless <see cref="AthenaSqlManifestOptions.IncludeValues"/> is on.</summary>
    public string Sql { get; init; } = string.Empty;

    /// <summary>The execution parameters of the statement; only with <see cref="AthenaSqlManifestOptions.IncludeValues"/>.</summary>
    public IReadOnlyList<string>? Parameters { get; init; }

    /// <summary>The workgroup of the statement when it is not the default one.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>The tables the statement reads.</summary>
    public IReadOnlyList<string>? Tables { get; init; }

    /// <summary>The partition columns of the table, as declared; only when there are some.</summary>
    public IReadOnlyList<string>? PartitionColumns { get; init; }

    /// <summary>The partition columns the filter narrows: the cost hint that needs no run. Empty list means a scan of every partition.</summary>
    public IReadOnlyList<string>? RestrictedPartitionColumns { get; init; }

    /// <summary>The query was allowed to scan every partition (<c>fullScan</c>).</summary>
    public bool? FullScan { get; init; }

    /// <summary>
    /// The bytes the statement is expected to scan, from what the developer declared (<see cref="AthenaPartitionAttribute.ScanEstimatePerValue"/>,
    /// <see cref="AthenaOptions.PartitionScanEstimates"/>, <see cref="AthenaOptions.ScanEstimate"/>): not a measurement. <c>null</c> when nothing is declared.
    /// </summary>
    public long? EstimatedScanBytes { get; init; }
}

/// <summary>What an operation may spend, and what is known of its statements (SEC-16).</summary>
public sealed class AthenaManifestBudget
{
    /// <summary>The bytes all the statements of the request may scan together: the budget of the operation (COST-18), else the global one; <c>null</c> for none.</summary>
    public long? MaxScannedBytes { get; init; }

    /// <summary>The statements the request may start; <c>null</c> for no limit.</summary>
    public int? MaxQueries { get; init; }

    /// <summary>The statements the manifest lists.</summary>
    public int Statements { get; init; }

    /// <summary>The sum of the declared estimates of the statements; <c>null</c> when none has one.</summary>
    public long? EstimatedScanBytes { get; init; }
}

/// <summary>Finds the fields of a selection that sit under an empty list (SEC-16).</summary>
internal sealed class AthenaNotReached(IReadOnlyDictionary<string, FragmentDefinitionNode> fragments, SortedSet<string> found)
{
    public void Walk(SelectionSetNode set, JsonElement value, string path)
    {
        foreach (var field in Fields(set, []))
        {
            if (field.SelectionSet is null || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(Key(field), out var child))
            {
                continue;
            }

            Visit(field.SelectionSet, child, path.Length == 0 ? Key(field) : $"{path}.{Key(field)}");
        }
    }

    private void Visit(SelectionSetNode set, JsonElement value, string path)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array when value.GetArrayLength() == 0:
                Collect(set, path);
                break;

            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    Visit(set, item, path);
                }

                break;

            case JsonValueKind.Object:
                Walk(set, value, path);
                break;
        }
    }

    // The fields with fields of their own that have none with fields of their own: a chain of them is one place that was not reached.
    private void Collect(SelectionSetNode set, string path)
    {
        foreach (var field in Fields(set, []))
        {
            if (field.SelectionSet is null)
            {
                continue;
            }

            var own = $"{path}.{Key(field)}";

            if (Fields(field.SelectionSet, []).Any(f => f.SelectionSet is not null))
            {
                Collect(field.SelectionSet, own);
            }
            else
            {
                found.Add(own);
            }
        }
    }

    private static string Key(FieldNode field) => field.Alias?.Value ?? field.Name.Value;

    private IEnumerable<FieldNode> Fields(SelectionSetNode set, HashSet<string> spreading)
    {
        foreach (var selection in set.Selections)
        {
            switch (selection)
            {
                case FieldNode field:
                    yield return field;
                    break;

                case InlineFragmentNode inline:
                    foreach (var field in Fields(inline.SelectionSet, spreading))
                    {
                        yield return field;
                    }

                    break;

                case FragmentSpreadNode spread when fragments.TryGetValue(spread.Name.Value, out var fragment) && spreading.Add(spread.Name.Value):
                    foreach (var field in Fields(fragment.SelectionSet, spreading))
                    {
                        yield return field;
                    }

                    spreading.Remove(spread.Name.Value);
                    break;
            }
        }
    }
}
