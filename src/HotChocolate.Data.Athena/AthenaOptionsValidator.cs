using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Checks <see cref="AthenaOptions"/> when the application starts (<c>ValidateOnStart</c>), or when the options are
/// first read: a value the gateway cannot use fails the start with every finding at once, instead of being corrected
/// or misread without a word. The settings of entities and fields are checked for their own values: a field may lower
/// <see cref="AthenaOptions.MaxLimit"/> alone, its pages then have that many rows.
/// </summary>
internal sealed class AthenaOptionsValidator : IValidateOptions<AthenaOptions>
{
    public ValidateOptionsResult Validate(string? name, AthenaOptions options)
    {
        var check = new Findings(options.PriorityClasses) { Priced = options.PricePerTerabyte is not null };

        // Rows and offsets.
        check.Positive(nameof(options.DefaultLimit), options.DefaultLimit);
        check.Positive(nameof(options.MaxLimit), options.MaxLimit);

        if (options.DefaultLimit > options.MaxLimit)
        {
            check.Fail($"{nameof(options.DefaultLimit)} ({options.DefaultLimit}) is bigger than {nameof(options.MaxLimit)} ({options.MaxLimit}).");
        }

        check.NotNegative(nameof(options.MaxOffset), options.MaxOffset);
        check.Positive(nameof(options.MaxTotalCount), options.MaxTotalCount);
        check.NotNegative(nameof(options.PricePerTerabyte), options.PricePerTerabyte);
        check.NotNegative(nameof(options.MinBilledBytesPerQuery), options.MinBilledBytesPerQuery);
        check.Positive(nameof(options.StoredResultMaxRows), options.StoredResultMaxRows);
        check.Positive(nameof(options.MaxQueryLength), options.MaxQueryLength);

        // Bytes.
        check.Positive(nameof(options.MaxScannedBytesPerRequest), options.MaxScannedBytesPerRequest);
        check.Positive(nameof(options.MaxScannedBytesPerQuery), options.MaxScannedBytesPerQuery);
        check.Positive(nameof(options.DailyScanQuota), options.DailyScanQuota);
        check.Positive(nameof(options.MonthlyScanQuota), options.MonthlyScanQuota);
        check.Positive(nameof(options.MaxResultBytes), options.MaxResultBytes);
        check.Positive(nameof(options.CacheMaxBytes), options.CacheMaxBytes);
        check.NotNegative(nameof(options.ScanEstimate), options.ScanEstimate);
        check.Estimates(nameof(options.PartitionScanEstimates), options.PartitionScanEstimates);

        // Counts.
        check.Positive(nameof(options.MaxConcurrentQueries), options.MaxConcurrentQueries);
        check.NotNegative(nameof(options.MaxQueuedQueries), options.MaxQueuedQueries);
        check.Positive(nameof(options.MaxConcurrentQueriesPerPrincipal), options.MaxConcurrentQueriesPerPrincipal);

        foreach (var (principal, queries) in options.PrincipalConcurrency)
        {
            check.Positive($"{nameof(options.PrincipalConcurrency)}[\"{principal}\"]", queries);
        }

        foreach (var (priority, priorityClass) in options.PriorityClasses)
        {
            check.PriorityClass($"{nameof(options.PriorityClasses)}[\"{priority}\"]", priority, priorityClass);
        }

        check.Priority(nameof(options.Priority), options.Priority);
        check.Positive(nameof(options.MaxQueriesPerRequest), options.MaxQueriesPerRequest);
        check.Positive(nameof(options.CacheMaxEntries), options.CacheMaxEntries);
        check.Positive(nameof(options.MaxPrincipalClients), options.MaxPrincipalClients);
        check.NotNegative(nameof(options.MaxRetries), options.MaxRetries);

        // Times.
        check.Positive(nameof(options.PollInterval), options.PollInterval);

        if (options.MaxPollInterval < options.PollInterval)
        {
            check.Fail($"{nameof(options.MaxPollInterval)} ({options.MaxPollInterval}) is shorter than {nameof(options.PollInterval)} ({options.PollInterval}).");
        }

        check.Positive(nameof(options.QueryTimeout), options.QueryTimeout);
        check.Timeout(nameof(options.TotalTimeout), options.TotalTimeout);
        check.Wait(nameof(options.QueueTimeout), options.QueueTimeout);
        check.NotNegative(nameof(options.RetryDelay), options.RetryDelay);

        if (!double.IsFinite(options.Jitter) || options.Jitter is < 0 or > 1)
        {
            check.Fail($"{nameof(options.Jitter)} ({options.Jitter}) has to be a number from 0 to 1.");
        }

        if (options.MetricDimensionLimit < 1)
        {
            check.Fail($"{nameof(options.MetricDimensionLimit)} ({options.MetricDimensionLimit}) has to be at least 1.");
        }

        if ((options.MetricDimensions & ~AthenaMetricDimensions.All) != 0)
        {
            check.Fail($"{nameof(options.MetricDimensions)} ({options.MetricDimensions}) names a dimension that does not exist.");
        }

        check.SdkRetries(options.SdkRetries);

        check.NotNegative(nameof(options.RelationBatchWindow), options.RelationBatchWindow);

        if (options.DistributedCache is not { } shared)
        {
            check.Fail($"{nameof(options.DistributedCache)} must not be null.");
        }
        else
        {
            check.Positive($"{nameof(options.DistributedCache)}.{nameof(shared.MaxBytes)}", shared.MaxBytes);
            check.Timeout($"{nameof(options.DistributedCache)}.{nameof(shared.Timeout)}", shared.Timeout);
            check.Positive($"{nameof(options.DistributedCache)}.{nameof(shared.ImmutableLifetime)}", shared.ImmutableLifetime);

            if (string.IsNullOrWhiteSpace(shared.KeyPrefix))
            {
                check.Fail($"{nameof(options.DistributedCache)}.{nameof(shared.KeyPrefix)} must not be empty.");
            }
        }

        if (options.ExecutionIndex is not { } index)
        {
            check.Fail($"{nameof(options.ExecutionIndex)} must not be null.");
        }
        else
        {
            check.Timeout($"{nameof(options.ExecutionIndex)}.{nameof(index.Timeout)}", index.Timeout);
            check.Positive($"{nameof(options.ExecutionIndex)}.{nameof(index.ImmutableLifetime)}", index.ImmutableLifetime);

            if (string.IsNullOrWhiteSpace(index.KeyPrefix))
            {
                check.Fail($"{nameof(options.ExecutionIndex)}.{nameof(index.KeyPrefix)} must not be empty.");
            }
        }

        if (options.Invalidation is not { } invalidation)
        {
            check.Fail($"{nameof(options.Invalidation)} must not be null.");
        }
        else
        {
            check.Timeout($"{nameof(options.Invalidation)}.{nameof(invalidation.Timeout)}", invalidation.Timeout);
            check.Positive($"{nameof(options.Invalidation)}.{nameof(invalidation.MarkLifetime)}", invalidation.MarkLifetime);

            if (string.IsNullOrWhiteSpace(invalidation.KeyPrefix))
            {
                check.Fail($"{nameof(options.Invalidation)}.{nameof(invalidation.KeyPrefix)} must not be empty.");
            }
        }

        if (options.CircuitBreaker is { } breaker)
        {
            if (breaker.FailureThreshold < 1)
            {
                check.Fail($"{nameof(options.CircuitBreaker)}.{nameof(breaker.FailureThreshold)} ({breaker.FailureThreshold}) has to be at least 1.");
            }

            check.Positive($"{nameof(options.CircuitBreaker)}.{nameof(breaker.BreakDuration)}", breaker.BreakDuration);
        }

        if (options.Health is not { } health)
        {
            check.Fail($"{nameof(options.Health)} must not be null.");
        }
        else
        {
            check.NotNegative($"{nameof(options.Health)}.{nameof(health.CacheDuration)}", health.CacheDuration);
            check.NotNegative($"{nameof(options.Health)}.{nameof(health.FailureCacheDuration)}", health.FailureCacheDuration);
            check.Positive($"{nameof(options.Health)}.{nameof(health.ProbeTimeout)}", health.ProbeTimeout);

            if (!Enum.IsDefined(health.Depth))
            {
                check.Fail($"{nameof(options.Health)}.{nameof(health.Depth)} ({health.Depth}) is not a depth of the readiness check.");
            }
        }

        check.NotNegative(nameof(options.CatalogCacheTime), options.CatalogCacheTime);
        check.NotNegative(nameof(options.StatusPollBatchWindow), options.StatusPollBatchWindow);
        check.NotNegative(nameof(options.CacheDuration), options.CacheDuration);
        check.NotNegative(nameof(options.StaleWhileRevalidate), options.StaleWhileRevalidate);
        check.Positive(nameof(options.RevalidationRetryAfter), options.RevalidationRetryAfter);
        check.Wait(nameof(options.AuditTimeout), options.AuditTimeout);
        check.Positive(nameof(options.StoredResultLifetime), options.StoredResultLifetime);
        check.Positive(nameof(options.PrincipalClientLifetime), options.PrincipalClientLifetime);
        check.Reuse(nameof(options.ResultReuseMaxAge), options.ResultReuseMaxAge);

        // Places and keys.
        check.Locations(string.Empty, options.OutputLocation, options.PrincipalOutputLocation);

        var needsKey = options.ResultEncryption is AthenaResultEncryption.SseKms or AthenaResultEncryption.CseKms;

        if (needsKey && string.IsNullOrWhiteSpace(options.ResultKmsKey))
        {
            check.Fail($"{nameof(options.ResultEncryption)} {options.ResultEncryption} needs {nameof(options.ResultKmsKey)}.");
        }

        if (!needsKey && options.ResultKmsKey is not null)
        {
            check.Fail($"{nameof(options.ResultKmsKey)} is set, but {nameof(options.ResultEncryption)} {options.ResultEncryption} does not use a KMS key.");
        }

        if (options.ResultExpectedBucketOwner is { } owner && (owner.Length != 12 || !owner.All(char.IsAsciiDigit)))
        {
            check.Fail($"{nameof(options.ResultExpectedBucketOwner)} (\"{owner}\") is not an AWS account id: it has 12 digits.");
        }

        if (options.CursorSigningKey is { Length: 0 })
        {
            check.Fail($"{nameof(options.CursorSigningKey)} is empty: set a key or leave it null.");
        }

        for (var i = 0; i < options.PreviousCursorSigningKeys.Count; i++)
        {
            if (options.PreviousCursorSigningKeys[i] is not { Length: > 0 })
            {
                check.Fail($"{nameof(options.PreviousCursorSigningKeys)}[{i}] is empty: remove it from the list.");
            }
        }

        if (options.CursorSigningKey is null && options.PreviousCursorSigningKeys.Count > 0)
        {
            check.Fail($"{nameof(options.PreviousCursorSigningKeys)} is set, but there is no {nameof(options.CursorSigningKey)}: the cursors are not signed.");
        }

        if (options.CursorSigningKey is null && options.EncryptCursors)
        {
            check.Fail($"{nameof(options.EncryptCursors)} needs {nameof(options.CursorSigningKey)}: the encryption key is derived from it.");
        }

        if (options.CursorSigningKey is null)
        {
            // The snapshot of a cursor is an id the client could otherwise write itself.
            var unsigned = new List<string>();

            if (options.SnapshotCursors)
            {
                unsigned.Add(nameof(options.SnapshotCursors));
            }

            unsigned.AddRange(options.Entities.Where(l => l.Value.SnapshotCursors == true).Select(l => $"{nameof(options.Entities)}[\"{l.Key}\"].{nameof(options.SnapshotCursors)}"));
            unsigned.AddRange(options.Fields.Where(l => l.Value.SnapshotCursors == true).Select(l => $"{nameof(options.Fields)}[\"{l.Key}\"].{nameof(options.SnapshotCursors)}"));

            foreach (var at in unsigned)
            {
                check.Fail($"{at} needs {nameof(options.CursorSigningKey)}: the snapshot is in the cursor, and a cursor that is not signed lets the client choose it.");
            }
        }

        check.Operators(string.Empty, options.FilterOperators);

        check.Filters(
            nameof(options.FilterLimits),
            options.FilterLimits.MaxPredicates,
            options.FilterLimits.MaxDepth,
            options.FilterLimits.MaxListSize,
            options.FilterLimits.MaxPatternLength,
            options.FilterLimits.MaxRelationFilters);
        check.Arguments(nameof(options.Arguments), options.Arguments);
        check.SlowQueries(nameof(options.SlowQueries), options.SlowQueries);
        check.Rate($"{nameof(options.ApiRateLimits)}.{nameof(options.ApiRateLimits.Start)}", options.ApiRateLimits.Start);
        check.Rate($"{nameof(options.ApiRateLimits)}.{nameof(options.ApiRateLimits.Status)}", options.ApiRateLimits.Status);
        check.Rate($"{nameof(options.ApiRateLimits)}.{nameof(options.ApiRateLimits.Results)}", options.ApiRateLimits.Results);
        check.Rate($"{nameof(options.ApiRateLimits)}.{nameof(options.ApiRateLimits.Other)}", options.ApiRateLimits.Other);

        foreach (var (key, settings) in options.Entities)
        {
            check.Layer($"{nameof(options.Entities)}[\"{key}\"]", settings);
        }

        foreach (var (key, settings) in options.Fields)
        {
            check.Layer($"{nameof(options.Fields)}[\"{key}\"]", settings);
        }

        foreach (var (key, operation) in options.Operations)
        {
            var at = $"{nameof(options.Operations)}[\"{key}\"]";

            check.Layer($"{at}.{nameof(operation.Query)}", operation.Query);
            check.Positive($"{at}.{nameof(operation.MaxScannedBytesPerRequest)}", operation.MaxScannedBytesPerRequest);
            check.Positive($"{at}.{nameof(operation.MaxQueriesPerRequest)}", operation.MaxQueriesPerRequest);
        }

        return check.Failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(check.Failures);
    }

    /// <summary>What is wrong with the settings a function returned for a user, with the same rules as for a layer in the options.</summary>
    internal static IReadOnlyList<string> Check(AthenaUserSettings settings, AthenaOptions options)
    {
        var check = new Findings(options.PriorityClasses) { Priced = options.PricePerTerabyte is not null };

        check.Layer(nameof(settings.Query), settings.Query);
        check.Positive(nameof(settings.MaxScannedBytesPerRequest), settings.MaxScannedBytesPerRequest);
        check.Positive(nameof(settings.MaxQueriesPerRequest), settings.MaxQueriesPerRequest);

        return [.. check.Failures.Select(failure => failure["AthenaOptions.".Length..])];
    }

    private sealed class Findings(IDictionary<string, AthenaPriorityClass> classes)
    {
        // Athena reuses a result for 7 days at most.
        private static readonly TimeSpan s_longestReuse = TimeSpan.FromDays(7);

        public List<string> Failures { get; } = [];

        // The gateway has a price per terabyte: a threshold in money has something to be counted with.
        public bool Priced { get; init; }

        public void Fail(string message) => Failures.Add($"AthenaOptions.{message}");

        public void SdkRetries(AthenaSdkRetryOptions? sdk)
        {
            const string at = nameof(AthenaOptions.SdkRetries);

            if (sdk is null)
            {
                Fail($"{at} must not be null.");
                return;
            }

            NotNegative($"{at}.{nameof(sdk.MaxErrorRetry)}", sdk.MaxErrorRetry);

            if (sdk.Mode is { } mode && !Enum.IsDefined(mode))
            {
                Fail($"{at}.{nameof(sdk.Mode)} ({(int)mode}) is not a retry mode of the AWS SDK.");
            }

            if (!Enum.IsDefined(sdk.Check))
            {
                Fail($"{at}.{nameof(sdk.Check)} ({(int)sdk.Check}) is not a check mode.");
            }
        }

        public void Rate(string at, AthenaApiRate? rate)
        {
            if (rate is null)
            {
                return;
            }

            if (!double.IsFinite(rate.CallsPerSecond) || rate.CallsPerSecond <= 0)
            {
                Fail($"{at}.{nameof(rate.CallsPerSecond)} ({rate.CallsPerSecond}) has to be a number above zero.");
            }

            if (rate.Burst < 1)
            {
                Fail($"{at}.{nameof(rate.Burst)} ({rate.Burst}) has to be at least 1.");
            }
        }

        public void Positive(string at, long? value)
        {
            if (value <= 0)
            {
                Fail($"{at} ({value}) has to be positive.");
            }
        }

        public void Positive(string at, TimeSpan? value)
        {
            if (value <= TimeSpan.Zero)
            {
                Fail($"{at} ({value}) has to be positive.");
            }
        }

        public void NotNegative(string at, long? value)
        {
            if (value < 0)
            {
                Fail($"{at} ({value}) must not be negative.");
            }
        }

        public void NotNegative(string at, decimal? value)
        {
            if (value < 0)
            {
                Fail($"{at} ({value}) must not be negative.");
            }
        }

        public void NotNegative(string at, TimeSpan? value)
        {
            if (value < TimeSpan.Zero)
            {
                Fail($"{at} ({value}) must not be negative.");
            }
        }

        // Timeout.InfiniteTimeSpan lifts a total timeout.
        public void Timeout(string at, TimeSpan? value)
        {
            if (value is { } set && set != System.Threading.Timeout.InfiniteTimeSpan && set <= TimeSpan.Zero)
            {
                Fail($"{at} ({set}) has to be positive; Timeout.InfiniteTimeSpan lifts it.");
            }
        }

        // A wait: zero and Timeout.InfiniteTimeSpan mean something too.
        public void Wait(string at, TimeSpan? value)
        {
            if (value is { } set && set != System.Threading.Timeout.InfiniteTimeSpan && set < TimeSpan.Zero)
            {
                Fail($"{at} ({set}) must not be negative; Timeout.InfiniteTimeSpan waits without a limit.");
            }
        }

        // Athena counts whole minutes, up to 7 days; zero turns the reuse off.
        public void Reuse(string at, TimeSpan? value)
        {
            if (value is not { } set || set == TimeSpan.Zero)
            {
                return;
            }

            if (set < TimeSpan.Zero || set > s_longestReuse || set.Ticks % TimeSpan.TicksPerMinute != 0)
            {
                Fail($"{at} ({set}) has to be whole minutes from 1 to 7 days, or zero to turn the reuse off: Athena counts whole minutes.");
            }
        }

        public void Estimates(string at, IDictionary<string, long> estimates)
        {
            foreach (var (column, bytes) in estimates)
            {
                NotNegative($"{at}[\"{column}\"]", bytes);
            }
        }

        public void Filters(string at, int? predicates, int? depth, int? listSize, int? patternLength, int? relations)
        {
            Positive($"{at}.{nameof(AthenaFilterLimits.MaxPredicates)}", predicates);
            Positive($"{at}.{nameof(AthenaFilterLimits.MaxDepth)}", depth);
            Positive($"{at}.{nameof(AthenaFilterLimits.MaxListSize)}", listSize);
            Positive($"{at}.{nameof(AthenaFilterLimits.MaxPatternLength)}", patternLength);
            NotNegative($"{at}.{nameof(AthenaFilterLimits.MaxRelationFilters)}", relations);
        }

        public void Arguments(string at, AthenaArgumentPolicy policy)
        {
            try
            {
                policy.Validate();
            }
            catch (InvalidOperationException ex)
            {
                Fail($"{at}: {ex.Message}");
            }
        }

        // The values a layer sets; AthenaSettings.Unlimited and long.MaxValue lift a limit.
        // at names the layer, it is empty for the global options.
        public void Locations(string at, string? location, string? template)
        {
            var prefix = at.Length == 0 ? string.Empty : $"{at}.";

            if (location is not null && !location.StartsWith("s3://", StringComparison.Ordinal))
            {
                Fail($"{prefix}{nameof(AthenaOptions.OutputLocation)} (\"{location}\") is not an S3 location: it starts with \"s3://\".");
            }

            if (template is not null && AthenaOutputLocation.Problem(template) is { } problem)
            {
                Fail($"{prefix}{nameof(AthenaOptions.PrincipalOutputLocation)} (\"{template}\") {problem}.");
            }
        }

        public void Operators(string at, IDictionary<string, bool> operators)
        {
            foreach (var name in operators.Keys.Where(string.IsNullOrWhiteSpace))
            {
                Fail($"{(at.Length == 0 ? string.Empty : at + ".")}{nameof(AthenaOptions.FilterOperators)} has a name that is empty: name the operator as the schema does (\"matches\").");
            }
        }

        // A class: a name the schema can have, a workgroup that is named, a cap that is a number of queries.
        public void PriorityClass(string at, string name, AthenaPriorityClass? priorityClass)
        {
            if (!AthenaPriorities.ValidName().IsMatch(name))
            {
                Fail($"{at} has a name that is not one of the schema: use letters, digits and \"_\", not starting with a digit.");
            }

            if (priorityClass is null)
            {
                Fail($"{at} must not be null.");
                return;
            }

            Positive($"{at}.{nameof(priorityClass.MaxConcurrentQueries)}", priorityClass.MaxConcurrentQueries);

            if (priorityClass.WorkGroup is { } workGroup && string.IsNullOrWhiteSpace(workGroup))
            {
                Fail($"{at}.{nameof(priorityClass.WorkGroup)} is empty: name the workgroup or leave it null.");
            }
        }

        // The class a layer or the options assign has to be declared.
        public void Priority(string at, string? name)
        {
            if (name is not null && !classes.ContainsKey(name))
            {
                Fail($"{at} (\"{name}\") is not a class of {nameof(AthenaOptions.PriorityClasses)}.");
            }
        }

        public void Layer(string at, AthenaSettings settings)
        {
            Priority($"{at}.{nameof(settings.Priority)}", settings.Priority);
            Operators(at, settings.FilterOperators);
            Locations(at, settings.OutputLocation, settings.PrincipalOutputLocation);
            Positive($"{at}.{nameof(settings.DefaultLimit)}", settings.DefaultLimit);
            Positive($"{at}.{nameof(settings.MaxLimit)}", settings.MaxLimit);

            if (settings.DefaultLimit > settings.MaxLimit)
            {
                Fail($"{at}.{nameof(settings.DefaultLimit)} ({settings.DefaultLimit}) is bigger than {nameof(settings.MaxLimit)} ({settings.MaxLimit}).");
            }

            NotNegative($"{at}.{nameof(settings.MaxOffset)}", settings.MaxOffset);
            Positive($"{at}.{nameof(settings.MaxTotalCount)}", settings.MaxTotalCount);
            Positive($"{at}.{nameof(settings.StoredResultMaxRows)}", settings.StoredResultMaxRows);
            Positive($"{at}.{nameof(settings.MaxQueryLength)}", settings.MaxQueryLength);
            Positive($"{at}.{nameof(settings.MaxScannedBytesPerQuery)}", settings.MaxScannedBytesPerQuery);
            Positive($"{at}.{nameof(settings.MaxResultBytes)}", settings.MaxResultBytes);
            NotNegative($"{at}.{nameof(settings.MaxRetries)}", settings.MaxRetries);
            NotNegative($"{at}.{nameof(settings.RelationBatchWindow)}", settings.RelationBatchWindow);
            Timeout($"{at}.{nameof(settings.TotalTimeout)}", settings.TotalTimeout);
            Positive($"{at}.{nameof(settings.QueryTimeout)}", settings.QueryTimeout);
            NotNegative($"{at}.{nameof(settings.CacheDuration)}", settings.CacheDuration);
            NotNegative($"{at}.{nameof(settings.StaleWhileRevalidate)}", settings.StaleWhileRevalidate);
            Reuse($"{at}.{nameof(settings.ResultReuseMaxAge)}", settings.ResultReuseMaxAge);
            Estimates($"{at}.{nameof(settings.PartitionScanEstimates)}", settings.PartitionScanEstimates);
            Filters(at, settings.MaxFilterPredicates, settings.MaxFilterDepth, settings.MaxFilterListSize, settings.MaxFilterPatternLength, settings.MaxFilterRelations);
            Arguments($"{at}.{nameof(settings.Arguments)}", settings.Arguments);
            SlowQueries($"{at}.{nameof(settings.SlowQueries)}", settings.SlowQueries);
        }

        // The thresholds of the slow query log; Timeout.InfiniteTimeSpan, long.MaxValue and decimal.MaxValue lift one of the layer before.
        public void SlowQueries(string at, AthenaSlowQueryOptions? slow)
        {
            if (slow is null)
            {
                Fail($"{at} must not be null.");

                return;
            }

            if (slow.SlowThreshold is { } duration && duration != System.Threading.Timeout.InfiniteTimeSpan && duration < TimeSpan.Zero)
            {
                Fail($"{at}.{nameof(slow.SlowThreshold)} ({duration}) must not be negative; Timeout.InfiniteTimeSpan lifts it.");
            }

            if (slow.ExpensiveThresholdBytes is < 0 and var bytes)
            {
                Fail($"{at}.{nameof(slow.ExpensiveThresholdBytes)} ({bytes}) must not be negative; long.MaxValue lifts it.");
            }

            if (slow.ExpensiveThresholdPrice is < 0 and var price)
            {
                Fail($"{at}.{nameof(slow.ExpensiveThresholdPrice)} ({price}) must not be negative; decimal.MaxValue lifts it.");
            }

            if (slow.Price is { } threshold && !Priced)
            {
                Fail($"{at}.{nameof(slow.ExpensiveThresholdPrice)} ({threshold}) needs {nameof(AthenaOptions.PricePerTerabyte)}: without a price the gateway cannot tell what a query costs.");
            }

            if (slow.Level is { } level && !Enum.IsDefined(level))
            {
                Fail($"{at}.{nameof(slow.Level)} ({(int)level}) is not a log level.");
            }
        }
    }
}
