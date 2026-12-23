using System.Security.Claims;
using System.Text.Json;
using HotChocolate.Execution;

namespace HotChocolate.Data.Athena;

/// <summary>
/// An operation of the application whose statements the manifest lists (SEC-16): a persisted operation by its id or a document by its
/// text, with the variables and the identity it is checked for.
/// </summary>
public sealed class AthenaManifestOperation
{
    /// <summary>
    /// The name of the operation in the manifest, unique in it; <see cref="Id"/>, else <see cref="OperationName"/> when empty. An operation
    /// that is checked for several users or with several sets of variables is listed once for each, under names of its own.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>The id of the persisted operation the store of the schema knows: what clients send in place of the text.</summary>
    public string? Id { get; set; }

    /// <summary>
    /// The text of the document. With it the request goes by the text, unless <see cref="AthenaSqlManifestOptions.ById"/> says it goes
    /// by <see cref="Id"/>; without it the request goes by <see cref="Id"/> and the store of persisted operations of the schema is read.
    /// </summary>
    public string? Query { get; set; }

    /// <summary>Which operation of the document to run, when it has several.</summary>
    public string? OperationName { get; set; }

    /// <summary>The variables of the operation; values may be strings, numbers, booleans, <c>null</c>, lists, dictionaries or <see cref="JsonElement"/>.</summary>
    public IReadOnlyDictionary<string, object?>? Variables { get; set; }

    /// <summary>The principal of the gateway the operation is checked for (<see cref="IAthenaPrincipalProvider"/>): the one it names for a request without one.</summary>
    public string? Principal { get; set; }

    /// <summary>The user the operation is checked for: what the authorization of the schema, the column authorizer and the layer of the user read.</summary>
    public ClaimsPrincipal? User { get; set; }

    /// <summary>Sets up the request before it runs, for what the application needs of it beyond what is above.</summary>
    public Action<OperationRequestBuilder>? Configure { get; set; }

    internal string Key(int index) => Name ?? Id ?? OperationName ?? $"#{index + 1}";
}

/// <summary>
/// Reads the operations of the application from files (SEC-16): a directory of <c>.graphql</c> files, or a JSON file of persisted
/// operations in one of the shapes the tools of the clients write.
/// </summary>
public static class AthenaManifestOperations
{
    private const string ApolloFormat = "apollo-persisted-query-manifest";

    /// <summary>
    /// Reads <paramref name="path"/>: a directory is read by <see cref="FromDirectory"/>, a file by <see cref="FromJson"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no such file or directory, or its content is not operations.</exception>
    public static IReadOnlyList<AthenaManifestOperation> Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (Directory.Exists(path))
        {
            return FromDirectory(path);
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"`{path}` is neither a file nor a directory.");
        }

        try
        {
            return FromJson(File.ReadAllText(path));
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"`{path}`: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The <c>.graphql</c> and <c>.gql</c> files of a directory, not those of its subdirectories, in the order of their names: the file
    /// <c>c9a1.graphql</c> is the persisted operation <c>c9a1</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The directory has no such files.</exception>
    public static IReadOnlyList<AthenaManifestOperation> FromDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var files = Directory.EnumerateFiles(directory)
            .Where(f => f.EndsWith(".graphql", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".gql", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (files.Length == 0)
        {
            throw new InvalidOperationException($"The directory `{directory}` has no .graphql or .gql files.");
        }

        return [.. files.Select(f => new AthenaManifestOperation { Id = System.IO.Path.GetFileNameWithoutExtension(f), Query = File.ReadAllText(f) })];
    }

    /// <summary>
    /// Reads operations from JSON of one of three shapes. A list <c>{ "operations": [ ... ] }</c> or <c>[ ... ]</c> whose items have an
    /// <c>id</c> or a <c>query</c> (the text; <c>body</c> and <c>document</c> are read as well) and may have <c>name</c>,
    /// <c>operationName</c>, <c>variables</c>, <c>principal</c> and <c>user</c> (<c>name</c>, <c>roles</c>, <c>claims</c>). A manifest of
    /// Apollo (<c>"format": "apollo-persisted-query-manifest"</c>) is that list: its <c>name</c> is the name of the operation in the
    /// document. A map of ids to texts <c>{ "c9a1": "query { ... }" }</c>, the shape Relay and GraphQL Code Generator are documented to write
    /// (the files of those tools are not among the tests).
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is not JSON or not one of these shapes.</exception>
    public static IReadOnlyList<AthenaManifestOperation> FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"It is not JSON: {ex.Message}", ex);
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                return List(root, apollo: false);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("It has to be an object or a list of operations.");
            }

            if (root.TryGetProperty("operations", out var list))
            {
                return List(list, root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == ApolloFormat);
            }

            var operations = new List<AthenaManifestOperation>();

            foreach (var property in root.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException($"`{property.Name}` is not the text of an operation: the file has no `operations` list, so it has to map ids to texts.");
                }

                operations.Add(new AthenaManifestOperation { Id = property.Name, Query = property.Value.GetString() });
            }

            return operations;
        }
    }

    private static IReadOnlyList<AthenaManifestOperation> List(JsonElement list, bool apollo)
    {
        if (list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("`operations` has to be a list.");
        }

        var operations = new List<AthenaManifestOperation>();
        var index = 0;

        foreach (var item in list.EnumerateArray())
        {
            index++;

            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"The operation #{index} is not an object.");
            }

            var operation = new AthenaManifestOperation
            {
                Id = Text(item, "id", index),
                Query = Text(item, "query", index) ?? Text(item, "body", index) ?? Text(item, "document", index)
            };

            // In a manifest of Apollo `name` is what the document calls the operation.
            if (apollo)
            {
                operation.OperationName = Text(item, "name", index);
            }
            else
            {
                operation.Name = Text(item, "name", index);
                operation.OperationName = Text(item, "operationName", index);
            }

            operation.Principal = Text(item, "principal", index);

            if (item.TryGetProperty("variables", out var variables) && variables.ValueKind != JsonValueKind.Null)
            {
                operation.Variables = variables.ValueKind == JsonValueKind.Object
                    ? variables.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal)
                    : throw new InvalidOperationException($"The `variables` of the operation #{index} have to be an object.");
            }

            if (item.TryGetProperty("user", out var user) && user.ValueKind != JsonValueKind.Null)
            {
                operation.User = User(user, index);
            }

            if (operation.Id is null && operation.Query is null)
            {
                throw new InvalidOperationException($"The operation #{index} has neither an `id` nor the text of the document (`query`).");
            }

            operations.Add(operation);
        }

        return operations;
    }

    private static string? Text(JsonElement item, string name, int index)
        => !item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? null
            : value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : throw new InvalidOperationException($"`{name}` of the operation #{index} has to be text.");

    private static ClaimsPrincipal User(JsonElement user, int index)
    {
        if (user.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"The `user` of the operation #{index} has to be an object.");
        }

        var claims = new List<Claim>();

        foreach (var property in user.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name":
                    claims.Add(new Claim(ClaimTypes.Name, property.Value.GetString() ?? string.Empty));
                    break;
                case "roles":
                    claims.AddRange(Values(property.Value, "roles", index).Select(role => new Claim(ClaimTypes.Role, role)));
                    break;
                case "claims":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidOperationException($"The `claims` of the user of the operation #{index} have to be an object.");
                    }

                    foreach (var claim in property.Value.EnumerateObject())
                    {
                        claims.AddRange(Values(claim.Value, claim.Name, index).Select(value => new Claim(claim.Name, value)));
                    }

                    break;
                default:
                    throw new InvalidOperationException($"The user of the operation #{index} has no `{property.Name}`: it has `name`, `roles` and `claims`.");
            }
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "athena-manifest", ClaimTypes.Name, ClaimTypes.Role));
    }

    private static IEnumerable<string> Values(JsonElement value, string name, int index)
        => value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array when value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String) => value.EnumerateArray().Select(v => v.GetString()!),
            _ => throw new InvalidOperationException($"`{name}` of the user of the operation #{index} has to be text or a list of texts.")
        };
}
