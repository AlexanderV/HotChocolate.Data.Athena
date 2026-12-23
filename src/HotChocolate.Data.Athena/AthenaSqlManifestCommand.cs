using HotChocolate.Execution;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the application gives the command that makes the manifest of its SQL (SEC-16): the executor of its schema, built as the application
/// builds it, and the operations it always wants in the manifest. The tool <c>athena-entities manifest</c> finds a class that implements it
/// in the assembly of the application; <see cref="AthenaSqlManifestCommand"/> takes one from the code that calls it.
/// </summary>
public interface IAthenaManifestSource
{
    /// <summary>
    /// The executor of the schema. It should not reach AWS: build it with the services of the application, with a client of Athena that
    /// is a stub, or an application that does not need one at the start. The manifest sends no query, but the application's own startup
    /// code (a check of the tables, the sizes of the tables for the cost weights, the metadata of the partitions) may call the API.
    /// </summary>
    Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken);

    /// <summary>The operations the manifest always lists, before those of the files named on the command line; none by default.</summary>
    Task<IReadOnlyList<AthenaManifestOperation>> GetOperationsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AthenaManifestOperation>>([]);
}

/// <summary>
/// The command <c>manifest</c> (SEC-16): <c>generate</c> writes the manifest of the SQL of the operations of an application, <c>check</c>
/// makes it again and compares it with the one that was written (the file in the repository), <c>diff</c> compares two files. The tool
/// <c>athena-entities manifest</c> runs it with the source it finds in an assembly; the application can run it from its own <c>Program</c>
/// (<c>dotnet run -- athena-manifest check ...</c>) with a source of its own.
/// </summary>
public static class AthenaSqlManifestCommand
{
    /// <summary>The exit code when the manifest is as it was written, or was written.</summary>
    public const int Success = 0;

    /// <summary>The exit code when <c>check</c> or <c>diff</c> found a difference, or <c>--fail-on-refused</c> found an operation that is not allowed.</summary>
    public const int Differs = 1;

    /// <summary>The exit code when the arguments are wrong.</summary>
    public const int BadArguments = 2;

    /// <summary>The exit code when the manifest could not be made: the source, the operations or a file failed.</summary>
    public const int Failed = 3;

    /// <summary>The text of <c>--help</c>.</summary>
    public const string Usage = """
        manifest generate [options]      writes the manifest of the SQL of the operations
        manifest check --manifest <file> [options]   makes the manifest again and compares it with the file
        manifest diff <expected> <actual>            compares two manifest files

        Options of generate and check:
          --operations <path>   a directory of .graphql files, or a JSON file of persisted operations (a list with ids, texts, variables and
                                users; a manifest of Apollo; a map of ids to texts); may be repeated; added to what the application lists itself
          --output <file>       generate: where the manifest is written; the standard output when not given
          --manifest <file>     check: the manifest that was written earlier
          --values              show the SQL with the values of the statements: they may hold what the server put in (tenants, salts of masks)
          --by-id               send an operation that has an id and a text by its id: the store of persisted operations of the schema is checked
          --fail-on-refused     exit with 1 when an operation is refused by the guards or invalid
          --help                this text

        Nothing is sent to Athena: every operation is a dry run that goes through the guards of the gateway and stops at the statement.

        Exit code: 0 when the manifest is written or as it was written, 1 when it differs (or an operation is not allowed with --fail-on-refused),
        2 when the arguments are wrong, 3 when the manifest could not be made.
        """;

    /// <summary>Runs the command.</summary>
    /// <param name="args">The arguments after <c>manifest</c> (or after the name the application chose for the command).</param>
    /// <param name="source">The application; <c>null</c> is enough for <c>diff</c>.</param>
    /// <param name="output">Where the report goes.</param>
    /// <param name="error">Where the errors go.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(
        string[] args,
        IAthenaManifestSource? source,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        Request request;

        try
        {
            if (args.Length == 0 || args.Any(a => a is "--help" or "-h" or "-?"))
            {
                await (args.Length == 0 ? error : output).WriteLineAsync(Usage);

                return args.Length == 0 ? BadArguments : Success;
            }

            request = Parse(args);
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync("Try: manifest --help");

            return BadArguments;
        }

        try
        {
            return request.Command switch
            {
                "diff" => await DiffAsync(request, output, error),
                _ => await MakeAsync(request, source, output, error, cancellationToken)
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            await error.WriteLineAsync(ex.Message);

            return Failed;
        }
    }

    private static async Task<int> DiffAsync(Request request, TextWriter output, TextWriter error)
        => await ReportAsync(
            AthenaSqlManifest.Compare(await File.ReadAllTextAsync(request.Expected!), await File.ReadAllTextAsync(request.Actual!)),
            [],
            output,
            error);

    private static async Task<int> MakeAsync(Request request, IAthenaManifestSource? source, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (source is null)
        {
            await error.WriteLineAsync($"`{request.Command}` needs the application: name the assembly and the source that makes its schema.");

            return BadArguments;
        }

        // A manifest that was written earlier is read first: a missing file is found before the application is built.
        var written = request.Command == "check" ? await File.ReadAllTextAsync(request.Manifest!, cancellationToken) : null;

        var operations = (await source.GetOperationsAsync(cancellationToken)).ToList();

        foreach (var path in request.Operations)
        {
            operations.AddRange(AthenaManifestOperations.Read(path));
        }

        if (operations.Count == 0)
        {
            throw new InvalidOperationException("There are no operations: the application lists none and `--operations` names no file.");
        }

        var executor = await source.CreateExecutorAsync(cancellationToken);
        var manifest = await AthenaSqlManifest.GenerateAsync(executor, operations, new AthenaSqlManifestOptions { IncludeValues = request.Values, ById = request.ById }, cancellationToken);
        var json = manifest.ToJson();
        var notAllowed = manifest.Operations.Where(o => o.Status != AthenaManifestStatus.Allowed).ToArray();

        if (written is not null)
        {
            return await ReportAsync(
                AthenaSqlManifest.Compare(written, json),
                request.FailOnRefused ? notAllowed : [],
                output,
                error);
        }

        if (request.Output is null)
        {
            await output.WriteAsync(json);
        }
        else
        {
            if (System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(request.Output)) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(request.Output, json, cancellationToken);
            await output.WriteLineAsync($"{request.Output}: {Summary(manifest)}");
        }

        if (request.FailOnRefused && notAllowed.Length > 0)
        {
            await WriteNotAllowedAsync(notAllowed, error);

            return Differs;
        }

        return Success;
    }

    private static async Task<int> ReportAsync(
        IReadOnlyList<AthenaManifestDifference> differences,
        IReadOnlyList<AthenaManifestOperationEntry> notAllowed,
        TextWriter output,
        TextWriter error)
    {
        if (differences.Count > 0)
        {
            await error.WriteLineAsync($"The manifest differs: {differences.Count} {(differences.Count == 1 ? "difference" : "differences")}.");

            foreach (var difference in differences)
            {
                await error.WriteLineAsync(difference.ToString());
            }
        }

        if (notAllowed.Count > 0)
        {
            await WriteNotAllowedAsync(notAllowed, error);
        }

        if (differences.Count > 0 || notAllowed.Count > 0)
        {
            return Differs;
        }

        await output.WriteLineAsync("The manifest is as it was written.");

        return Success;
    }

    private static async Task WriteNotAllowedAsync(IReadOnlyList<AthenaManifestOperationEntry> notAllowed, TextWriter error)
    {
        foreach (var operation in notAllowed)
        {
            var why = operation.Errors?.Concat(operation.Fields?.SelectMany(f => f.Errors ?? []) ?? []).FirstOrDefault()
                ?? operation.Fields?.SelectMany(f => f.Errors ?? []).FirstOrDefault();

            await error.WriteLineAsync($"The operation `{operation.Name}` is {operation.Status}: {why?.Code ?? "no code"} {why?.Message}".TrimEnd());
        }
    }

    private static string Summary(AthenaSqlManifest manifest)
    {
        var count = manifest.Operations.Count;
        var allowed = manifest.Operations.Count(o => o.Status == AthenaManifestStatus.Allowed);
        var refused = manifest.Operations.Count(o => o.Status == AthenaManifestStatus.Refused);
        var invalid = manifest.Operations.Count(o => o.Status == AthenaManifestStatus.Invalid);

        return $"{count} {(count == 1 ? "operation" : "operations")}: {allowed} allowed, {refused} refused, {invalid} invalid.";
    }

    private sealed record Request(
        string Command,
        IReadOnlyList<string> Operations,
        string? Output,
        string? Manifest,
        bool Values,
        bool ById,
        bool FailOnRefused,
        string? Expected,
        string? Actual);

    private static Request Parse(string[] args)
    {
        var command = args[0];

        if (command is not ("generate" or "check" or "diff"))
        {
            throw new ArgumentException($"Unknown command `{command}`: it is `generate`, `check` or `diff`.");
        }

        var operations = new List<string>();
        var positional = new List<string>();
        string? output = null;
        string? manifest = null;
        var values = false;
        var byId = false;
        var failOnRefused = false;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            var name = arg;
            string? value = null;

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is var eq and > 0)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }

            string Value()
                => value ?? (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i]
                    : throw new ArgumentException($"`{name}` needs a value."));

            switch (name)
            {
                case "--values":
                    values = true;
                    break;
                case "--by-id":
                    byId = true;
                    break;
                case "--fail-on-refused":
                    failOnRefused = true;
                    break;
                case "--operations":
                    operations.Add(Value());
                    break;
                case "--output":
                    output = output is null ? Value() : throw new ArgumentException("`--output` is given twice.");
                    break;
                case "--manifest":
                    manifest = manifest is null ? Value() : throw new ArgumentException("`--manifest` is given twice.");
                    break;
                default:
                    if (name.StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"Unknown argument `{arg}`.");
                    }

                    positional.Add(arg);
                    break;
            }
        }

        if (command == "diff")
        {
            if (positional.Count != 2 || operations.Count > 0 || output is not null || manifest is not null)
            {
                throw new ArgumentException("`diff` takes two files: `manifest diff <expected> <actual>`.");
            }

            return new Request(command, [], null, null, values, byId, failOnRefused, positional[0], positional[1]);
        }

        if (positional.Count > 0)
        {
            throw new ArgumentException($"Unexpected `{positional[0]}`.");
        }

        if (command == "check" && manifest is null)
        {
            throw new ArgumentException("`check` needs `--manifest <file>`, the manifest that was written earlier.");
        }

        if (command == "generate" && manifest is not null)
        {
            throw new ArgumentException("`--manifest` is for `check`; `generate` writes to `--output`.");
        }

        if (command == "check" && output is not null)
        {
            throw new ArgumentException("`--output` is for `generate`; `check` reads `--manifest`.");
        }

        return new Request(command, operations, output, manifest, values, byId, failOnRefused, null, null);
    }
}
