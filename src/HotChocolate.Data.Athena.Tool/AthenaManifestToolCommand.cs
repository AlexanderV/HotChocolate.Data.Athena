using System.Reflection;
using System.Runtime.Loader;

namespace HotChocolate.Data.Athena.Tool;

/// <summary>
/// <c>athena-entities manifest</c>: the manifest of the SQL of the persisted operations of an application (SEC-16), see
/// <see cref="AthenaSqlManifestCommand"/>. The application is an assembly with a public class that implements
/// <see cref="IAthenaManifestSource"/>; the tool loads it, asks it for the executor of its schema and sends the operations through it as a
/// dry run: no query reaches Athena.
/// </summary>
public static class AthenaManifestToolCommand
{
    /// <summary>The text of <c>athena-entities manifest --help</c>.</summary>
    public const string Usage = """
        athena-entities manifest generate --assembly <app.dll> [--source <class>] [options]
        athena-entities manifest check    --assembly <app.dll> [--source <class>] --manifest <file> [options]
        athena-entities manifest diff <expected> <actual>

        Writes the manifest of the SQL of the operations of an application, so that it can be reviewed before a release, or checks that the file
        in the repository is what the application makes now (exit code 1 when it is not). `diff` compares two manifest files and needs no application.

        Options of the tool:
          --assembly <path>     the assembly of the application (its .deps.json next to it lets the tool find what it uses)
          --source <class>      the public class with a parameterless constructor that implements IAthenaManifestSource; the only one of the assembly when not given

        """ + AthenaSqlManifestCommand.Usage;

    /// <summary>Runs the command.</summary>
    /// <param name="args">The arguments after <c>manifest</c>.</param>
    /// <param name="output">Where the report goes.</param>
    /// <param name="error">Where the errors go.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>The exit code of <see cref="AthenaSqlManifestCommand"/>.</returns>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || args.Any(a => a is "--help" or "-h" or "-?"))
        {
            await (args.Length == 0 ? error : output).WriteLineAsync(Usage);

            return args.Length == 0 ? AthenaSqlManifestCommand.BadArguments : AthenaSqlManifestCommand.Success;
        }

        string? assembly = null;
        string? source = null;
        var rest = new List<string>();

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var (name, value) = Split(args[i]);

                switch (name)
                {
                    case "--assembly":
                        assembly = assembly is null ? Value(args, ref i, name, value) : throw new ArgumentException("`--assembly` is given twice.");
                        break;
                    case "--source":
                        source = source is null ? Value(args, ref i, name, value) : throw new ArgumentException("`--source` is given twice.");
                        break;
                    default:
                        rest.Add(args[i]);
                        break;
                }
            }
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync("Try: athena-entities manifest --help");

            return AthenaSqlManifestCommand.BadArguments;
        }

        // `diff` compares two files and `--help` is answered by the command: neither needs the application.
        if (rest.Count == 0 || rest[0] == "diff")
        {
            if (assembly is not null || source is not null)
            {
                await error.WriteLineAsync("`--assembly` and `--source` are for `generate` and `check`.");

                return AthenaSqlManifestCommand.BadArguments;
            }

            return await AthenaSqlManifestCommand.RunAsync([.. rest], null, output, error, cancellationToken);
        }

        if (assembly is null)
        {
            await error.WriteLineAsync(source is null
                ? $"`{rest[0]}` needs `--assembly <app.dll>`: the assembly of the application that makes its schema."
                : "`--source` needs `--assembly`.");

            return AthenaSqlManifestCommand.BadArguments;
        }

        AthenaManifestSourceHandle handle;

        try
        {
            handle = AthenaManifestSourceLoader.Load(assembly, source);
        }
        catch (InvalidOperationException ex)
        {
            await error.WriteLineAsync(ex.Message);

            return AthenaSqlManifestCommand.Failed;
        }

        using (handle)
        {
            return await AthenaSqlManifestCommand.RunAsync([.. rest], handle.Source, output, error, cancellationToken);
        }
    }

    private static (string Name, string? Value) Split(string arg)
        => arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is var eq and > 0 ? (arg[..eq], arg[(eq + 1)..]) : (arg, null);

    private static string Value(string[] args, ref int i, string name, string? value)
        => value ?? (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[++i]
            : throw new ArgumentException($"`{name}` needs a value."));
}

/// <summary>The application the tool loaded, until the command is done with it.</summary>
internal sealed class AthenaManifestSourceHandle(IAthenaManifestSource source, Action release) : IDisposable
{
    public IAthenaManifestSource Source { get; } = source;

    public void Dispose() => release();
}

/// <summary>Finds the source of the manifest in the assembly of an application.</summary>
internal static class AthenaManifestSourceLoader
{
    /// <exception cref="InvalidOperationException">The assembly or the class is not found, is not what the command needs, or fails to start.</exception>
    public static AthenaManifestSourceHandle Load(string assemblyPath, string? sourceName)
    {
        var full = System.IO.Path.GetFullPath(assemblyPath);

        if (!File.Exists(full))
        {
            throw new InvalidOperationException($"The assembly `{assemblyPath}` is not found.");
        }

        // What the application uses is looked for next to it, by the list of its dependencies, once the tool does not have it itself.
        var resolver = new AssemblyDependencyResolver(full);
        Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
            => resolver.ResolveAssemblyToPath(name) is { } path ? context.LoadFromAssemblyPath(path) : null;

        AssemblyLoadContext.Default.Resolving += Resolve;

        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
            var type = Choose(assembly, sourceName, assemblyPath);
            var source = (IAthenaManifestSource)Activator.CreateInstance(type)!;

            return new AthenaManifestSourceHandle(source, () => AssemblyLoadContext.Default.Resolving -= Resolve);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            AssemblyLoadContext.Default.Resolving -= Resolve;

            throw new InvalidOperationException(
                $"The assembly `{assemblyPath}` could not be loaded or its source could not be created: {(ex is TargetInvocationException { InnerException: { } inner } ? inner : ex).Message}",
                ex);
        }
        catch
        {
            AssemblyLoadContext.Default.Resolving -= Resolve;

            throw;
        }
    }

    private static Type Choose(Assembly assembly, string? sourceName, string assemblyPath)
    {
        Type[] types;

        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = [.. ex.Types.OfType<Type>()];
        }

        var sources = types
            .Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true } or { IsNestedPublic: true, IsClass: true, IsAbstract: false })
            .Where(t => typeof(IAthenaManifestSource).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        if (sourceName is not null)
        {
            return sources.FirstOrDefault(t => Names(t).Contains(sourceName, StringComparer.Ordinal))
                ?? throw new InvalidOperationException(
                    $"`{assemblyPath}` has no public class `{sourceName}` that implements {nameof(IAthenaManifestSource)} and has a parameterless constructor"
                    + (sources.Length == 0 ? "; it has none." : $"; it has {string.Join(", ", sources.Select(t => $"`{t.FullName}`"))}."));
        }

        return sources.Length switch
        {
            1 => sources[0],
            0 => throw new InvalidOperationException(
                $"`{assemblyPath}` has no public class that implements {nameof(IAthenaManifestSource)} and has a parameterless constructor: add one that builds the schema of the application."),
            _ => throw new InvalidOperationException(
                $"`{assemblyPath}` has several sources of the manifest: name one with `--source`: {string.Join(", ", sources.Select(t => $"`{t.FullName}`"))}.")
        };
    }

    // `Namespace.Outer+Inner` is also written `Namespace.Outer.Inner`, and the class alone is enough when no other has the name.
    private static IEnumerable<string> Names(Type type)
    {
        yield return type.FullName!;
        yield return type.FullName!.Replace('+', '.');
        yield return type.Name;
    }
}
