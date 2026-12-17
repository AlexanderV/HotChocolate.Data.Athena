using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena.Tool;

/// <summary>What the command line asks for.</summary>
public sealed record AthenaEntitiesRequest(
    string Database,
    string? Catalog,
    string? WorkGroup,
    string? Region,
    string? Profile,
    IReadOnlyList<string> Tables,
    string Output,
    string? Namespace,
    bool Force,
    IReadOnlyDictionary<string, string> Keys);

/// <summary>
/// <c>athena-entities</c>: writes the class of an entity for every table of a database of the catalog (HC-12), see
/// <see cref="AthenaEntityGenerator"/>. The catalog is the one the library reads tables from, <see cref="IAthenaTableCatalog"/>.
/// </summary>
public static class AthenaEntitiesCommand
{
    /// <summary>The text of <c>--help</c>.</summary>
    public const string Usage = """
        athena-entities --database <name> [options]

        Writes a C# class of an entity (for AddAthenaEntity<T>) for each table of the database of the AWS Glue Data Catalog.

        Options:
          --database <name>     the database; required
          --table <name>        a table to write; may be repeated, * stands for any characters (sales_*); every table when not given
          --output <directory>  where the files are written, one per table, <Class>.cs; the current directory when not given
          --namespace <name>    the namespace of the classes; the global one when not given
          --key <table>=<col>   the column that identifies a row of the table, when it is not `id`; may be repeated
          --catalog <name>      the data catalog; AwsDataCatalog when not given
          --workgroup <name>    the workgroup of Athena; the default one when not given
          --region <name>       the AWS region; the one of the environment when not given
          --profile <name>      the profile of the AWS credentials; the credentials of the environment when not given
          --force               replace a file that was not written by this tool
          --help                this text

        Exit code: 0 when the files are written, 1 when the catalog or the files are not what the command needs, 2 when the arguments are wrong.
        """;

    /// <summary>Runs the command.</summary>
    /// <param name="args">The arguments of the command line.</param>
    /// <param name="catalogFactory">Makes the catalog the tables are read from.</param>
    /// <param name="output">Where the report goes.</param>
    /// <param name="error">Where the errors go.</param>
    /// <param name="cancellationToken">Stops reading the catalog.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(
        string[] args,
        Func<AthenaEntitiesRequest, IAthenaTableCatalog> catalogFactory,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        AthenaEntitiesRequest request;

        try
        {
            if (args.Any(a => a is "--help" or "-h" or "-?"))
            {
                await output.WriteLineAsync(Usage);

                return 0;
            }

            request = Parse(args);
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync("Try: athena-entities --help");

            return 2;
        }

        try
        {
            var tables = await ReadAsync(request, catalogFactory(request), cancellationToken);
            var generated = tables.Select(t => AthenaEntityGenerator.Generate(t, new AthenaEntityGeneratorOptions { Namespace = request.Namespace })).ToArray();

            CheckNames(generated);
            var files = generated.Select(g => (Path: System.IO.Path.Combine(request.Output, g.ClassName + ".cs"), Entity: g)).ToArray();
            CheckFiles(files, request.Force);

            Directory.CreateDirectory(request.Output);

            foreach (var (path, entity) in files)
            {
                await File.WriteAllTextAsync(path, entity.Source, cancellationToken);

                var table = tables.First(t => t.Table == entity.Table);
                await output.WriteLineAsync($"{path}: {table.Table.ToText()}, {table.Columns.Count} columns");

                if (table.Unsupported.Count > 0)
                {
                    await output.WriteLineAsync($"  left out, the library does not read their types: {string.Join(", ", table.Unsupported)}");
                }
            }

            await output.WriteLineAsync($"{files.Length} {(files.Length == 1 ? "class" : "classes")} written.");

            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync(ex.Message);

            return 1;
        }
    }

    internal static AthenaEntitiesRequest Parse(string[] args)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var force = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var name = arg;
            string? value = null;

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is var eq and > 0)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }

            if (name == "--force")
            {
                force = true;
                continue;
            }

            if (name is not ("--database" or "--table" or "--output" or "--namespace" or "--key" or "--catalog" or "--workgroup" or "--region" or "--profile"))
            {
                throw new ArgumentException($"Unknown argument `{arg}`.");
            }

            if (value is null)
            {
                value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i]
                    : throw new ArgumentException($"`{name}` needs a value.");
            }

            if (!values.TryAdd(name, [value]))
            {
                if (name is not ("--table" or "--key"))
                {
                    throw new ArgumentException($"`{name}` is given twice.");
                }

                values[name].Add(value);
            }
        }

        string? One(string name) => values.TryGetValue(name, out var list) ? list[0] : null;

        var database = One("--database") ?? throw new ArgumentException("`--database` is required.");
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in values.GetValueOrDefault("--key") ?? [])
        {
            var parts = key.Split('=', 2);

            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                throw new ArgumentException($"`--key {key}` is not `table=column`.");
            }

            keys[parts[0]] = parts[1];
        }

        return new AthenaEntitiesRequest(
            database,
            One("--catalog"),
            One("--workgroup"),
            One("--region"),
            One("--profile"),
            values.GetValueOrDefault("--table") ?? [],
            One("--output") ?? ".",
            One("--namespace"),
            force,
            keys);
    }

    private static async Task<IReadOnlyList<AthenaTableDefinition>> ReadAsync(
        AthenaEntitiesRequest request,
        IAthenaTableCatalog catalog,
        CancellationToken cancellationToken)
    {
        var all = await catalog.ListTablesAsync(request.Database, request.Catalog, cancellationToken);

        var chosen = request.Tables.Count == 0
            ? all.ToList()
            : all.Where(t => request.Tables.Any(p => Matches(p, t.Table.Name))).ToList();

        // A table that is named and is not there is a mistake, which a pattern that matches nothing is not.
        var missing = request.Tables.Where(p => !p.Contains('*') && !all.Any(t => Matches(p, t.Table.Name))).ToArray();

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"The database `{request.Database}` has no table {string.Join(", ", missing.Select(m => $"`{m}`"))}; it has: {string.Join(", ", all.Select(t => t.Table.Name))}.");
        }

        if (chosen.Count == 0)
        {
            throw new InvalidOperationException($"No table of the database `{request.Database}` has columns the library reads.");
        }

        foreach (var (table, column) in request.Keys)
        {
            var index = chosen.FindIndex(t => string.Equals(t.Table.Name, table, StringComparison.OrdinalIgnoreCase));

            if (index < 0)
            {
                throw new InvalidOperationException($"`--key {table}={column}`: `{table}` is not among the tables that are written.");
            }

            try
            {
                chosen[index] = chosen[index].WithKey(column);
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException($"`--key {table}={column}`: `{column}` is not a column of `{table}`.");
            }
        }

        return chosen;
    }

    // Two tables whose classes have the same name cannot be in one project, and the files would overwrite one another.
    private static void CheckNames(AthenaGeneratedEntity[] generated)
    {
        var owner = new Dictionary<string, AthenaGeneratedEntity>(StringComparer.OrdinalIgnoreCase);

        foreach (var entity in generated)
        {
            foreach (var name in entity.TypeNames)
            {
                if (!owner.TryAdd(name, entity))
                {
                    throw new InvalidOperationException(
                        $"The tables `{owner[name].Table.Name}` and `{entity.Table.Name}` both need a class `{name}`: write them separately, or in other namespaces.");
                }
            }
        }
    }

    private static void CheckFiles((string Path, AthenaGeneratedEntity Entity)[] files, bool force)
    {
        foreach (var (path, _) in files)
        {
            if (!force && File.Exists(path) && !File.ReadAllText(path).Contains(AthenaGeneratedEntity.Marker, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"`{path}` exists and was not written by this tool: move it, or write over it with `--force`.");
            }
        }
    }

    private static bool Matches(string pattern, string name)
        => Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
