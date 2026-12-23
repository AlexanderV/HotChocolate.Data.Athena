using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static HotChocolate.Data.Athena.Tests.ConfigurationTestSupport;

namespace HotChocolate.Data.Athena.Tests;

// DX-06: what the check of the section finds, how it says it, and what it does with the findings.
public class ConfigurationCheckTests
{
    // ---- a key that is not a property

    [Fact]
    public void A_key_that_is_a_typo_of_a_property_is_named_with_the_property()
    {
        var findings = Check(Memory(("Athena:MaxRetrys", "3")));

        Assert.Equal("Configuration key Athena:MaxRetrys is not a property of AthenaOptions; did you mean MaxRetries?", Assert.Single(findings));
    }

    [Theory]
    [InlineData("Athena:MaxLimt", "AthenaOptions", "MaxLimit")]
    [InlineData("Athena:Fields:Query.orders:Whatever", "AthenaSettings", null)]
    // Two edits are allowed for a name of six letters, three are not for one of eight, and four are never.
    [InlineData("Athena:MaxLim", "AthenaOptions", "MaxLimit")]
    [InlineData("Athena:MaxLxmxx", "AthenaOptions", null)]
    [InlineData("Athena:MaxScannedBytesPerReqxxxx", "AthenaOptions", null)]
    [InlineData("Athena:MaxScannedBytesPerRequxst", "AthenaOptions", "MaxScannedBytesPerRequest")]
    [InlineData("Athena:ApiRateLimits:Strat", "AthenaApiRateLimits", "Start")]
    [InlineData("Athena:Fields:Query.orders:MaxLimt", "AthenaSettings", "MaxLimit")]
    [InlineData("Athena:Fields:Query.orders:Arguments:AllowSkp", "AthenaArgumentPolicy", "AllowSkip")]
    [InlineData("Athena:Entities:Order:DefaltLimit", "AthenaSettings", "DefaultLimit")]
    [InlineData("Athena:Operations:abc:MaxQueriesPerRequst", "AthenaOperationSettings", "MaxQueriesPerRequest")]
    [InlineData("Athena:Operations:abc:Query:MaxLimt", "AthenaSettings", "MaxLimit")]
    [InlineData("Athena:PriorityClasses:REPORT:Rnk", "AthenaPriorityClass", "Rank")]
    [InlineData("Athena:CircuitBreaker:FailureThreshhold", "AthenaCircuitBreakerOptions", "FailureThreshold")]
    [InlineData("Athena:FilterLimits:MaxDepht", "AthenaFilterLimits", "MaxDepth")]
    [InlineData("Athena:DistributedCache:KeyPrefx", "AthenaDistributedCacheOptions", "KeyPrefix")]
    [InlineData("Athena:SqlSources:AllowedTable", "AthenaSqlSourceOptions", "AllowedTables")]
    [InlineData("Athena:WorkGroupCheck:Mod", "AthenaWorkGroupCheckOptions", "Mode")]
    public void A_key_is_looked_up_in_the_type_of_the_object_it_is_in(string key, string owner, string? suggestion)
    {
        var expected = $"Configuration key {key} is not a property of {owner}{(suggestion is null ? "." : $"; did you mean {suggestion}?")}";

        Assert.Equal(expected, Assert.Single(Check(Memory((key, "1")))));
    }

    [Fact]
    public void A_key_that_is_far_from_any_property_is_named_without_a_suggestion()
    {
        Assert.Equal(
            "Configuration key Athena:Whatever is not a property of AthenaOptions.",
            Assert.Single(Check(Memory(("Athena:Whatever", "1")))));

        // The tolerance grows with the length of the name: a short one has to be off by one letter.
        Assert.Equal(
            "Configuration key Athena:Rnk is not a property of AthenaOptions.",
            Assert.Single(Check(Memory(("Athena:Rnk", "1")))));
    }

    [Fact]
    public void The_case_does_not_count_for_the_suggestion_and_a_tie_goes_to_the_first_name()
    {
        Assert.Equal(
            "Configuration key Athena:MAXRETRYS is not a property of AthenaOptions; did you mean MaxRetries?",
            Assert.Single(Check(Memory(("Athena:MAXRETRYS", "1")))));

        // One letter from MaxSample and from MinSample: the first of them by name.
        Assert.Equal(
            "Configuration key Athena:Arguments:MixSample is not a property of AthenaArgumentPolicy; did you mean MaxSample?",
            Assert.Single(Check(Memory(("Athena:Arguments:MixSample", "1")))));
    }

    [Fact]
    public void A_key_that_differs_only_by_case_is_the_property()
    {
        Assert.Empty(Check(Memory(("athena:maxretries", "3"), ("ATHENA:FIELDS:Query.orders:MAXLIMIT", "3"), ("Athena:fIlTeRlImItS:maxdepth", "3"))));
    }

    [Fact]
    public void An_internal_property_is_no_property_for_the_configuration()
    {
        Assert.Equal(
            "Configuration key Athena:CursorKeys is not a property of AthenaOptions.",
            Assert.Single(Check(Memory(("Athena:CursorKeys:0", "AQID")))));
    }

    [Fact]
    public void The_keys_of_a_dictionary_are_not_property_names()
    {
        Assert.Empty(Check(Memory(
            ("Athena:Fields:Whatever:MaxLimit", "3"),
            ("Athena:Entities:Anything.at.all:MaxLimit", "3"),
            ("Athena:Operations:no-such-id:MaxQueriesPerRequest", "3"),
            ("Athena:PrincipalConcurrency:nobody", "3"),
            ("Athena:FilterOperators:nothing", "true"))));
    }

    [Fact]
    public void A_whole_configuration_instead_of_a_section_says_to_pass_the_section()
    {
        var configuration = Memory(("Athena:MaxRetries", "3"), ("Logging:LogLevel:Default", "Warning"), ("AllowedHosts", "*"));
        var findings = AthenaConfigurationCheck.Check(configuration);

        Assert.Equal(
        [
            "Configuration key AllowedHosts is not a property of AthenaOptions.",
            "Configuration key Athena is not a property of AthenaOptions; it looks like the whole configuration was passed: pass the section, configuration.GetSection(\"Athena\").",
            "Configuration key Logging is not a property of AthenaOptions."
        ], findings.ToArray());

        var exception = Assert.Throws<OptionsValidationException>(() => Read(configuration));

        Assert.Equal(3, exception.Failures.Count());

        // The name is found in any case, and only at the top: a key of this name deeper is a key like any other.
        Assert.Contains("pass the section", Assert.Single(AthenaConfigurationCheck.Check(Memory(("athena:MaxRetries", "3")))));
        Assert.Equal(
            "Configuration key Arguments:Athena is not a property of AthenaArgumentPolicy.",
            Assert.Single(AthenaConfigurationCheck.Check(Memory(("Arguments:Athena", "1")))));
    }

    [Fact]
    public void A_section_called_athena_inside_the_section_is_a_key_like_another_one()
    {
        // The hint is for the whole configuration only: a section that has a key of this name is just mistaken.
        Assert.Equal(
            "Configuration key Athena:Athena is not a property of AthenaOptions.",
            Assert.Single(Check(Memory(("Athena:Athena:MaxRetries", "3")))));
    }

    // ---- a value where it cannot be

    [Fact]
    public void A_value_where_an_object_is_made_of_properties_is_named()
    {
        Assert.Equal(
            "Configuration key Athena:FilterLimits has a value, but AthenaFilterLimits is made of properties: write them as sub-keys (Athena:FilterLimits:<property>).",
            Assert.Single(Check(Memory(("Athena:FilterLimits", "3")))));

        Assert.Equal(
            "Configuration key Athena:Fields:Query.orders has a value, but AthenaSettings is made of properties: write them as sub-keys (Athena:Fields:Query.orders:<property>).",
            Assert.Single(Check(Memory(("Athena:Fields:Query.orders", "3")))));
    }

    [Fact]
    public void A_value_where_a_dictionary_or_a_list_is_wanted_is_named()
    {
        Assert.Equal(
            "Configuration key Athena:Fields has a value, but it is a dictionary: write a sub-key for each entry (Athena:Fields:<key>).",
            Assert.Single(Check(Memory(("Athena:Fields", "x")))));

        Assert.Equal(
            "Configuration key Athena:SqlSources:AllowedTables has a value, but it is a list: write a JSON array or the keys Athena:SqlSources:AllowedTables:0, Athena:SqlSources:AllowedTables:1.",
            Assert.Single(Check(Memory(("Athena:SqlSources:AllowedTables", "zoo.species")))));
    }

    [Fact]
    public void Sub_keys_where_one_value_is_wanted_are_named_and_an_array_of_bytes_may_have_them()
    {
        Assert.Equal(
            "Configuration key Athena:MaxLimit has sub-keys, but it is one value (Int32).",
            Assert.Single(Check(Memory(("Athena:MaxLimit:Foo", "1")))));

        Assert.Equal(
            "Configuration key Athena:Fields:Query.orders:TakeOverLimit has sub-keys, but it is one value (AthenaLimitHandling).",
            Assert.Single(Check(Memory(("Athena:Fields:Query.orders:TakeOverLimit:Foo", "Refuse")))));

        Assert.Empty(Check(Memory(("Athena:CursorSigningKey:0", "1"), ("Athena:CursorSigningKey:1", "2"))));
    }

    // ---- a value that does not convert

    [Fact]
    public void A_value_that_does_not_convert_is_named_with_the_value_and_the_type()
    {
        Assert.Equal("Configuration key Athena:MaxLimit (\"abc\") is not a valid Int32.", Assert.Single(Check(Memory(("Athena:MaxLimit", "abc")))));
        Assert.Equal("Configuration key Athena:RetryDelay (\"ten\") is not a valid TimeSpan.", Assert.Single(Check(Memory(("Athena:RetryDelay", "ten")))));
        Assert.Equal("Configuration key Athena:EncryptCursors (\"yes\") is not a valid Boolean.", Assert.Single(Check(Memory(("Athena:EncryptCursors", "yes")))));
        Assert.Equal("Configuration key Athena:Jitter (\"0,5\") is not a valid Double.", Assert.Single(Check(Memory(("Athena:Jitter", "0,5")))));
        Assert.Equal("Configuration key Athena:PricePerTerabyte (\"5,25\") is not a valid Decimal.", Assert.Single(Check(Memory(("Athena:PricePerTerabyte", "5,25")))));
        Assert.Equal("Configuration key Athena:MaxScannedBytesPerRequest (\"50GB\") is not a valid Int64.", Assert.Single(Check(Memory(("Athena:MaxScannedBytesPerRequest", "50GB")))));
        Assert.Equal("Configuration key Athena:Arguments:MinAsOf (\"yesterday\") is not a valid DateTimeOffset.", Assert.Single(Check(Memory(("Athena:Arguments:MinAsOf", "yesterday")))));
    }

    [Fact]
    public void A_value_inside_a_layer_a_dictionary_or_a_list_is_checked_like_any_other()
    {
        var findings = Check(Memory(
            ("Athena:Fields:Query.orders:TotalTimeout", "ten"),
            ("Athena:Entities:Order:MaxLimit", "1.5"),
            ("Athena:Operations:abc:Query:CacheDuration", "5 min"),
            ("Athena:Operations:abc:MaxQueriesPerRequest", "many"),
            ("Athena:PriorityClasses:REPORT:Rank", "high"),
            ("Athena:PartitionScanEstimates:day", "big"),
            ("Athena:Fields:Query.orders:PartitionScanEstimates:day", "big")));

        Assert.Equal(7, findings.Count);
        Assert.Contains("Athena:Fields:Query.orders:TotalTimeout (\"ten\") is not a valid TimeSpan", string.Join('\n', findings));
        Assert.Contains("Athena:Operations:abc:Query:CacheDuration (\"5 min\") is not a valid TimeSpan", string.Join('\n', findings));
        Assert.Contains("Athena:PriorityClasses:REPORT:Rank (\"high\") is not a valid Int32", string.Join('\n', findings));
        Assert.Contains("Athena:Fields:Query.orders:PartitionScanEstimates:day (\"big\") is not a valid Int64", string.Join('\n', findings));
    }

    [Fact]
    public void An_empty_value_for_a_property_that_has_to_have_one_is_named_and_for_one_that_may_be_unset_it_is_not()
    {
        // The binder throws for the first and drops the entry of a dictionary or a layer for the others; it ignores the last two.
        Assert.Equal(
            "Configuration key Athena:MaxLimit is empty, but it is a value of type Int32 that has to be set: write a value or remove the key.",
            Assert.Single(Check(Memory(("Athena:MaxLimit", "")))));
        Assert.Equal(
            "Configuration key Athena:RetryDelay is empty, but it is a value of type TimeSpan that has to be set: write a value or remove the key.",
            Assert.Single(Check(Json("""{ "Athena": { "RetryDelay": null } }"""))));
        Assert.Single(Check(Memory(("Athena:TakeOverLimit", ""))));
        Assert.Single(Check(Memory(("Athena:PrincipalConcurrency:a", ""))));

        Assert.Empty(Check(Json("""
            { "Athena": { "MaxQueuedQueries": null, "QueueTimeout": "", "CacheDuration": "", "Database": "", "CursorSigningKey": "",
                          "Fields": { "Query.orders": { "MaxLimit": "", "CacheDuration": null } } } }
            """)));
    }

    // ---- a value the binder reads differently from what its author means

    [Theory]
    [InlineData("30", "30")]
    [InlineData("1", "1")]
    [InlineData("-1", "1")]
    [InlineData(" 30 ", "30")]
    [InlineData("24:00:00", "24")]
    [InlineData("99:00:00", "99")]
    [InlineData("100:00:00", "100")]
    [InlineData("100000:00:00", "100000")]
    public void A_time_that_the_binder_reads_as_days_is_named(string text, string days)
    {
        var finding = Assert.Single(Check(Memory(("Athena:RetryDelay", text))));

        Assert.StartsWith($"Configuration key Athena:RetryDelay (\"{text}\") reads as ", finding);
        Assert.Contains($" days: write hours, minutes and seconds as \"hh:mm:ss\" (\"00:00:30\"), and days with a dot, \"d.hh:mm:ss\" (\"", finding);
        Assert.Contains($"reads as {(text.Trim().StartsWith('-') ? "-" : string.Empty)}{days} days", finding);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("00:00:30")]
    [InlineData("0:30")]
    [InlineData("23:59:59")]
    [InlineData("10:00:00")]
    [InlineData("9:00:00")]
    [InlineData("00:00:00")]
    [InlineData("1.00:00:00")]
    [InlineData("30.00:00:00")]
    [InlineData("00:00:00.050")]
    [InlineData("-00:00:00.001")]
    [InlineData("00:00:30.5")]
    public void A_time_that_says_what_it_means_is_not_named(string text)
    {
        Assert.Empty(Check(Memory(("Athena:RetryDelay", text), ("Athena:Fields:Query.orders:TotalTimeout", text))));
    }

    [Fact]
    public void A_time_that_the_binder_reads_as_days_is_named_in_a_layer_and_for_a_time_that_may_be_unset()
    {
        var findings = Check(Memory(("Athena:Fields:Query.orders:TotalTimeout", "30"), ("Athena:QueueTimeout", "5"), ("Athena:CacheDuration", "60")));

        Assert.Equal(3, findings.Count);
        Assert.Contains("Athena:Fields:Query.orders:TotalTimeout (\"30\") reads as 30 days", string.Join('\n', findings));
        Assert.Contains("Athena:QueueTimeout (\"5\") reads as 5 days", string.Join('\n', findings));
        Assert.Contains("Athena:CacheDuration (\"60\") reads as 60 days", string.Join('\n', findings));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("99")]
    [InlineData("-1")]
    public void A_name_that_is_no_name_of_an_enum_is_named_with_the_names(string text)
    {
        Assert.Equal(
            $"Configuration key Athena:TakeOverLimit (\"{text}\") is not a name of AthenaLimitHandling: use Clamp, Refuse.",
            Assert.Single(Check(Memory(("Athena:TakeOverLimit", text)))));
    }

    [Fact]
    public void A_list_of_names_for_an_enum_that_takes_one_is_named_and_for_a_set_of_flags_it_is_the_way()
    {
        Assert.Equal(
            "Configuration key Athena:TakeOverLimit (\"Refuse,Clamp\") is a list, but AthenaLimitHandling takes one name: use one of Clamp, Refuse.",
            Assert.Single(Check(Memory(("Athena:TakeOverLimit", "Refuse,Clamp")))));

        Assert.Empty(Check(Memory(("Athena:Attribution", "Application, User"), ("Athena:Fields:Query.orders:Attribution", "application,operation,field"))));
        Assert.Empty(Check(Memory(("Athena:Attribution", "None"))));

        // The binder takes a number for a set of flags too, even one that is none of the combinations.
        var finding = Assert.Single(Check(Memory(("Athena:Attribution", "64"))));

        Assert.StartsWith("Configuration key Athena:Attribution (\"64\") is not a name of AthenaAttribution: use None, Application,", finding);
        Assert.EndsWith("(several of them separated by a comma).", finding);
        Assert.Single(Check(Memory(("Athena:Attribution", "3"))));
        Assert.Equal(
            "Configuration key Athena:Attribution (\"Application, Nobody\") is not a valid AthenaAttribution.",
            Assert.Single(Check(Memory(("Athena:Attribution", "Application, Nobody")))));

        Assert.Equal(
            "Configuration key Athena:TakeOverLimit (\"Nobody\") is not a valid AthenaLimitHandling.",
            Assert.Single(Check(Memory(("Athena:TakeOverLimit", "Nobody")))));
    }

    [Fact]
    public void A_name_of_an_enum_is_right_in_any_case_and_with_spaces()
    {
        Assert.Empty(Check(Memory(("Athena:TakeOverLimit", "refuse"), ("Athena:SkipOverLimit", "REFUSE"), ("Athena:AuditDetail", " Redacted "))));
    }

    [Fact]
    public void A_moment_without_an_offset_is_named_because_it_is_read_in_the_zone_of_the_machine()
    {
        Assert.Equal(
            "Configuration key Athena:Arguments:MinAsOf (\"2024-01-01\") has no offset, so it is read in the time zone of the machine: write it with Z or an offset, \"2024-01-01T00:00:00Z\".",
            Assert.Single(Check(Memory(("Athena:Arguments:MinAsOf", "2024-01-01")))));

        Assert.Single(Check(Memory(("Athena:Arguments:MinAsOf", "2024-01-01T10:30:00"))));
        Assert.Single(Check(Memory(("Athena:Fields:Query.orders:Arguments:MinAsOf", "2024-01-01T10:30:00"))));

        Assert.Empty(Check(Memory(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00Z"))));
        Assert.Empty(Check(Memory(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00+02:00"))));
        Assert.Empty(Check(Memory(("Athena:Arguments:MinAsOf", "2024-01-01T00:00:00-05:30"))));
    }

    // ---- secrets

    [Fact]
    public void The_value_of_a_key_is_never_in_a_finding()
    {
        var configuration = Memory(
            ("Athena:CursorSigningKey", "secret*value*one"),
            ("Athena:PreviousCursorSigningKeys:0", "secret*value*two"),
            ("Athena:CursorSigninKey", "c2VjcmV0dmFsdWV0aHJlZQ=="),
            ("Athena:ResultKmsKy", "secretvaluefour"));

        var findings = Check(configuration);
        var text = string.Join('\n', findings);

        Assert.Equal(4, findings.Count);
        Assert.Contains("Athena:CursorSigningKey is not valid base64 (the value is not shown).", text);
        Assert.Contains("Athena:PreviousCursorSigningKeys:0 is not valid base64 (the value is not shown).", text);
        Assert.Contains("Athena:CursorSigninKey is not a property of AthenaOptions; did you mean CursorSigningKey?", text);
        Assert.DoesNotContain("secret*value", text);
        Assert.DoesNotContain("c2VjcmV0", text);
        Assert.DoesNotContain("secretvalue", text);
    }

    // ---- what is done with the findings

    [Fact]
    public void The_findings_come_together_in_one_exception_before_the_values_are_validated()
    {
        var configuration = Memory(
            ("Athena:MaxRetrys", "3"),
            ("Athena:Fields:Query.orders:MaxLimt", "50"),
            ("Athena:RetryDelay", "30"),
            ("Athena:MaxConcurrentQueries", "0"));

        var exception = Assert.Throws<OptionsValidationException>(() => Read(configuration.GetSection("Athena")));

        Assert.Equal(typeof(AthenaOptions), exception.OptionsType);
        Assert.Equal(string.Empty, exception.OptionsName);
        Assert.Equal(3, exception.Failures.Count());
        Assert.All(exception.Failures, failure => Assert.StartsWith("Configuration key Athena:", failure));
        Assert.DoesNotContain("MaxConcurrentQueries", exception.Message);

        // Without the findings the values are validated.
        var failures = Failures(() => Read(Memory(("Athena:MaxConcurrentQueries", "0")).GetSection("Athena")));

        Assert.Contains("MaxConcurrentQueries (0) has to be positive", Assert.Single(failures));
    }

    [Fact]
    public void The_mode_warn_writes_each_finding_once_to_the_log_and_binds_the_rest()
    {
        var capture = new LogCapture();
        var configuration = Memory(("Athena:MaxRetrys", "3"), ("Athena:MaxRetries", "7"), ("Athena:RetryDelay", "30"));
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(configuration.GetSection("Athena"), checkMode: AthenaConfigurationCheckMode.Warn);

        using var provider = services.BuildServiceProvider();

        // The options are created for IOptions and for the monitor of the start: the findings are written once.
        Assert.Equal(7, provider.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxRetries);
        Assert.Equal(7, provider.GetRequiredService<IOptionsMonitor<AthenaOptions>>().CurrentValue.MaxRetries);
        Assert.Equal(TimeSpan.FromDays(30), provider.GetRequiredService<IOptions<AthenaOptions>>().Value.RetryDelay);

        Assert.Equal(2, capture.Warnings.Count);
        Assert.Contains("Configuration key Athena:MaxRetrys is not a property of AthenaOptions; did you mean MaxRetries?", capture.Warnings);
        Assert.Contains(capture.Warnings, warning => warning.StartsWith("Configuration key Athena:RetryDelay (\"30\") reads as 30 days"));
        Assert.Equal(["HotChocolate.Data.Athena.Configuration"], capture.Categories);
    }

    [Fact]
    public void The_mode_warn_writes_again_when_the_findings_are_other_ones()
    {
        var capture = new LogCapture();
        var configuration = Memory(("Athena:MaxRetrys", "3"));
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(configuration.GetSection("Athena"), checkMode: AthenaConfigurationCheckMode.Warn);

        using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<IOptions<AthenaOptions>>().Value;
        Assert.Single(capture.Warnings);

        configuration["Athena:MaxLimt"] = "5";

        _ = provider.GetRequiredService<IOptionsMonitor<AthenaOptions>>().CurrentValue;

        // The same findings are written once, other findings again, all of them.
        Assert.Equal(3, capture.Warnings.Count);
        Assert.Contains("Athena:MaxLimt", string.Join('\n', capture.Warnings.Skip(1)));
    }

    [Fact]
    public void The_mode_warn_does_not_stop_the_start_even_with_a_value_the_binder_cannot_read_inside_a_dictionary()
    {
        var options = Read(
            Memory(("Athena:PrincipalConcurrency:a", "1"), ("Athena:PrincipalConcurrency:b", "many")).GetSection("Athena"),
            mode: AthenaConfigurationCheckMode.Warn);

        Assert.Equal(["a"], options.PrincipalConcurrency.Keys);
    }

    [Fact]
    public void The_mode_ignore_binds_as_the_framework_does_and_says_nothing()
    {
        var capture = new LogCapture();
        var configuration = Memory(("Athena:MaxRetrys", "3"), ("Athena:MaxRetries", "7"), ("Athena:RetryDelay", "30"));
        var options = Read(services => services
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(configuration.GetSection("Athena"), checkMode: AthenaConfigurationCheckMode.Ignore));

        Assert.Equal(7, options.MaxRetries);
        Assert.Equal(TimeSpan.FromDays(30), options.RetryDelay);
        Assert.Empty(capture.Warnings);

        // The exception of the binder for a plain property stays.
        var broken = Assert.Throws<InvalidOperationException>(
            () => Read(Memory(("Athena:MaxLimit", "abc")).GetSection("Athena"), mode: AthenaConfigurationCheckMode.Ignore));

        Assert.Contains("'Athena:MaxLimit'", broken.Message);
    }

    [Fact]
    public void The_mode_fail_is_the_default_and_the_options_are_not_created_with_a_finding()
    {
        var services = new ServiceCollection().AddAthenaGateway(Memory(("Athena:MaxRetrys", "3")).GetSection("Athena"));

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AthenaOptions>>().Value);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptionsMonitor<AthenaOptions>>().CurrentValue);
    }

    [Fact]
    public void A_null_that_is_no_value_is_not_a_finding_and_a_section_with_only_a_value_is_one_and_not_a_missing_section()
    {
        Assert.Empty(Check(Memory(("Athena:MaxLimit", null), ("Athena:RetryDelay", null), ("Athena:Fields:Query.orders", null))));

        var capture = new LogCapture();
        var options = Read(services => services
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(Memory(("Athena", "x")).GetSection("Athena"), checkMode: AthenaConfigurationCheckMode.Warn));

        Assert.Equal(3, options.MaxRetries);
        Assert.Equal(
            "Configuration key Athena has a value, but AthenaOptions is made of properties: write them as sub-keys (Athena:<property>).",
            Assert.Single(capture.Warnings));
    }

    [Fact]
    public void A_section_with_no_findings_is_the_same_in_every_mode()
    {
        var configuration = Memory(("Athena:MaxRetries", "4"), ("Athena:Fields:Query.orders:MaxLimit", "30"));

        foreach (var mode in Enum.GetValues<AthenaConfigurationCheckMode>())
        {
            var options = Read(configuration.GetSection("Athena"), mode: mode);

            Assert.Equal(4, options.MaxRetries);
            Assert.Equal(30, options.Fields["Query.orders"].MaxLimit);
        }
    }
}
