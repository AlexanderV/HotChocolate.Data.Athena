using System.Diagnostics;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the metrics of the gateway can be told apart by besides their own tags (<see cref="AthenaOptions.MetricDimensions"/>, OBS-05).
/// The tags are named <c>athena.workgroup</c>, <c>athena.table</c>, <c>athena.field</c>, <c>athena.operation</c>, <c>athena.tenant</c> and <c>athena.priority</c>.
/// </summary>
[Flags]
public enum AthenaMetricDimensions
{
    /// <summary>No dimension: the metrics have the tags they have always had.</summary>
    None = 0,

    /// <summary>The workgroup the statement runs in; <c>primary</c> when neither the query nor the options name one.</summary>
    WorkGroup = 1,

    /// <summary>The main table of the statement without quotes and in lower case (<c>sales.orders</c>); a statement that has no single table has none.</summary>
    Table = 2,

    /// <summary>The coordinates of the GraphQL field the statement was made for (<c>Query.orders</c>).</summary>
    Field = 4,

    /// <summary>The name of the GraphQL operation. The client chooses it: see the warning at <see cref="AthenaOptions.MetricDimensions"/>.</summary>
    Operation = 8,

    /// <summary>The tenant or user of <c>AddAthenaPrincipal</c> (<see cref="AthenaStatement.Principal"/>).</summary>
    Tenant = 16,

    /// <summary>The priority class of the statement (<see cref="AthenaStatement.Priority"/>, PERF-14): the names are declared by the server, so there are few of them.</summary>
    Priority = 32,

    /// <summary>Every dimension.</summary>
    All = WorkGroup | Table | Field | Operation | Tenant | Priority
}

/// <summary>
/// The tags of the metrics of one statement (OBS-05). Every dimension keeps at most <see cref="AthenaOptions.MetricDimensionLimit"/>
/// different values: the first ones get their own value, the rest are <see cref="Other"/>, so that a name a client makes up cannot
/// grow the number of series without a limit. A statement with no value for a dimension has <see cref="None"/>.
/// </summary>
public sealed class AthenaMetricTags
{
    /// <summary>The value of a dimension the statement has nothing for.</summary>
    public const string None = "(none)";

    /// <summary>The value of every value that came after the limit of its dimension was reached.</summary>
    public const string Other = "(other)";

    /// <summary>A longer value is cut: the values are kept in memory.</summary>
    public const int MaxLength = 128;

    private readonly AthenaOptions _options;

    private readonly Dimension[] _dimensions =
    [
        new(AthenaMetricDimensions.WorkGroup, "athena.workgroup", (statement, options) => statement.WorkGroup ?? options.WorkGroup ?? "primary"),
        new(AthenaMetricDimensions.Table, "athena.table", (statement, _) => statement.Table),
        new(AthenaMetricDimensions.Field, "athena.field", (statement, _) => statement.Field),
        new(AthenaMetricDimensions.Operation, "athena.operation", (statement, _) => statement.Operation),
        new(AthenaMetricDimensions.Tenant, "athena.tenant", (statement, _) => statement.Principal),
        new(AthenaMetricDimensions.Priority, "athena.priority", (statement, _) => statement.Priority)
    ];

    /// <param name="options">The options of the gateway; the dimensions and the limit are read from them for every statement.</param>
    public AthenaMetricTags(AthenaOptions options)
    {
        _options = options;
    }

    /// <summary>The tags of the dimensions the server switched on, none for the default.</summary>
    public TagList For(AthenaStatement statement)
    {
        var tags = new TagList();
        var wanted = _options.MetricDimensions;

        foreach (var dimension in _dimensions)
        {
            if ((wanted & dimension.Flag) != 0)
            {
                tags.Add(dimension.Key, dimension.Value(statement, _options));
            }
        }

        return tags;
    }

    private sealed class Dimension(
        AthenaMetricDimensions flag,
        string key,
        Func<AthenaStatement, AthenaOptions, string?> read)
    {
        private readonly HashSet<string> _admitted = new(StringComparer.Ordinal);

        public AthenaMetricDimensions Flag { get; } = flag;

        public string Key { get; } = key;

        public string Value(AthenaStatement statement, AthenaOptions options)
        {
            var value = read(statement, options);

            if (string.IsNullOrEmpty(value))
            {
                return None;
            }

            if (value.Length > MaxLength)
            {
                value = value[..MaxLength];
            }

            // The limit is exact: two statements with new values do not both take the last place.
            lock (_admitted)
            {
                if (_admitted.Contains(value))
                {
                    return value;
                }

                if (_admitted.Count >= options.MetricDimensionLimit)
                {
                    return Other;
                }

                _admitted.Add(value);

                return value;
            }
        }
    }
}
