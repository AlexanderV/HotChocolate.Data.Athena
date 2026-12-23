namespace HotChocolate.Data.Athena.Tool;

/// <summary>
/// The commands of the tool. It is installed as <c>athena-entities</c>: with no word first it writes the classes of entities (HC-12, the way
/// it always did), and <c>manifest</c> first makes the manifest of the SQL of the operations (SEC-16).
/// </summary>
public static class AthenaToolCommands
{
    /// <summary>The word that starts the manifest command.</summary>
    public const string Manifest = "manifest";

    /// <summary>Runs the command the arguments name.</summary>
    /// <returns>The exit code of the command.</returns>
    public static Task<int> RunAsync(
        string[] args,
        Func<AthenaEntitiesRequest, IAthenaTableCatalog> catalogFactory,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
        => args is [Manifest, ..var rest]
            ? AthenaManifestToolCommand.RunAsync(rest, output, error, cancellationToken)
            : AthenaEntitiesCommand.RunAsync(args, catalogFactory, output, error, cancellationToken);
}
