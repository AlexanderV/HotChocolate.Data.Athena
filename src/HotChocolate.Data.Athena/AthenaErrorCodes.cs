namespace HotChocolate.Data.Athena;

public static class AthenaErrorCodes
{
    public const string ArgumentNotAllowed = "ATHENA_ARGUMENT_NOT_ALLOWED";
    public const string ArgumentOutOfRange = "ATHENA_ARGUMENT_OUT_OF_RANGE";
    public const string AuditFailed = "ATHENA_AUDIT_FAILED";
    public const string Busy = "ATHENA_BUSY";
    public const string CircuitOpen = "ATHENA_CIRCUIT_OPEN";
    public const string ColumnForbidden = "ATHENA_COLUMN_FORBIDDEN";
    public const string DatasetNotAvailable = "ATHENA_DATASET_NOT_AVAILABLE";
    public const string FilterOperatorDisabled = "ATHENA_FILTER_OPERATOR_DISABLED";
    public const string FilterTooComplex = "ATHENA_FILTER_TOO_COMPLEX";
    public const string Forbidden = "ATHENA_FORBIDDEN";
    public const string InvalidCursor = "ATHENA_INVALID_CURSOR";
    public const string InvalidDistinct = "ATHENA_INVALID_DISTINCT";
    public const string InvalidJob = "ATHENA_INVALID_JOB";
    public const string InvalidSort = "ATHENA_INVALID_SORT";
    public const string InvalidValue = "ATHENA_INVALID_VALUE";
    public const string InvalidSql = "ATHENA_INVALID_SQL";
    public const string JobNotFinished = "ATHENA_JOB_NOT_FINISHED";
    public const string LimitTooLarge = "ATHENA_LIMIT_TOO_LARGE";
    public const string NamedQueryChanged = "ATHENA_NAMED_QUERY_CHANGED";
    public const string NamedQueryNotFound = "ATHENA_NAMED_QUERY_NOT_FOUND";
    public const string NullValue = "ATHENA_NULL_VALUE";
    public const string OffsetTooLarge = "ATHENA_OFFSET_TOO_LARGE";
    public const string PartitionFilterRequired = "ATHENA_PARTITION_FILTER_REQUIRED";
    public const string PartitionsUnsupported = "ATHENA_PARTITIONS_UNSUPPORTED";
    public const string QueryCancelled = "ATHENA_QUERY_CANCELLED";
    public const string QueryFailed = "ATHENA_QUERY_FAILED";
    public const string QueryLimitExceeded = "ATHENA_QUERY_LIMIT_EXCEEDED";
    public const string QueryRefused = "ATHENA_QUERY_REFUSED";
    public const string QueryTooLarge = "ATHENA_QUERY_TOO_LARGE";
    public const string QueryTimeout = "ATHENA_QUERY_TIMEOUT";
    public const string QuotaExceeded = "ATHENA_QUOTA_EXCEEDED";
    public const string RequestFailed = "ATHENA_REQUEST_FAILED";
    public const string RuntimeStatisticsUnavailable = "ATHENA_RUNTIME_STATISTICS_UNAVAILABLE";
    public const string ResultTooLarge = "ATHENA_RESULT_TOO_LARGE";
    public const string ResultTruncated = "ATHENA_RESULT_TRUNCATED";
    public const string ScanBudgetExceeded = "ATHENA_SCAN_BUDGET_EXCEEDED";
    public const string ServiceError = "ATHENA_SERVICE_ERROR";
    public const string SortIgnoreCaseDisabled = "ATHENA_SORT_IGNORE_CASE_DISABLED";
    public const string Throttled = "ATHENA_THROTTLED";
    public const string ValueOutOfRange = "ATHENA_VALUE_OUT_OF_RANGE";

    /// <summary>
    /// The group of a code, as the error reference puts it: <see cref="AthenaErrorGroup.None"/> for <c>null</c>, an empty text
    /// and a code this library does not give.
    /// </summary>
    public static AthenaErrorGroup GroupOf(string? code) => code switch
    {
        ArgumentNotAllowed or ArgumentOutOfRange or ColumnForbidden or DatasetNotAvailable or FilterOperatorDisabled
            or FilterTooComplex or Forbidden or LimitTooLarge or OffsetTooLarge or PartitionFilterRequired or QueryRefused
            or SortIgnoreCaseDisabled => AthenaErrorGroup.Policy,
        InvalidCursor or InvalidDistinct or InvalidJob or InvalidSort or JobNotFinished or PartitionsUnsupported
            or RuntimeStatisticsUnavailable => AthenaErrorGroup.Request,
        InvalidSql or NamedQueryChanged or NamedQueryNotFound => AthenaErrorGroup.Server,
        QueryLimitExceeded or QueryTimeout or QueryTooLarge or QuotaExceeded or ResultTooLarge or ResultTruncated
            or ScanBudgetExceeded => AthenaErrorGroup.Limit,
        CircuitOpen or QueryCancelled or QueryFailed or RequestFailed or ServiceError or Throttled => AthenaErrorGroup.AthenaFailure,
        InvalidValue or NullValue or ValueOutOfRange => AthenaErrorGroup.Data,
        Busy => AthenaErrorGroup.Gateway,
        AuditFailed => AthenaErrorGroup.Audit,
        _ => AthenaErrorGroup.None
    };
}
