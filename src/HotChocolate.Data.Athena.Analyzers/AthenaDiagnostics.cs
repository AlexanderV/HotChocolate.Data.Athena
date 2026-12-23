using Microsoft.CodeAnalysis;

namespace HotChocolate.Data.Athena.Analyzers;

/// <summary>The descriptors of the rules (DX-03). The ids are part of the contract: a project suppresses a rule by its id.</summary>
public static class AthenaDiagnostics
{
    /// <summary>A property named like a partition column in an entity that declares no partition.</summary>
    public const string UndeclaredPartitionId = "ATHENA001";

    /// <summary>SQL text built by interpolation, concatenation or formatting where the library takes trusted SQL.</summary>
    public const string BuiltSqlId = "ATHENA002";

    /// <summary>A paged field over an entity without a key and without an order.</summary>
    public const string UnorderedPagingId = "ATHENA003";

    /// <summary><c>AllowFullScan</c> without a comment that says why.</summary>
    public const string UnjustifiedFullScanId = "ATHENA004";

    private const string Page = "https://github.com/AlexanderV/HotChocolate.Data.Athena/blob/master/doc/features/DX-03-roslyn-analyzers.md";

    /// <summary>ATHENA001.</summary>
    public static readonly DiagnosticDescriptor UndeclaredPartition = new(
        UndeclaredPartitionId,
        "A property looks like a partition column but is not declared as one",
        "The property '{0}' of '{1}' is named like a partition column, and no property of the entity has [AthenaPartition]: the partition check does not protect this table",
        "Athena.Cost",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The library checks that a query narrows the partitions of a table only for the columns an entity declares with [AthenaPartition]. A table that is partitioned in Athena but whose entity declares no partition is read in full by any query, and the cost is the cost of the table. The analyzer cannot see the table, so it goes by the names that are conventional for partitions (dt, ds, partition_date, year with month and day); the list is set with athena_partition_column_names in .editorconfig.",
        helpLinkUri: Page + "#athena001",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    /// <summary>ATHENA002.</summary>
    public static readonly DiagnosticDescriptor BuiltSql = new(
        BuiltSqlId,
        "SQL text is built by interpolation or concatenation",
        "{0}",
        "Athena.Security",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Where the library takes SQL written by the developer it puts the text into the statement as it is. A value that is joined to that text by interpolation, concatenation or string.Format becomes a part of the statement: pass it as a {0}, {1} place of AthenaSql / Sql, which the library turns into an escaped literal of its type.",
        helpLinkUri: Page + "#athena002");

    /// <summary>ATHENA003.</summary>
    public static readonly DiagnosticDescriptor UnorderedPaging = new(
        UnorderedPagingId,
        "A paged field has no order for its pages",
        "The field '{0}' is paged, but '{1}' has no key ([AthenaKey] or a property named Id) and nothing in sight orders the rows: pages of an unordered result overlap or skip rows",
        "Athena.Paging",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The library puts the key of the entity at the end of the order of every cursor page and of an offset page that has no other order. An entity without a key leaves it nothing to do: Athena returns the rows in any order, and the next page is not the continuation of the previous one. Give the entity a key, or order the field (OrderBy, [AthenaSettings(DefaultOrder = ...)]).",
        helpLinkUri: Page + "#athena003");

    /// <summary>ATHENA004.</summary>
    public static readonly DiagnosticDescriptor UnjustifiedFullScan = new(
        UnjustifiedFullScanId,
        "AllowFullScan has no reason next to it",
        "{0} lifts the partition check and the query may read the whole table: say why in a comment on the same statement, or on the lines above it",
        "Athena.Cost",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "AllowFullScan() has no parameter for a reason, so the reason is a comment: at least two words, on a line of the statement or directly above it. A comment that only says TODO does not count.",
        helpLinkUri: Page + "#athena004");
}
