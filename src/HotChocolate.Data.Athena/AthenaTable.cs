using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The name of a table with its database and catalog as separate values, so that any of them may contain
/// a dot or a slash: <c>new AthenaTable("events", "analytics", "s3tablescatalog/my-bucket")</c>.
/// A string converts implicitly and is split at the dots outside of double quotes.
/// </summary>
public readonly record struct AthenaTable
{
    public AthenaTable(string name, string? database = null, string? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("The table name must not be empty.", nameof(name));
        }

        if (database is not null && string.IsNullOrWhiteSpace(database))
        {
            throw new ArgumentException("The database name must not be empty.", nameof(database));
        }

        if (catalog is not null && string.IsNullOrWhiteSpace(catalog))
        {
            throw new ArgumentException("The catalog name must not be empty.", nameof(catalog));
        }

        if (catalog is not null && database is null)
        {
            throw new ArgumentException("A catalog needs a database.", nameof(database));
        }

        Name = name;
        Database = database;
        Catalog = catalog;
    }

    public string Name { get; }

    /// <summary>The database (Glue schema, S3 Tables namespace); the default of the query when not set.</summary>
    public string? Database { get; }

    /// <summary>The data catalog; the default of the query when not set.</summary>
    public string? Catalog { get; }

    /// <summary>
    /// Reads <c>table</c>, <c>database.table</c> or <c>catalog.database.table</c>. A part in double quotes
    /// is taken as it is: <c>"my.db"."tab.le"</c>; a quote inside of it is doubled.
    /// </summary>
    public static AthenaTable Parse(string qualifiedName)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);

        var parts = new List<string>();
        var part = new System.Text.StringBuilder();
        var quoted = false;

        for (var i = 0; i < qualifiedName.Length; i++)
        {
            var c = qualifiedName[i];

            if (c == '"')
            {
                if (quoted && i + 1 < qualifiedName.Length && qualifiedName[i + 1] == '"')
                {
                    part.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (c == '.' && !quoted)
            {
                parts.Add(part.ToString().Trim());
                part.Clear();
            }
            else
            {
                part.Append(c);
            }
        }

        parts.Add(part.ToString().Trim());

        if (quoted || parts.Count > 3 || parts.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException(
                $"`{qualifiedName}` is not a table name. Expected table, database.table or catalog.database.table; "
                + $"use {nameof(AthenaTable)} for names with dots.",
                nameof(qualifiedName));
        }

        return parts.Count switch
        {
            1 => new AthenaTable(parts[0]),
            2 => new AthenaTable(parts[1], parts[0]),
            _ => new AthenaTable(parts[2], parts[1], parts[0])
        };
    }

    /// <summary>The name as <see cref="Parse"/> reads it: a part with a dot or a quote in it is quoted.</summary>
    internal string ToText()
        => string.Join(
            ".",
            new[] { Catalog, Database, Name }
                .Where(part => part is not null)
                .Select(part => part!.Contains('.') || part.Contains('"') ? $"\"{part.Replace("\"", "\"\"")}\"" : part));

    /// <summary>The name with every part quoted: <c>"catalog"."database"."table"</c>.</summary>
    public string ToSql()
        => string.Join(
            ".",
            new[] { Catalog, Database, Name }.Where(part => part is not null).Select(part => PrestoSqlFormatter.QuoteIdentifier(part!)));

    /// <summary>
    /// The metadata table of an Iceberg table: <c>"orders$snapshots"</c> for <c>suffix</c> <c>snapshots</c>, in the same database
    /// and catalog. The other kinds are <c>history</c>, <c>manifests</c>, <c>files</c>, <c>partitions</c> and <c>refs</c>.
    /// </summary>
    public AthenaTable Metadata(string suffix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suffix);

        return new AthenaTable($"{Name}${suffix}", Database, Catalog);
    }

    /// <summary>The last identifier of a table written as SQL: <c>"db"."zones"</c> is <c>"zones"</c>.</summary>
    internal static string LastPart(string sql)
    {
        if (!sql.EndsWith('"'))
        {
            return sql;
        }

        // A quote inside of an identifier is doubled: the identifier starts at the last quote that is not part of a pair.
        for (var i = sql.Length - 2; i >= 0; i--)
        {
            if (sql[i] != '"')
            {
                continue;
            }

            if (i > 0 && sql[i - 1] == '"')
            {
                i--;
                continue;
            }

            return sql[i..];
        }

        return sql;
    }

    public override string ToString() => Name is null ? string.Empty : ToSql();

    public static implicit operator AthenaTable(string qualifiedName) => Parse(qualifiedName);
}
