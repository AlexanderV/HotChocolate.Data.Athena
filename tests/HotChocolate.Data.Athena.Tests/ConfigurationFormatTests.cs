using System.Collections;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using static HotChocolate.Data.Athena.Tests.ConfigurationTestSupport;

namespace HotChocolate.Data.Athena.Tests;

// DX-06: what the section can say, in which format, and the sample of the documentation page that shows all of it.
public class ConfigurationFormatTests
{
    // ---- the sample of the page

    [Fact]
    public void The_sample_of_the_page_passes_the_check_and_the_validator_and_binds_to_the_values_it_shows()
    {
        var o = Read(Sample().GetSection("Athena"));

        Assert.Equal("zoo_db", o.Database);
        Assert.Equal("AwsDataCatalog", o.Catalog);
        Assert.Equal("primary", o.WorkGroup);
        Assert.Equal("s3://my-athena-results/", o.OutputLocation);
        Assert.Equal("s3://my-athena-results/{principal}/", o.PrincipalOutputLocation);
        Assert.Equal(AthenaResultEncryption.SseKms, o.ResultEncryption);
        Assert.Equal("alias/athena-results", o.ResultKmsKey);
        Assert.Equal("123456789012", o.ResultExpectedBucketOwner);
        Assert.True(o.ResultBucketOwnerFullControl);
        Assert.Equal(AthenaResultReader.S3, o.ResultReader);
        Assert.Equal("INTERACTIVE", o.Priority);

        Assert.Equal(2, o.PriorityClasses.Count);
        Assert.Equal(1, o.PriorityClasses["INTERACTIVE"].Rank);
        Assert.Equal("interactive", o.PriorityClasses["INTERACTIVE"].WorkGroup);
        Assert.Equal(10, o.PriorityClasses["REPORT"].Rank);
        Assert.Equal(15, o.PriorityClasses["REPORT"].MaxConcurrentQueries);
        Assert.True(o.PriorityClasses["REPORT"].ClientSelectable);

        Assert.Equal(AthenaStartupCheckMode.Warn, o.WorkGroupCheck.Mode);
        Assert.Equal(107374182400, o.WorkGroupCheck.MaxBytesScannedCutoff);
        Assert.Equal(["interactive", "reports"], o.WorkGroupCheck.AdditionalWorkGroups);
        Assert.Equal(AthenaStartupCheckMode.Fail, o.TableCheck.Mode);
        Assert.False(o.TableCheck.CheckTypes);
        Assert.Equal(AthenaStartupCheckMode.Fail, o.SettingsCheck.Mode);
        Assert.False(o.SqlSources.RestrictTables);
        Assert.Equal(["zoo_db.species"], o.SqlSources.AllowedTables);
        Assert.Equal(["my_udf"], o.SqlSources.AllowedFunctions);
        Assert.Equal(["sleep"], o.SqlSources.DeniedFunctions);

        Assert.Equal(150, o.DefaultLimit);
        Assert.Equal(2000, o.MaxLimit);
        Assert.Equal(AthenaLimitHandling.Refuse, o.TakeOverLimit);
        Assert.Equal(AthenaLimitHandling.Clamp, o.SkipOverLimit);
        Assert.Equal(5000, o.MaxOffset);
        Assert.Equal(TimeSpan.FromMinutes(30), o.StoredResultLifetime);
        Assert.Equal("Created DESC, Id", o.DefaultOrder);
        Assert.False(o.RequirePartitionFilter);
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), o.Arguments.MinAsOf);
        Assert.Equal(TimeSpan.FromDays(30), o.Arguments.MaxAsOfAge);
        Assert.Equal(10.5, o.Arguments.DefaultSample);
        Assert.Equal(50, o.FilterLimits.MaxPredicates);
        Assert.False(o.FilterOperators["matches"]);

        Assert.Equal(53687091200, o.MaxScannedBytesPerRequest);
        Assert.Equal(1099511627776, o.DailyScanQuota);
        Assert.Equal(1048576, o.PartitionScanEstimates["region"]);
        Assert.Equal(5.00m, o.PricePerTerabyte);
        Assert.Equal("EUR", o.PriceCurrency);

        Assert.Equal(20, o.MaxConcurrentQueries);
        Assert.Equal(500, o.MaxQueuedQueries);
        Assert.Equal(TimeSpan.FromSeconds(10), o.QueueTimeout);
        Assert.Equal(10, o.PrincipalConcurrency["tenant-premium"]);
        Assert.Equal(TimeSpan.FromMilliseconds(500), o.PollInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(20), o.RelationBatchWindow);
        Assert.Equal(4.5, o.ApiRateLimits.Start?.CallsPerSecond);
        Assert.Equal(10, o.ApiRateLimits.Start?.Burst);
        Assert.Equal(3, o.CircuitBreaker?.FailureThreshold);
        Assert.Equal(TimeSpan.FromMinutes(1), o.CircuitBreaker?.BreakDuration);

        Assert.Equal(TimeSpan.FromMinutes(1), o.CacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), o.StaleWhileRevalidate);
        Assert.Equal(134217728, o.CacheMaxBytes);
        Assert.Contains("my_random_udf", o.NondeterministicFunctions);
        Assert.Equal(2097152, o.DistributedCache.MaxBytes);
        Assert.Equal("myapp:athena:result:", o.DistributedCache.KeyPrefix);
        Assert.Equal(TimeSpan.FromDays(2), o.ExecutionIndex.ImmutableLifetime);
        Assert.Equal("myapp:athena:invalidated:", o.Invalidation.KeyPrefix);

        Assert.Equal(Enumerable.Range(1, 32).Select(i => (byte)i), o.CursorSigningKey);
        Assert.Equal(Enumerable.Range(32, 32).Select(i => (byte)i), Assert.Single(o.PreviousCursorSigningKeys));
        Assert.Equal(AthenaAuditDetail.Full, o.AuditDetail);
        Assert.Equal(AthenaAuditFailureMode.Fail, o.AuditFailureMode);
        Assert.Equal(AthenaAttribution.Application | AthenaAttribution.Operation | AthenaAttribution.Field, o.Attribution);
        Assert.Equal(AthenaNullHandling.UseDefault, o.NullHandling);
        Assert.Equal(AthenaNonFiniteHandling.Keep, o.NonFiniteNumberHandling);

        Assert.Equal(500, o.Entities["Order"].MaxLimit);
        Assert.Equal(50, o.Entities["MyApp.Models.AccessLog"].DefaultLimit);
        Assert.Equal(Timeout.InfiniteTimeSpan, o.Entities["MyApp.Models.AccessLog"].TotalTimeout);

        var field = o.Fields["Query.ordersForExport"];

        Assert.Equal(100000, field.MaxLimit);
        Assert.Equal(AthenaLimitHandling.Refuse, field.TakeOverLimit);
        Assert.Equal(2147483647, field.MaxOffset);
        Assert.Equal(TimeSpan.Zero, field.CacheDuration);
        Assert.False(field.Arguments.AllowSample);
        Assert.Equal(AthenaAttribution.All, field.Attribution);
        Assert.True(field.FilterOperators["matches"]);
        Assert.Equal(9223372036854775807, field.MaxResultBytes);
        Assert.Equal(52428800, field.PartitionScanEstimates["day"]);
        Assert.Equal("REPORT", field.Priority);

        var operation = o.Operations["3f2b9c1d5e8a"];

        Assert.Equal(107374182400, operation.MaxScannedBytesPerRequest);
        Assert.Equal(5, operation.MaxQueriesPerRequest);
        Assert.Equal(200, operation.Query.MaxLimit);
        Assert.Equal(TimeSpan.FromMinutes(5), operation.Query.CacheDuration);
    }

    [Fact]
    public void The_sample_names_every_property_of_every_type_the_options_are_made_of()
    {
        var named = new Dictionary<Type, HashSet<string>>();

        Collect(typeof(AthenaOptions), [Sample().GetSection("Athena")], named, 0);

        var missing = named
            .SelectMany(type => PropertiesOf(type.Key).Where(property => !type.Value.Contains(property.Name)).Select(property => $"{type.Key.Name}.{property.Name}"))
            .Order()
            .ToArray();

        Assert.True(missing.Length == 0, "The sample of the page does not name: " + string.Join(", ", missing));
        Assert.Contains(typeof(AthenaOperationSettings), named.Keys);
        Assert.Contains(typeof(AthenaPriorityClass), named.Keys);
    }

    private static void Collect(Type declared, IEnumerable<IConfigurationSection> nodes, Dictionary<Type, HashSet<string>> named, int depth)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        var children = nodes.SelectMany(node => node.GetChildren()).ToArray();

        if (IsValue(type) || depth > 8)
        {
            return;
        }

        if (IsDictionary(type, out var valueType))
        {
            Collect(valueType, children, named, depth + 1);
            return;
        }

        if (IsList(type, out var elementType))
        {
            Collect(elementType, children, named, depth + 1);
            return;
        }

        if (!named.TryGetValue(type, out var names))
        {
            named[type] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var child in children)
        {
            names.Add(child.Key);
        }

        foreach (var property in PropertiesOf(type))
        {
            Collect(property.PropertyType, children.Where(child => child.Key.Equals(property.Name, StringComparison.OrdinalIgnoreCase)), named, depth + 1);
        }
    }

    [Fact]
    public void No_value_of_the_sample_is_the_default_of_its_property()
    {
        var section = Sample().GetSection("Athena");
        var equal = new List<string>();

        Compare("Athena", section, typeof(AthenaOptions), Read(section), new AthenaOptions(), equal);

        // The version the check of the workgroup asks for is the one that is the default: the sample shows it as it is written.
        Assert.Empty(equal.Except(["Athena:WorkGroupCheck:RequiredEngineVersion"]));
    }

    private static void Compare(string path, IConfigurationSection node, Type declared, object? actual, object? baseline, List<string> equal)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;

        if (IsValue(type))
        {
            if (Same(actual, baseline))
            {
                equal.Add(path);
            }

            return;
        }

        if (IsDictionary(type, out var valueType))
        {
            foreach (var child in node.GetChildren())
            {
                var element = ((IDictionary)actual!)[child.Key];
                var known = baseline is IDictionary defaults && defaults.Contains(child.Key);

                if (known)
                {
                    Compare($"{path}:{child.Key}", child, valueType, element, ((IDictionary)baseline!)[child.Key], equal);
                }
                else if (!IsValue(valueType))
                {
                    Compare($"{path}:{child.Key}", child, valueType, element, Activator.CreateInstance(valueType), equal);
                }
            }

            return;
        }

        if (IsList(type, out _))
        {
            return;
        }

        foreach (var child in node.GetChildren())
        {
            var property = PropertiesOf(type).Single(p => p.Name.Equals(child.Key, StringComparison.OrdinalIgnoreCase));
            var before = baseline is null ? null : property.GetValue(baseline);
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

            if (before is null && !IsValue(propertyType) && !IsDictionary(propertyType, out _) && !IsList(propertyType, out _))
            {
                before = Activator.CreateInstance(propertyType);
            }

            Compare($"{path}:{child.Key}", child, property.PropertyType, property.GetValue(actual), before, equal);
        }
    }

    // ---- every property of the options, set from a configuration one by one

    [Fact]
    public void Every_property_of_the_options_can_be_set_from_configuration()
    {
        var values = new Dictionary<string, string?>();
        var probes = new List<Probe>();
        var failures = new List<string>();

        Plan("Athena", typeof(AthenaOptions), new AthenaOptions(), o => o, values, probes, failures, 0);

        var configuration = Memory(values.Select(pair => (pair.Key, pair.Value)).ToArray());
        var options = new AthenaOptions();

        configuration.GetSection("Athena").Bind(options);

        failures.AddRange(AthenaConfigurationCheck.Check(configuration.GetSection("Athena")).Select(finding => "the check says: " + finding));

        foreach (var probe in probes)
        {
            var actual = probe.Read(options);
            var ok = probe.Contained
                ? ((IEnumerable)actual!).Cast<object?>().Any(item => Same(item, probe.Expected))
                : Same(actual, probe.Expected);

            if (!ok)
            {
                failures.Add($"{probe.Path}: expected {Show(probe.Expected)}, read {Show(actual)}");
            }
        }

        Assert.True(probes.Count > 300, $"The walk met only {probes.Count} values: it does not reach the whole options.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private sealed record Probe(string Path, Func<AthenaOptions, object?> Read, object? Expected, bool Contained);

    private static string Show(object? value) => value is byte[] bytes ? Convert.ToBase64String(bytes) : value?.ToString() ?? "null";

    private static void Plan(string path, Type declared, object? baseline, Func<AthenaOptions, object?> read,
        Dictionary<string, string?> values, List<Probe> probes, List<string> failures, int depth)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;

        if (depth > 8)
        {
            failures.Add($"{path}: the types of the options nest deeper than the test walks.");
            return;
        }

        if (IsValue(type))
        {
            var (text, expected) = ValueFor(type, baseline);

            values[path] = text;
            probes.Add(new Probe(path, read, expected, false));
            return;
        }

        if (IsDictionary(type, out var valueType))
        {
            // A key with a dot, like the keys of the layers.
            var key = $"entry.{depth}";
            var existing = baseline as IDictionary;
            var element = existing is not null && existing.Contains(key)
                ? existing[key]
                : IsValue(valueType) ? null : Activator.CreateInstance(valueType);

            Plan($"{path}:{key}", valueType, element, o => ((IDictionary)read(o)!)[key], values, probes, failures, depth + 1);
            return;
        }

        if (IsList(type, out var elementType))
        {
            if (IsValue(elementType))
            {
                var (text, expected) = ValueFor(Nullable.GetUnderlyingType(elementType) ?? elementType, null);

                values[$"{path}:0"] = text;
                probes.Add(new Probe($"{path}:0", read, expected, true));
            }
            else
            {
                failures.Add($"{path}: a list of objects is not covered by the test.");
            }

            return;
        }

        foreach (var property in PropertiesOf(type))
        {
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var current = baseline is null ? null : property.GetValue(baseline);
            var settable = property.SetMethod is { IsPublic: true };
            var simple = IsValue(propertyType);

            if (current is null && !simple && !IsDictionary(propertyType, out _) && !IsList(propertyType, out _) && propertyType.GetConstructor(Type.EmptyTypes) is not null)
            {
                current = Activator.CreateInstance(propertyType);
            }

            if (!settable && (simple || current is null))
            {
                failures.Add($"{path}:{property.Name}: has no public setter and holds nothing the binder could fill.");
                continue;
            }

            Plan($"{path}:{property.Name}", property.PropertyType, simple ? property.GetValue(baseline) : current, o => property.GetValue(read(o)), values, probes, failures, depth + 1);
        }
    }

    // A text for the configuration and the value it has to become, different from the one the property has.
    private static (string Text, object Expected) ValueFor(Type type, object? baseline)
    {
        var invariant = CultureInfo.InvariantCulture;

        if (type == typeof(bool))
        {
            var value = baseline is not true;

            return (value ? "true" : "false", value);
        }

        if (type == typeof(int))
        {
            var value = baseline is int number ? number + 7 : 7;

            return (value.ToString(invariant), value);
        }

        if (type == typeof(long))
        {
            var value = baseline is long number ? number + 7 : 7L;

            return (value.ToString(invariant), value);
        }

        if (type == typeof(double))
        {
            var value = baseline is double number ? number + 0.5 : 0.5;

            return (value.ToString(invariant), value);
        }

        if (type == typeof(decimal))
        {
            var value = baseline is decimal number ? number + 0.25m : 0.25m;

            return (value.ToString(invariant), value);
        }

        if (type == typeof(TimeSpan))
        {
            var value = baseline is TimeSpan span ? span + TimeSpan.FromSeconds(7) : TimeSpan.FromSeconds(7);

            return (value.ToString("c", invariant), value);
        }

        if (type == typeof(DateTimeOffset))
        {
            var value = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(2));

            return (value.ToString("o", invariant), value);
        }

        if (type == typeof(byte[]))
        {
            byte[] value = [1, 2, 3];

            return (Convert.ToBase64String(value), value);
        }

        if (type.IsEnum)
        {
            var value = Enum.GetValues(type).Cast<object>().First(candidate => !Equals(candidate, baseline));

            return (Enum.GetName(type, value)!, value);
        }

        Assert.Equal(typeof(string), type);

        var text = "text:" + Guid.NewGuid().ToString("N")[..6];

        return (text, text);
    }

    // ---- formats

    [Theory]
    [InlineData("00:00:30", "00:00:30")]
    [InlineData("00:00:00.050", "00:00:00.0500000")]
    [InlineData("1.00:00:00", "1.00:00:00")]
    [InlineData("0:30", "00:30:00")]
    [InlineData("00:00:30.5", "00:00:30.5000000")]
    // There are not 24 hours in "hh:mm:ss": the text is read as "d:hh:mm".
    [InlineData("24:00:00", "24.00:00:00")]
    [InlineData("0", "00:00:00")]
    // A whole number is days, not seconds.
    [InlineData("30", "30.00:00:00")]
    [InlineData("-1", "-1.00:00:00")]
    public void A_time_is_read_as_hours_minutes_seconds_and_a_whole_number_is_days(string text, string expected)
    {
        Assert.Equal(TimeSpan.Parse(expected, CultureInfo.InvariantCulture), Bound(("Athena:RetryDelay", text)).RetryDelay);
    }

    [Theory]
    [InlineData("Infinite")]
    [InlineData("30s")]
    [InlineData("PT30S")]
    [InlineData("0.05")]
    [InlineData("")]
    public void A_time_in_another_format_is_an_error_of_the_binder(string text)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Bound(("Athena:RetryDelay", text)));

        Assert.Contains("'Athena:RetryDelay'", exception.Message);
    }

    [Fact]
    public void The_negative_millisecond_is_the_infinite_time_of_the_timeouts()
    {
        var options = Bound(("Athena:TotalTimeout", "-00:00:00.001"), ("Athena:Fields:Query.orders:TotalTimeout", "-00:00:00.001"));

        Assert.Equal(Timeout.InfiniteTimeSpan, options.TotalTimeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, options.Fields["Query.orders"].TotalTimeout);
    }

    [Theory]
    [InlineData("Refuse")]
    [InlineData("refuse")]
    [InlineData("REFUSE")]
    [InlineData(" Refuse ")]
    public void An_enum_is_read_by_its_name_whatever_the_case(string text)
    {
        Assert.Equal(AthenaLimitHandling.Refuse, Bound(("Athena:TakeOverLimit", text)).TakeOverLimit);
    }

    [Fact]
    public void The_binder_also_takes_what_is_no_name_of_an_enum_and_the_check_refuses_it()
    {
        // Numbers, undefined numbers and a list for an enum that is not a set of flags: the binder reads them, and some of them wrongly.
        Assert.Equal(AthenaLimitHandling.Refuse, Bound(("Athena:TakeOverLimit", "1")).TakeOverLimit);
        Assert.Equal((AthenaLimitHandling)99, Bound(("Athena:TakeOverLimit", "99")).TakeOverLimit);
        Assert.Equal(AthenaLimitHandling.Refuse, Bound(("Athena:TakeOverLimit", "Refuse,Clamp")).TakeOverLimit);

        Assert.Equal(3, Check(Memory(("Athena:TakeOverLimit", "1"), ("Athena:SkipOverLimit", "99"), ("Athena:MaxOffset", "7"), ("Athena:QueryTimeout", "00:00:01"),
            ("Athena:AuditDetail", "Full,Off"))).Count);
    }

    [Fact]
    public void A_set_of_flags_is_a_list_of_names_with_commas()
    {
        Assert.Equal(AthenaAttribution.Application | AthenaAttribution.User, Bound(("Athena:Attribution", "Application, User")).Attribution);
        Assert.Equal(AthenaAttribution.Application | AthenaAttribution.User, Bound(("Athena:Attribution", "application,user")).Attribution);
        Assert.Equal(AthenaAttribution.None, Bound(("Athena:Attribution", "None")).Attribution);
        Assert.Equal(AthenaAttribution.Operation, Bound(("Athena:Attribution", "operation")).Attribution);

        Assert.Throws<InvalidOperationException>(() => Bound(("Athena:Attribution", "application|user")));
        Assert.Throws<InvalidOperationException>(() => Bound(("Athena:Attribution", "Application User")));
        Assert.Empty(Check(Memory(("Athena:Attribution", "Application, User"))));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    public void A_boolean_is_true_or_false_whatever_the_case(string text, bool expected)
    {
        Assert.Equal(expected, Bound(("Athena:EncryptCursors", text)).EncryptCursors);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("on")]
    public void A_boolean_in_another_format_is_an_error_of_the_binder(string text)
    {
        Assert.Throws<InvalidOperationException>(() => Bound(("Athena:EncryptCursors", text)));
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("+1000")]
    [InlineData(" 1000 ")]
    public void A_whole_number_has_digits_and_no_separators(string text)
    {
        Assert.Equal(1000, Bound(("Athena:MaxLimit", text)).MaxLimit);
    }

    [Theory]
    [InlineData("1_000")]
    [InlineData("1,000")]
    [InlineData("1e3")]
    [InlineData("5.0")]
    [InlineData("99999999999")]
    [InlineData("50GB")]
    public void A_whole_number_in_another_format_is_an_error_of_the_binder(string text)
    {
        Assert.Throws<InvalidOperationException>(() => Bound(("Athena:MaxLimit", text)));
    }

    [Fact]
    public void The_size_of_a_limit_is_in_bytes_and_the_text_of_a_size_is_an_error()
    {
        Assert.Equal(53687091200, Bound(("Athena:MaxScannedBytesPerRequest", "53687091200")).MaxScannedBytesPerRequest);
        Assert.Equal(long.MaxValue, Bound(("Athena:MaxScannedBytesPerQuery", "9223372036854775807")).MaxScannedBytesPerQuery);
        Assert.Equal(int.MaxValue, Bound(("Athena:Fields:Query.orders:MaxOffset", "2147483647")).Fields["Query.orders"].MaxOffset);
        Assert.Throws<InvalidOperationException>(() => Bound(("Athena:MaxScannedBytesPerRequest", "50GB")));
    }

    [Fact]
    public void A_fraction_is_written_with_a_dot_whatever_the_language_of_the_machine()
    {
        var culture = CultureInfo.CurrentCulture;

        try
        {
            foreach (var name in new[] { "de-DE", "uk-UA", "en-US" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

                var options = Bound(("Athena:PricePerTerabyte", "5.25"), ("Athena:Jitter", "0.5"));

                Assert.Equal(5.25m, options.PricePerTerabyte);
                Assert.Equal(0.5, options.Jitter);
                Assert.Throws<InvalidOperationException>(() => Bound(("Athena:Jitter", "0,5")));
                Assert.Throws<InvalidOperationException>(() => Bound(("Athena:PricePerTerabyte", "5,25")));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void A_moment_has_an_offset_and_without_one_it_is_a_moment_in_the_time_zone_of_the_machine()
    {
        Assert.Equal(TimeSpan.Zero, Bound(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00Z")).Arguments.MinAsOf?.Offset);
        Assert.Equal(TimeSpan.FromHours(2), Bound(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00+02:00")).Arguments.MinAsOf?.Offset);

        var local = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2024, 1, 1));

        Assert.Equal(local, Bound(("Athena:Arguments:MinAsOf", "2024-01-01")).Arguments.MinAsOf?.Offset);
        Assert.Equal(local, Bound(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00")).Arguments.MinAsOf?.Offset);
    }

    [Fact]
    public void A_key_is_base64_and_the_binder_does_not_show_a_value_it_cannot_read()
    {
        Assert.Equal([1, 2, 3], Bound(("Athena:CursorSigningKey", "AQID")).CursorSigningKey);
        Assert.Equal([1, 2], Bound(("Athena:CursorSigningKey:0", "1"), ("Athena:CursorSigningKey:1", "2")).CursorSigningKey);
        Assert.Empty(Bound(("Athena:CursorSigningKey", "")).CursorSigningKey!);

        var exception = Assert.Throws<InvalidOperationException>(() => Bound(("Athena:CursorSigningKey", "not*base64*secret")));

        Assert.Contains("'Athena:CursorSigningKey'", exception.Message);
        Assert.DoesNotContain("not*base64*secret", exception.ToString());
    }

    [Fact]
    public void A_dictionary_takes_any_key_because_only_the_colon_separates_keys()
    {
        var configuration = Json("""
            { "Athena": { "Fields": { "Query.orders": { "MaxLimit": 50 }, "Page`1[T].items": { "MaxLimit": 7 }, "Query.a b/c-d_e": { "MaxLimit": 8 } },
                          "Entities": { "My.Ns.Order": { "DefaultLimit": 3 }, "Ns.Wrapper`1[[System.Int32, System.Private.CoreLib]]": { "DefaultLimit": 4 } },
                          "PrincipalConcurrency": { "tenant.1": 2, "a@b.c": 3 } } }
            """);

        var options = new AthenaOptions();

        configuration.GetSection("Athena").Bind(options);

        Assert.Equal(50, options.Fields["Query.orders"].MaxLimit);
        Assert.Equal(7, options.Fields["Page`1[T].items"].MaxLimit);
        Assert.Equal(8, options.Fields["Query.a b/c-d_e"].MaxLimit);
        Assert.Equal(3, options.Entities["My.Ns.Order"].DefaultLimit);
        Assert.Equal(4, options.Entities["Ns.Wrapper`1[[System.Int32, System.Private.CoreLib]]"].DefaultLimit);
        Assert.Equal(2, options.PrincipalConcurrency["tenant.1"]);
        Assert.Equal(3, options.PrincipalConcurrency["a@b.c"]);
        Assert.Empty(Check(configuration));
    }

    [Fact]
    public void The_options_read_the_names_of_keys_whatever_the_case()
    {
        var options = Bound(("ATHENA:MAXRETRIES", "9"), ("Athena:fields:Query.orders:MAXLIMIT", "5"));

        Assert.Equal(9, options.MaxRetries);
        Assert.Equal(5, options.Fields["Query.orders"].MaxLimit);
        Assert.Empty(Check(Memory(("ATHENA:MAXRETRIES", "9"), ("Athena:fields:Query.orders:MAXLIMIT", "5"))));
    }

    // ---- what the binder of .NET drops without a word, and the check names

    [Fact]
    public void The_binder_drops_a_bad_value_inside_a_dictionary_or_a_list_without_a_word_and_the_check_names_it()
    {
        var configuration = Memory(
            ("Athena:PrincipalConcurrency:a", "1"), ("Athena:PrincipalConcurrency:b", "many"),
            ("Athena:PreviousCursorSigningKeys:0", "AQID"), ("Athena:PreviousCursorSigningKeys:1", "!!!"),
            ("Athena:NondeterministicFunctions:0", "my_udf"));

        var options = new AthenaOptions();

        configuration.GetSection("Athena").Bind(options);

        Assert.Equal(["a"], options.PrincipalConcurrency.Keys);
        Assert.Single(options.PreviousCursorSigningKeys);

        var findings = Check(configuration);

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, finding => finding.Contains("Athena:PrincipalConcurrency:b (\"many\") is not a valid Int32"));
        Assert.Contains(findings, finding => finding.Contains("Athena:PreviousCursorSigningKeys:1 is not valid base64 (the value is not shown)"));
    }

    [Fact]
    public void The_binder_drops_a_whole_layer_for_one_bad_value_in_it_and_the_check_names_the_value()
    {
        var configuration = Memory(
            ("Athena:Fields:Query.orders:MaxLimit", "abc"), ("Athena:Fields:Query.orders:DefaultLimit", "3"),
            ("Athena:Fields:Query.items:MaxLimit", "9"));

        var options = new AthenaOptions();

        configuration.GetSection("Athena").Bind(options);

        Assert.Equal(["Query.items"], options.Fields.Keys);
        Assert.Equal("Configuration key Athena:Fields:Query.orders:MaxLimit (\"abc\") is not a valid Int32.", Assert.Single(Check(configuration)));
    }

    [Fact]
    public void The_binder_names_the_first_bad_value_of_a_plain_property_and_the_check_all_of_them()
    {
        var configuration = Memory(("Athena:MaxLimit", "abc"), ("Athena:RetryDelay", "ten"), ("Athena:Jitter", "0,5"));

        var exception = Assert.Throws<InvalidOperationException>(() => configuration.GetSection("Athena").Bind(new AthenaOptions()));

        Assert.Contains("'Athena:", exception.Message);
        Assert.Equal(3, Check(configuration).Count);
    }

    // ---- what cannot be bound at all

    [Fact]
    public void A_property_that_cannot_be_set_is_ignored_by_the_binder_and_named_by_the_check()
    {
        var configuration = Memory(
            ("U:Fine", "4"),
            ("U:Callback", "x"),
            ("U:Resource", "x"),
            ("U:ReadOnly", "9"),
            ("U:Hidden", "x"),
            ("U:Twin", "3"),
            ("U:Orphan:X", "3"),
            ("U:WriteOnly", "5"),
            ("U:Item", "1"));

        var unbindable = new Unbindable();

        configuration.GetSection("U").Bind(unbindable);

        Assert.Equal(4, unbindable.Fine);
        Assert.Null(unbindable.Callback);
        Assert.Null(unbindable.Resource);
        Assert.Equal(5, unbindable.ReadOnly);
        Assert.Null(unbindable.Hidden);
        Assert.Null(unbindable.Twin);
        Assert.Null(unbindable.Orphan);
        Assert.Equal(0, unbindable.Written);

        var findings = AthenaConfigurationCheck.Check(configuration.GetSection("U"), typeof(Unbindable), new Unbindable());

        Assert.Equal(
            [
                "Configuration key U:Callback cannot be set from configuration: Func`1 is a delegate.",
                "Configuration key U:Hidden cannot be set from configuration: Hider has no public constructor.",
                "Configuration key U:Item is not a property of Unbindable.",
                "Configuration key U:Orphan cannot be set from configuration: Unbindable.Orphan has no public setter.",
                "Configuration key U:ReadOnly cannot be set from configuration: Unbindable.ReadOnly has no public setter.",
                "Configuration key U:Resource cannot be set from configuration: IDisposable is an interface or an abstract class: there is nothing to create.",
                "Configuration key U:Twin cannot be set from configuration: Twin has several constructors with parameters and none without.",
                "Configuration key U:WriteOnly is not a property of Unbindable."
            ],
            findings.ToArray());
    }

    [Theory]
    [InlineData("Callback")]
    [InlineData("Resource")]
    [InlineData("Hidden")]
    [InlineData("Twin")]
    public void A_subtree_for_a_property_the_binder_cannot_create_is_an_error_of_the_binder_and_a_finding_of_the_check(string property)
    {
        var configuration = Memory(($"U:{property}:A", "x"));

        Assert.Throws<InvalidOperationException>(() => configuration.GetSection("U").Bind(new Unbindable()));
        Assert.Contains($"U:{property} cannot be set from configuration", Assert.Single(AthenaConfigurationCheck.Check(configuration.GetSection("U"), typeof(Unbindable), new Unbindable())));
    }

    [Fact]
    public void A_class_with_one_constructor_with_parameters_is_built_by_the_binder_and_the_check_leaves_it_alone()
    {
        var configuration = Memory(("U:Made:X", "3"), ("U:Made:Nothing", "1"), ("U:Struct:Number", "5"), ("U:MaybeStruct:Number", "6"));
        var unbindable = new Unbindable();

        configuration.GetSection("U").Bind(unbindable);

        Assert.Equal(3, unbindable.Made?.X);
        Assert.Equal(5, unbindable.Struct.Number);
        Assert.Equal(6, unbindable.MaybeStruct?.Number);
        Assert.Empty(AthenaConfigurationCheck.Check(configuration.GetSection("U"), typeof(Unbindable), new Unbindable()));
    }

    [Fact]
    public void A_getter_that_throws_and_a_constructor_that_throws_do_not_stop_the_check()
    {
        // The binder sets a property of type object from the text.
        var loose = new Loose();

        Memory(("U:Anything", "x")).GetSection("U").Bind(loose);

        Assert.Equal("x", loose.Anything);

        // The check leaves alone what it cannot read or create: the binder reports that one.
        var configuration = Memory(("U:Anything", "x"), ("U:Trap", "1"), ("U:Exploding:A", "1"));

        Assert.Empty(AthenaConfigurationCheck.Check(configuration.GetSection("U"), typeof(Odd), new Odd()));
    }

    [Fact]
    public void A_value_that_does_not_convert_is_found_in_any_kind_of_dictionary_and_list()
    {
        var configuration = Memory(("U:Concrete:a", "x"), ("U:Lookup:a", "x"), ("U:Numbers:0", "x"), ("U:Numbers:1", "7"));
        var findings = AthenaConfigurationCheck.Check(configuration.GetSection("U"), typeof(Unbindable), new Unbindable());

        Assert.Equal(
            [
                "Configuration key U:Concrete:a (\"x\") is not a valid Int32.",
                "Configuration key U:Lookup:a (\"x\") is not a valid Int32.",
                "Configuration key U:Numbers:0 (\"x\") is not a valid Int32."
            ],
            findings.ToArray());
    }

    public sealed class Loose
    {
        public object? Anything { get; set; }
    }

    public sealed class Odd
    {
        public object? Anything { get; set; }

        public int Trap { get => throw new NotSupportedException(); set { } }

        public Exploder? Exploding { get; set; }
    }

    public sealed class Exploder
    {
        public Exploder() => throw new NotSupportedException();
    }

    public sealed class Maker(int x)
    {
        public int X { get; set; } = x;
    }

    public sealed class Twin
    {
        public Twin(int x) => X = x;

        public Twin(string y) => X = y.Length;

        public int X { get; set; }
    }

    public sealed class Hider
    {
        private Hider()
        {
        }

        public int Value { get; set; }
    }

    public struct Counter
    {
        public int Number { get; set; }
    }

    public sealed class Unbindable
    {
        public int Fine { get; set; }

        public Func<int>? Callback { get; set; }

        public IDisposable? Resource { get; set; }

        public int ReadOnly { get; } = 5;

        public Hider? Hidden { get; set; }

        public Maker? Made { get; set; }

        public Twin? Twin { get; set; }

        public Counter Struct { get; set; }

        public Counter? MaybeStruct { get; set; }

        public Maker? Orphan { get; }

        public int Written;

        public int WriteOnly { set => Written = value; }

        public int this[int index] => index;

        public Dictionary<string, int> Concrete { get; } = new();

        public IReadOnlyDictionary<string, int>? Lookup { get; set; }

        public int[]? Numbers { get; set; }
    }

    private static AthenaOptions Bound(params (string Key, string? Value)[] pairs)
    {
        var options = new AthenaOptions();

        Memory(pairs).GetSection("Athena").Bind(options);

        return options;
    }

}
