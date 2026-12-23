using System.Globalization;
using System.Text.RegularExpressions;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Metadata;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// How the entities are compared with their tables at startup, see <see cref="AthenaOptions.TableCheck"/>.
/// The pairs are registered with <c>AddAthenaTableCheck</c>.
/// </summary>
public sealed class AthenaTableCheckOptions
{
    public AthenaStartupCheckMode Mode { get; set; }

    /// <summary>
    /// Compares the types of the properties with the types of the columns. Turn it off when the columns
    /// are read through converters of your own.
    /// </summary>
    public bool CheckTypes { get; set; } = true;
}

/// <summary>An entity and the table it is read from.</summary>
/// <param name="EntityType">The entity.</param>
/// <param name="Table">The table.</param>
/// <param name="TimeTravel">The table is read with <c>asOf</c> / <c>asOfVersion</c> and has to be an Iceberg table.</param>
public sealed record AthenaTableRegistration(Type EntityType, AthenaTable Table, bool TimeTravel = false);

/// <summary>
/// Compares the registered entities with the tables in the catalog. Reads the table definitions with
/// <c>GetTableMetadata</c>, which scans nothing.
/// </summary>
public sealed partial class AthenaTableChecker(
    IAmazonAthena athenaClient,
    IOptions<AthenaOptions> options,
    IEnumerable<AthenaTableRegistration> registrations)
{
    private readonly AthenaOptions _options = options.Value;

    /// <summary>
    /// Returns what is wrong, one sentence per finding; nothing when the entities fit their tables.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken cancellationToken = default)
    {
        var findings = new List<string>();

        // An entity added with AddAthenaEntity and registered again with AddAthenaTableCheck is read once.
        foreach (var registration in registrations.Distinct())
        {
            var table = registration.Table;
            var entity = registration.EntityType.Name;

            if ((table.Database ?? _options.Database) is not { } database)
            {
                findings.Add(
                    $"The table `{table.Name}` of `{entity}` has no database: name it in the table "
                    + $"or set {nameof(AthenaOptions)}.{nameof(AthenaOptions.Database)}.");
                continue;
            }

            TableMetadata? metadata;

            try
            {
                var response = await athenaClient.GetTableMetadataAsync(
                    new GetTableMetadataRequest
                    {
                        CatalogName = table.Catalog ?? _options.Catalog ?? "AwsDataCatalog",
                        DatabaseName = database,
                        TableName = table.Name,
                        WorkGroup = _options.WorkGroup
                    },
                    cancellationToken);

                metadata = response.TableMetadata;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                findings.Add($"The table `{database}.{table.Name}` of `{entity}` could not be read: {ex.Message}");
                continue;
            }

            Check(registration, $"{database}.{table.Name}", metadata, findings);
        }

        return findings;
    }

    private void Check(AthenaTableRegistration registration, string table, TableMetadata? metadata, List<string> findings)
    {
        var entity = registration.EntityType.Name;
        var map = AthenaEntityMap.For(registration.EntityType);
        var partitionKeys = metadata?.PartitionKeys ?? [];
        var tableColumns = (metadata?.Columns ?? []).Concat(partitionKeys)
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var isIceberg = metadata?.Parameters is { } parameters
            && parameters.TryGetValue("table_type", out var tableType)
            && string.Equals(tableType, "ICEBERG", StringComparison.OrdinalIgnoreCase);

        // A computed column is an expression, not a column of the table.
        foreach (var column in map.RowColumns.Where(c => c.Expression is null))
        {
            var property = $"{entity}.{column.Property.Name}";

            if (!tableColumns.TryGetValue(column.Name, out var tableColumn))
            {
                findings.Add($"The table `{table}` has no column `{column.Name}` that `{property}` is mapped to.");
            }
            else if (_options.TableCheck.CheckTypes && DescribeMismatch(column, tableColumn.Type) is { } mismatch)
            {
                findings.Add($"`{property}` ({TypeName(column.StoredType)}) does not fit the column `{column.Name}` of `{table}` ({tableColumn.Type}): {mismatch}");
            }
        }

        var mappedKeys = partitionKeys
            .Select(key => map.FindByColumn(key.Name))
            .OfType<AthenaColumn>()
            .ToArray();

        foreach (var column in mappedKeys.Where(c => !c.IsPartition))
        {
            findings.Add(
                $"`{column.Name}` is a partition key of `{table}`, but `{entity}.{column.Property.Name}` has no [AthenaPartition]: "
                + "a filter by it does not count as a partition filter.");
        }

        if (partitionKeys.Count > 0 && mappedKeys.Length == 0)
        {
            findings.Add(
                $"The table `{table}` is partitioned by {string.Join(", ", partitionKeys.Select(k => $"`{k.Name}`"))}, "
                + $"but `{entity}` maps none of these columns: its queries cannot be limited to partitions.");
        }

        // The partitions of an Iceberg table are not listed as partition keys.
        if (!isIceberg)
        {
            foreach (var column in map.Columns.Where(c => c.IsPartition && c.Expression is null && tableColumns.ContainsKey(c.Name)))
            {
                if (!partitionKeys.Any(k => string.Equals(k.Name, column.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    findings.Add(
                        $"`{entity}.{column.Property.Name}` has [AthenaPartition], but `{column.Name}` is not a partition key of `{table}`: "
                        + "a filter by it passes the partition filter check without limiting the scan.");
                }
            }
        }

        if (!isIceberg)
        {
            foreach (var column in map.Columns.Where(c => c.PartitionTransform != AthenaPartitionTransform.Identity))
            {
                findings.Add(
                    $"`{entity}.{column.Property.Name}` declares the partition transform {column.PartitionTransform}, "
                    + $"but `{table}` is not an Iceberg table: only Iceberg tables have hidden partitions.");
            }
        }

        if (registration.TimeTravel && !isIceberg)
        {
            findings.Add($"The table `{table}` of `{entity}` is not an Iceberg table: `asOf` and `asOfVersion` do not work for it.");
        }
    }

    // Says what is wrong, or nothing when the property can hold the values of the column.
    private static string? DescribeMismatch(AthenaColumn column, string? tableType)
    {
        var type = Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType;
        var normalized = (tableType ?? string.Empty).Trim().ToLowerInvariant();
        var name = TypeNameOnly().Match(normalized).Value;

        var kind = name switch
        {
            "string" or "varchar" or "char" => "text",
            "tinyint" or "smallint" or "int" or "integer" or "bigint" => "integer",
            "float" or "real" or "double" => "floating",
            "decimal" => "decimal",
            "boolean" => "boolean",
            "date" => "date",
            "timestamp" => "timestamp",
            "time" => "time",
            // The engine has two intervals; a TimeSpan holds the one that counts in days to milliseconds (TYPE-12).
            "interval" => normalized.StartsWith("interval day", StringComparison.Ordinal) ? "interval" : "interval year to month",
            "binary" or "varbinary" => "binary",
            "array" or "map" or "struct" or "row" => "complex",
            "json" => "json",
            "uuid" => "uuid",
            "ipaddress" => "ipaddress",
            _ => null
        };

        // A type the checker does not know is not a finding.
        if (kind is null)
        {
            return null;
        }

        string[] expected;

        if (type.IsEnum)
        {
            expected = AthenaEnumMap.For(type).Storage == AthenaEnumStorage.Number ? ["integer"] : ["text"];
        }
        else if (column.Kind == AthenaColumnKind.Binary)
        {
            expected = ["binary"];
        }
        else if (column.Kind == AthenaColumnKind.Json)
        {
            expected = ["complex", "json"];
        }
        else if (type == typeof(string))
        {
            expected = ["text", "json", "uuid"];
        }
        else if (type == typeof(bool))
        {
            expected = ["boolean"];
        }
        else if (IntegerBits(type) is not null)
        {
            expected = ["integer"];
        }
        else if (type == typeof(float) || type == typeof(double))
        {
            expected = ["floating", "integer"];
        }
        else if (type == typeof(decimal) || type == typeof(AthenaDecimal))
        {
            expected = ["decimal", "integer"];
        }
        else if (type == typeof(Guid))
        {
            expected = ["uuid", "text"];
        }
        else if (type == typeof(DateTime))
        {
            expected = ["timestamp", "date"];
        }
        else if (type == typeof(DateTimeOffset))
        {
            expected = ["timestamp"];
        }
        else if (type == typeof(DateOnly))
        {
            expected = ["date"];
        }
        else if (type == typeof(TimeOnly))
        {
            expected = ["time"];
        }
        else if (type == typeof(TimeSpan))
        {
            // Text is read as well: a column of text that holds a TimeSpan the way .NET writes it.
            expected = ["interval", "text"];
        }
        else if (type == typeof(System.Net.IPAddress))
        {
            // Text is read, but the engine compares an address with an address and not with text (TYPE-13).
            expected = ["ipaddress"];
        }
        else
        {
            return null;
        }

        // The text of an address is a string, so a property of text reads a column of addresses (TYPE-13).
        if (!expected.Contains(kind) && !(type == typeof(string) && kind == "ipaddress"))
        {
            var reason = $"the column is {Article(kind)} value, the property expects {string.Join(" or ", expected)}.";

            return type == typeof(System.Net.IPAddress) && kind == "text"
                ? $"{reason} A column of text is read with [AthenaColumn(TryCast = true)], which has the engine compare the addresses, "
                    + $"or with [AthenaConverter(typeof({nameof(AthenaIpAddressTextConverter)}))], which compares the text."
                : reason;
        }

        if (IntegerBits(type) is { } bits && ColumnBits(name) > bits)
        {
            return $"values beyond {bits} bits do not fit.";
        }

        if (type == typeof(float) && name == "double")
        {
            return "the values lose precision.";
        }

        if (type == typeof(decimal)
            && DecimalPrecision().Match(normalized) is { Success: true } precision
            && int.Parse(precision.Groups[1].Value, CultureInfo.InvariantCulture) > 28)
        {
            return $"System.Decimal holds 28 digits, use {nameof(AthenaDecimal)}.";
        }

        return null;
    }

    private static string Article(string kind) => kind is "integer" or "ipaddress" || kind.StartsWith("interval", StringComparison.Ordinal) ? $"an {kind}" : $"a {kind}";

    private static int? IntegerBits(Type type)
        => type == typeof(byte) ? 8 : type == typeof(short) ? 16 : type == typeof(int) ? 32 : type == typeof(long) ? 64 : null;

    private static int ColumnBits(string name)
        => name switch { "tinyint" => 8, "smallint" => 16, "int" or "integer" => 32, _ => 64 };

    private static string TypeName(Type type)
        => Nullable.GetUnderlyingType(type) is { } underlying ? $"{underlying.Name}?" : type.Name;

    // "decimal(38,9)" -> decimal, "array<string>" -> array, "timestamp with time zone" -> timestamp
    [GeneratedRegex("^[a-z]+")]
    private static partial Regex TypeNameOnly();

    [GeneratedRegex(@"^decimal\s*\(\s*(\d+)")]
    private static partial Regex DecimalPrecision();
}
