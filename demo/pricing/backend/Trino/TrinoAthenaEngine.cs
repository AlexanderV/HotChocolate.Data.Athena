using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;

namespace Demo.Api.Trino;

/// <summary>
/// The part of the Athena API that the gateway uses, on top of the REST protocol of Trino: Athena engine v3 is Trino, so the
/// gateway sends it the same SQL it would send to Athena and the library runs its real pipeline (queue, retries, cache,
/// budgets, statistics, stored results) against it. Only the AWS endpoint is replaced.
/// </summary>
public sealed class TrinoAthenaEngine : IDisposable
{
    private const int MaxRows = 1_000_000;
    private const int MaxRetained = 400;

    private readonly HttpClient _http;
    private readonly string _catalog;
    private readonly string _schema;
    private readonly ILogger<TrinoAthenaEngine> _logger;
    private readonly ConcurrentDictionary<string, Execution> _executions = new();
    private readonly ConcurrentQueue<string> _order = new();

    public TrinoAthenaEngine(HttpClient http, string catalog, string schema, ILogger<TrinoAthenaEngine> logger)
    {
        _http = http;
        _catalog = catalog;
        _schema = schema;
        _logger = logger;
    }

    public void Dispose() => _http.Dispose();

    // -- Athena operations ----------------------------------------------------------------------------------------

    public Task<StartQueryExecutionResponse> StartAsync(StartQueryExecutionRequest request, CancellationToken cancellationToken)
    {
        // The token makes a repeated start idempotent, like in Athena: the same token gives the same execution.
        if (request.ClientRequestToken is { Length: > 0 } token && _tokens.TryGetValue(token, out var known))
        {
            return Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = known });
        }

        var execution = new Execution
        {
            Id = Guid.NewGuid().ToString(),
            Sql = request.QueryString,
            Parameters = request.ExecutionParameters ?? [],
            Database = request.QueryExecutionContext?.Database ?? _schema,
            Catalog = request.QueryExecutionContext?.Catalog ?? _catalog,
            WorkGroup = request.WorkGroup ?? "primary",
            OutputLocation = request.ResultConfiguration?.OutputLocation,
            Submitted = DateTime.UtcNow
        };

        _executions[execution.Id] = execution;
        _order.Enqueue(execution.Id);

        if (request.ClientRequestToken is { Length: > 0 } clientToken)
        {
            _tokens[clientToken] = execution.Id;
        }

        Prune();

        // The query runs on its own: a caller that goes away does not stop it, only StopQueryExecution does.
        execution.Task = Task.Run(() => RunAsync(execution));

        return Task.FromResult(new StartQueryExecutionResponse { QueryExecutionId = execution.Id });
    }

    public Task<GetQueryExecutionResponse> GetExecutionAsync(GetQueryExecutionRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new GetQueryExecutionResponse { QueryExecution = Describe(Find(request.QueryExecutionId)) });

    public Task<BatchGetQueryExecutionResponse> BatchGetAsync(BatchGetQueryExecutionRequest request, CancellationToken cancellationToken)
    {
        var response = new BatchGetQueryExecutionResponse { QueryExecutions = [], UnprocessedQueryExecutionIds = [] };

        foreach (var id in request.QueryExecutionIds ?? [])
        {
            if (_executions.TryGetValue(id, out var execution))
            {
                response.QueryExecutions.Add(Describe(execution));
            }
            else
            {
                response.UnprocessedQueryExecutionIds.Add(new UnprocessedQueryExecutionId { QueryExecutionId = id, ErrorCode = "NotFound", ErrorMessage = "Unknown query execution" });
            }
        }

        return Task.FromResult(response);
    }

    public Task<ListQueryExecutionsResponse> ListAsync(ListQueryExecutionsRequest request, CancellationToken cancellationToken)
    {
        var ids = _executions.Values
            .Where(e => request.WorkGroup is null || e.WorkGroup == request.WorkGroup)
            .OrderByDescending(e => e.Submitted)
            .Select(e => e.Id)
            .Take(request.MaxResults is > 0 and var max ? max : 50)
            .ToList();

        return Task.FromResult(new ListQueryExecutionsResponse { QueryExecutionIds = ids });
    }

    public async Task<StopQueryExecutionResponse> StopAsync(StopQueryExecutionRequest request, CancellationToken cancellationToken)
    {
        var execution = Find(request.QueryExecutionId);

        if (execution.State is Phase.Queued or Phase.Running)
        {
            execution.Reason = "Query was cancelled by the user";
            execution.Cancel.Cancel();
            await CancelInTrinoAsync(execution);
        }

        return new StopQueryExecutionResponse();
    }

    public Task<GetQueryResultsResponse> GetResultsAsync(GetQueryResultsRequest request, CancellationToken cancellationToken)
    {
        var execution = Find(request.QueryExecutionId);

        if (execution.State != Phase.Succeeded)
        {
            throw new InvalidRequestException($"Query {execution.Id} is not in the SUCCEEDED state ({execution.State}).")
            {
                ErrorCode = "InvalidRequestException"
            };
        }

        var pageSize = Math.Clamp(request.MaxResults ?? 1000, 1, 1000);
        var offset = request.NextToken is { Length: > 0 } token ? int.Parse(token, CultureInfo.InvariantCulture) : 0;

        // Like Athena: the first row of the first page of a query repeats the names of the columns.
        var total = execution.Rows.Count + 1;
        var from = offset;
        var to = Math.Min(total, offset + pageSize);
        var rows = new List<Row>(to - from);

        for (var i = from; i < to; i++)
        {
            var values = i == 0 ? execution.Columns.Select(c => c.Name).Cast<string?>().ToArray() : execution.Rows[i - 1];
            rows.Add(new Row { Data = [.. values.Select(v => new Datum { VarCharValue = v })] });
        }

        return Task.FromResult(new GetQueryResultsResponse
        {
            ResultSet = new ResultSet
            {
                Rows = rows,
                ResultSetMetadata = new ResultSetMetadata { ColumnInfo = execution.Columns }
            },
            NextToken = to < total ? to.ToString(CultureInfo.InvariantCulture) : null
        });
    }

    public Task<GetWorkGroupResponse> GetWorkGroupAsync(GetWorkGroupRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new GetWorkGroupResponse
        {
            WorkGroup = new WorkGroup
            {
                Name = request.WorkGroup,
                State = WorkGroupState.ENABLED,
                Description = "Local Trino standing in for Athena engine version 3",
                Configuration = new WorkGroupConfiguration
                {
                    EnforceWorkGroupConfiguration = true,
                    BytesScannedCutoffPerQuery = 20L * 1024 * 1024 * 1024,
                    EngineVersion = new EngineVersion { SelectedEngineVersion = "AUTO", EffectiveEngineVersion = "Athena engine version 3" },
                    ResultConfiguration = new ResultConfiguration { OutputLocation = "s3://demo-athena-results/" }
                }
            }
        });

    // -- Direct access for the bootstrap -----------------------------------------------------------------------------

    /// <summary>Runs a statement and waits for its end; the bootstrap uses it for the DDL that the gateway never writes.</summary>
    public async Task<IReadOnlyList<IReadOnlyList<string?>>> ExecuteAsync(string sql, CancellationToken cancellationToken = default)
    {
        var started = await StartAsync(new StartQueryExecutionRequest { QueryString = sql }, cancellationToken);
        var execution = Find(started.QueryExecutionId);

        await execution.Task!.WaitAsync(cancellationToken);

        if (execution.State != Phase.Succeeded)
        {
            throw new InvalidOperationException($"Trino: {execution.Reason}\n{sql}");
        }

        return execution.Rows;
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await ExecuteAsync("SELECT count(*) FROM system.runtime.nodes WHERE state = 'active'", cancellationToken);
            return long.Parse(rows[0][0]!, CultureInfo.InvariantCulture) > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    // -- Running a statement -------------------------------------------------------------------------------------

    private readonly ConcurrentDictionary<string, string> _tokens = new();

    private async Task RunAsync(Execution execution)
    {
        var cancellationToken = execution.Cancel.Token;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/statement")
            {
                Content = new StringContent(ToTrinoSql(execution))
            };
            request.Headers.Add("X-Trino-User", "athena-demo");
            request.Headers.Add("X-Trino-Source", "hotchocolate-data-athena-demo");
            request.Headers.Add("X-Trino-Catalog", execution.Catalog);
            request.Headers.Add("X-Trino-Schema", execution.Database);
            request.Headers.Add("X-Trino-Time-Zone", "UTC");

            using var response = await _http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            var page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

            while (true)
            {
                Read(execution, page);

                if (!page.TryGetProperty("nextUri", out var next))
                {
                    break;
                }

                execution.NextUri = next.GetString();
                page = await _http.GetFromJsonAsync<JsonElement>(execution.NextUri, cancellationToken);
            }

            execution.State = Phase.Succeeded;
        }
        catch (TrinoFailure failure)
        {
            execution.Error = failure.Error;
            execution.Reason = failure.Message;
            execution.State = Phase.Failed;
        }
        catch (OperationCanceledException)
        {
            execution.Reason ??= "Query was cancelled";
            execution.State = Phase.Cancelled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Trino statement {Id} failed", execution.Id);
            execution.Reason = ex.Message;
            execution.Error = new AthenaError { ErrorCategory = 1, ErrorType = 0, Retryable = false, ErrorMessage = ex.Message };
            execution.State = Phase.Failed;
        }
        finally
        {
            execution.Completed = DateTime.UtcNow;
        }
    }

    private void Read(Execution execution, JsonElement page)
    {
        if (page.TryGetProperty("stats", out var stats))
        {
            ReadStats(execution, stats);
        }

        if (page.TryGetProperty("error", out var error))
        {
            throw new TrinoFailure(error);
        }

        if (execution.Columns.Count == 0 && page.TryGetProperty("columns", out var columns))
        {
            foreach (var column in columns.EnumerateArray())
            {
                execution.Columns.Add(CreateColumn(column.GetProperty("name").GetString()!, column.GetProperty("type").GetString()!));
            }
        }

        if (page.TryGetProperty("data", out var data))
        {
            foreach (var row in data.EnumerateArray())
            {
                if (execution.Rows.Count >= MaxRows)
                {
                    throw new TrinoFailure($"The result has more than {MaxRows} rows; the demo engine stops reading it.");
                }

                var values = new string?[execution.Columns.Count];
                var i = 0;

                foreach (var value in row.EnumerateArray())
                {
                    values[i++] = ToText(value);
                }

                execution.Rows.Add(values);
            }
        }
    }

    private static void ReadStats(Execution execution, JsonElement stats)
    {
        execution.State = stats.TryGetProperty("state", out var state) && state.GetString() is "QUEUED" or "WAITING_FOR_RESOURCES"
            ? Phase.Queued
            : Phase.Running;

        execution.ScannedBytes = Math.Max(execution.ScannedBytes, Long(stats, "physicalInputBytes"));
        execution.ProcessedRows = Math.Max(execution.ProcessedRows, Long(stats, "processedRows"));
        execution.ElapsedMs = Long(stats, "elapsedTimeMillis");
        execution.QueuedMs = Long(stats, "queuedTimeMillis");
        execution.CpuMs = Long(stats, "cpuTimeMillis");
        execution.PeakMemoryBytes = Math.Max(execution.PeakMemoryBytes, Long(stats, "peakMemoryBytes"));
    }

    private static long Long(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    // Athena binds the parameters itself; EXECUTE IMMEDIATE is the same binding in Trino.
    private static string ToTrinoSql(Execution execution)
    {
        if (execution.Parameters.Count == 0)
        {
            return execution.Sql;
        }

        return $"EXECUTE IMMEDIATE '{execution.Sql.Replace("'", "''")}' USING {string.Join(", ", execution.Parameters)}";
    }

    // Trino types a value in JSON, Athena returns text: strings stay as they are, the rest is the JSON text itself.
    private static string? ToText(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            _ => value.GetRawText()
        };

    private async Task CancelInTrinoAsync(Execution execution)
    {
        if (execution.NextUri is null)
        {
            return;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, execution.NextUri);
            using var response = await _http.SendAsync(request);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Trino did not confirm the cancellation of {Id}", execution.Id);
        }
    }

    // -- Describing --------------------------------------------------------------------------------------------

    private static ColumnInfo CreateColumn(string name, string type)
    {
        var raw = type.Split('(')[0].Trim();
        var info = new ColumnInfo
        {
            Name = name,
            Label = name,
            Type = raw,
            Nullable = ColumnNullable.UNKNOWN,
            CaseSensitive = raw is "varchar" or "char",
            Precision = raw == "varchar" ? int.MaxValue : null,
            Scale = 0
        };

        if (raw == "decimal" && type.IndexOf('(') is var open and > 0)
        {
            var parts = type[(open + 1)..^1].Split(',');
            info.Precision = int.Parse(parts[0], CultureInfo.InvariantCulture);
            info.Scale = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        }

        return info;
    }

    private QueryExecution Describe(Execution e)
    {
        var state = e.State switch
        {
            Phase.Queued => QueryExecutionState.QUEUED,
            Phase.Running => QueryExecutionState.RUNNING,
            Phase.Succeeded => QueryExecutionState.SUCCEEDED,
            Phase.Failed => QueryExecutionState.FAILED,
            _ => QueryExecutionState.CANCELLED
        };
        var finished = e.State is Phase.Succeeded or Phase.Failed or Phase.Cancelled;
        var total = (long)((e.Completed ?? DateTime.UtcNow) - e.Submitted).TotalMilliseconds;

        return new QueryExecution
        {
            QueryExecutionId = e.Id,
            Query = e.Sql,
            StatementType = StatementType.DML,
            WorkGroup = e.WorkGroup,
            QueryExecutionContext = new QueryExecutionContext { Database = e.Database, Catalog = e.Catalog },
            ResultConfiguration = new ResultConfiguration { OutputLocation = e.OutputLocation is { } o ? $"{o.TrimEnd('/')}/{e.Id}.csv" : null },
            EngineVersion = new EngineVersion { SelectedEngineVersion = "AUTO", EffectiveEngineVersion = "Athena engine version 3" },
            ResultReuseConfiguration = null,
            Status = new QueryExecutionStatus
            {
                State = state,
                StateChangeReason = e.Reason,
                SubmissionDateTime = e.Submitted,
                CompletionDateTime = finished ? e.Completed : null,
                AthenaError = e.Error
            },
            Statistics = new QueryExecutionStatistics
            {
                DataScannedInBytes = e.ScannedBytes,
                EngineExecutionTimeInMillis = Math.Max(0, e.ElapsedMs - e.QueuedMs),
                QueryQueueTimeInMillis = e.QueuedMs,
                TotalExecutionTimeInMillis = total,
                QueryPlanningTimeInMillis = 0,
                ServiceProcessingTimeInMillis = Math.Max(0, total - e.ElapsedMs),
                ResultReuseInformation = new ResultReuseInformation { ReusedPreviousResult = false }
            }
        };
    }

    private Execution Find(string id)
        => _executions.TryGetValue(id, out var execution)
            ? execution
            : throw new InvalidRequestException($"QueryExecution {id} was not found") { ErrorCode = "InvalidRequestException" };

    // The results of the last executions are kept: the pages of a stored result are read later.
    private void Prune()
    {
        while (_order.Count > MaxRetained && _order.TryDequeue(out var id))
        {
            if (_executions.TryRemove(id, out var removed))
            {
                removed.Cancel.Dispose();
            }
        }
    }

    // -- State ---------------------------------------------------------------------------------------------------

    private enum Phase
    {
        Queued,
        Running,
        Succeeded,
        Failed,
        Cancelled
    }

    private sealed class Execution
    {
        public string Id { get; init; } = string.Empty;

        public string Sql { get; init; } = string.Empty;

        public IReadOnlyList<string> Parameters { get; init; } = [];

        public string Database { get; init; } = string.Empty;

        public string Catalog { get; init; } = string.Empty;

        public string WorkGroup { get; init; } = string.Empty;

        public string? OutputLocation { get; init; }

        public DateTime Submitted { get; init; }

        public DateTime? Completed { get; set; }

        public Task? Task { get; set; }

        public CancellationTokenSource Cancel { get; } = new();

        public volatile Phase State = Phase.Queued;

        public string? Reason { get; set; }

        public AthenaError? Error { get; set; }

        public string? NextUri { get; set; }

        public long ScannedBytes { get; set; }

        public long ProcessedRows { get; set; }

        public long ElapsedMs { get; set; }

        public long QueuedMs { get; set; }

        public long CpuMs { get; set; }

        public long PeakMemoryBytes { get; set; }

        public List<ColumnInfo> Columns { get; } = [];

        public List<string?[]> Rows { get; } = [];
    }

    private sealed class TrinoFailure : Exception
    {
        public TrinoFailure(JsonElement error)
            : base(error.GetProperty("message").GetString())
        {
            var type = error.TryGetProperty("errorType", out var t) ? t.GetString() : null;

            Error = new AthenaError
            {
                // 2: the query is wrong (a user error), 1: the service could not run it.
                ErrorCategory = type == "USER_ERROR" ? 2 : 1,
                ErrorType = error.TryGetProperty("errorCode", out var c) ? c.GetInt32() : 0,
                Retryable = false,
                ErrorMessage = Message
            };
        }

        public TrinoFailure(string message)
            : base(message)
        {
            Error = new AthenaError { ErrorCategory = 2, ErrorType = 0, Retryable = false, ErrorMessage = message };
        }

        public AthenaError Error { get; }
    }
}
