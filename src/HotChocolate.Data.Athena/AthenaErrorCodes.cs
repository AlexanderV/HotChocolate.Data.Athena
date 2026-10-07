namespace HotChocolate.Data.Athena;

public static class AthenaErrorCodes
{
    public const string Busy = "ATHENA_BUSY";
    public const string ColumnForbidden = "ATHENA_COLUMN_FORBIDDEN";
    public const string InvalidCursor = "ATHENA_INVALID_CURSOR";
    public const string InvalidSql = "ATHENA_INVALID_SQL";
    public const string PartitionFilterRequired = "ATHENA_PARTITION_FILTER_REQUIRED";
    public const string QueryFailed = "ATHENA_QUERY_FAILED";
    public const string QueryLimitExceeded = "ATHENA_QUERY_LIMIT_EXCEEDED";
    public const string QueryTimeout = "ATHENA_QUERY_TIMEOUT";
    public const string ResultTruncated = "ATHENA_RESULT_TRUNCATED";
    public const string ScanBudgetExceeded = "ATHENA_SCAN_BUDGET_EXCEEDED";
    public const string Throttled = "ATHENA_THROTTLED";
}
