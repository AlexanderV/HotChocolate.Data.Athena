using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static HotChocolate.Data.Athena.Tests.ConfigurationTestSupport;

namespace HotChocolate.Data.Athena.Tests;

// DX-06: AddAthenaGateway(configuration.GetSection("Athena")): what it registers, in which order, and what it leaves to the code.
public class ConfigurationBindingTests
{
    // ---- the section is bound

    [Fact]
    public void The_section_is_bound_to_the_options()
    {
        var configuration = Json("""
            { "Athena": { "Database": "zoo_db", "MaxRetries": 5, "RetryDelay": "00:00:02", "TakeOverLimit": "Refuse",
                          "Fields": { "Query.orders": { "MaxLimit": 50 } } } }
            """);

        var options = Read(configuration.GetSection("Athena"));

        Assert.Equal("zoo_db", options.Database);
        Assert.Equal(5, options.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(2), options.RetryDelay);
        Assert.Equal(AthenaLimitHandling.Refuse, options.TakeOverLimit);
        Assert.Equal(50, options.Fields["Query.orders"].MaxLimit);
        Assert.Equal(1000, options.MaxLimit);
    }

    [Fact]
    public void The_options_of_the_section_are_those_the_gateway_reads()
    {
        using var provider = new ServiceCollection()
            .AddAthenaGateway(Memory(("Athena:MaxConcurrentQueries", "3")).GetSection("Athena"))
            .BuildServiceProvider();

        // Everything of the gateway takes its options from IOptions<AthenaOptions>, or from the monitor of the same registration.
        Assert.Equal(3, provider.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxConcurrentQueries);
        Assert.Equal(3, provider.GetRequiredService<IOptionsMonitor<AthenaOptions>>().CurrentValue.MaxConcurrentQueries);
    }

    [Fact]
    public async Task The_section_reaches_the_queries_of_the_gateway()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id"], [["i-1"]]) };
        var configuration = Json("""
            { "Athena": { "DefaultLimit": 7, "MaxLimit": 9, "Fields": { "Query.crates": { "DefaultLimit": 3 } } } }
            """);
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway(configuration.GetSection("Athena"))
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        await executor.ExecuteAsync("{ items { id } }");
        Assert.Equal("""SELECT "id" FROM "items" LIMIT 7""", runner.Sql);

        await executor.ExecuteAsync("{ items(take: 100) { id } }");
        Assert.Equal("""SELECT "id" FROM "items" LIMIT 9""", runner.Sql);

        await executor.ExecuteAsync("{ crates { id } }");
        Assert.Equal("""SELECT "id" FROM "crates" LIMIT 3""", runner.Sql);
    }

    // ---- the order of the registrations

    [Fact]
    public void Code_after_the_section_has_the_last_word()
    {
        var configuration = Memory(("Athena:MaxRetries", "5"), ("Athena:DefaultLimit", "10"));

        var options = Read(configuration.GetSection("Athena"), o => o.MaxRetries = 9);

        Assert.Equal(9, options.MaxRetries);
        Assert.Equal(10, options.DefaultLimit);
    }

    [Fact]
    public void A_registration_before_the_call_comes_before_the_section_and_one_after_it_comes_after()
    {
        var configuration = Memory(("Athena:MaxRetries", "5"), ("Athena:DefaultLimit", "10"), ("Athena:MaxLimit", "50"));

        var options = Read(services => services
            .Configure<AthenaOptions>(o => { o.MaxRetries = 1; o.DefaultLimit = 20; o.RetryDelay = TimeSpan.FromSeconds(7); })
            .AddAthenaGateway(configuration.GetSection("Athena"), o => o.MaxLimit = 60)
            .Configure<AthenaOptions>(o => o.DefaultLimit = 30));

        Assert.Equal(5, options.MaxRetries);
        Assert.Equal(30, options.DefaultLimit);
        Assert.Equal(60, options.MaxLimit);
        Assert.Equal(TimeSpan.FromSeconds(7), options.RetryDelay);
    }

    [Fact]
    public void A_layer_of_the_section_is_merged_with_a_layer_made_in_code_in_either_order()
    {
        var entity = typeof(ConfigurationBindingTests).FullName!;
        var configuration = Memory(
            ("Athena:Fields:Query.orders:MaxLimit", "50"),
            ("Athena:Entities:Order:CacheDuration", "00:01:00"),
            ($"Athena:Entities:{entity}:CacheDuration", "00:02:00"));

        var options = Read(services => services
            .ConfigureAthenaField("Query.orders", s => s.DefaultLimit = 5)
            .AddAthenaGateway(configuration.GetSection("Athena"), o => o.Entities["Order"].MaxRetries = 2)
            .ConfigureAthenaEntity<ConfigurationBindingTests>(s => s.MaxRetries = 3));

        // The layer of the code comes first and the section adds to it.
        Assert.Equal(5, options.Fields["Query.orders"].DefaultLimit);
        Assert.Equal(50, options.Fields["Query.orders"].MaxLimit);

        // The section comes first and the code adds to it: the layer of the section is not lost.
        Assert.Equal(TimeSpan.FromMinutes(2), options.Entities[entity].CacheDuration);
        Assert.Equal(3, options.Entities[entity].MaxRetries);

        // The code of the same call comes after the section.
        Assert.Equal(TimeSpan.FromMinutes(1), options.Entities["Order"].CacheDuration);
        Assert.Equal(2, options.Entities["Order"].MaxRetries);

        // A layer that the code puts in place after the section is the whole layer: nothing of the section is in it.
        var replaced = Read(services => services.AddAthenaGateway(configuration.GetSection("Athena"),
            o => o.Fields["Query.orders"] = new AthenaSettings { DefaultLimit = 5 }));

        Assert.Equal(5, replaced.Fields["Query.orders"].DefaultLimit);
        Assert.Null(replaced.Fields["Query.orders"].MaxLimit);
    }

    [Fact]
    public void A_section_bound_twice_repeats_the_items_of_a_list()
    {
        var configuration = Memory(("Athena:CursorSigningKey", "AQID"), ("Athena:PreviousCursorSigningKeys:0", "BAUG"));

        var options = Read(services => services
            .Configure<AthenaOptions>(configuration.GetSection("Athena"))
            .AddAthenaGateway(configuration.GetSection("Athena")));

        Assert.Equal(2, options.PreviousCursorSigningKeys.Count);
    }

    // ---- what the section cannot do and the code can

    [Fact]
    public void An_empty_value_or_a_null_in_the_section_leaves_a_default_limit_in_place_and_code_lifts_it()
    {
        var configuration = Json("""
            { "Athena": { "MaxQueuedQueries": null, "QueueTimeout": "", "MaxQueriesPerRequest": "", "MaxScannedBytesPerRequest": null,
                          "MaxResultBytes": "", "CacheMaxBytes": null, "MaxOffset": "", "StoredResultLifetime": "",
                          "DistributedCache": { "MaxBytes": null } } }
            """);

        var kept = Read(configuration.GetSection("Athena"));

        Assert.Equal(100, kept.MaxQueuedQueries);
        Assert.Equal(TimeSpan.FromSeconds(30), kept.QueueTimeout);
        Assert.Equal(20, kept.MaxQueriesPerRequest);
        Assert.Equal(10L * 1024 * 1024 * 1024, kept.MaxScannedBytesPerRequest);
        Assert.Equal(100L * 1024 * 1024, kept.MaxResultBytes);
        Assert.Equal(256L * 1024 * 1024, kept.CacheMaxBytes);
        Assert.Equal(10_000, kept.MaxOffset);
        Assert.Equal(TimeSpan.FromMinutes(15), kept.StoredResultLifetime);
        Assert.Equal(4L * 1024 * 1024, kept.DistributedCache.MaxBytes);

        var lifted = Read(configuration.GetSection("Athena"), o =>
        {
            o.MaxQueuedQueries = null;
            o.QueueTimeout = null;
            o.MaxScannedBytesPerRequest = null;
        });

        Assert.Null(lifted.MaxQueuedQueries);
        Assert.Null(lifted.QueueTimeout);
        Assert.Null(lifted.MaxScannedBytesPerRequest);
    }

    [Fact]
    public void A_list_of_the_section_adds_to_the_defaults_and_the_code_after_it_removes_from_them()
    {
        var configuration = Memory(("Athena:NondeterministicFunctions:0", "my_random_udf"));

        var added = Read(configuration.GetSection("Athena"));

        Assert.Contains("my_random_udf", added.NondeterministicFunctions);
        Assert.Contains("shuffle", added.NondeterministicFunctions);

        var removed = Read(configuration.GetSection("Athena"), o => o.NondeterministicFunctions.Remove("shuffle"));

        Assert.DoesNotContain("shuffle", removed.NondeterministicFunctions);
        Assert.Contains("my_random_udf", removed.NondeterministicFunctions);
    }

    [Fact]
    public void An_object_that_is_null_by_default_exists_only_when_the_section_names_a_key_in_it()
    {
        Assert.Null(Read(Memory(("Athena:MaxLimit", "500")).GetSection("Athena")).CircuitBreaker);
        Assert.Null(Read(Json("""{ "Athena": { "CircuitBreaker": {} } }""").GetSection("Athena")).CircuitBreaker);

        var breaker = Read(Memory(("Athena:CircuitBreaker:FailureThreshold", "7")).GetSection("Athena")).CircuitBreaker;

        Assert.Equal(7, breaker?.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(30), breaker?.BreakDuration);
    }

    // ---- the validation of DX-01 still runs, on what the section set

    [Fact]
    public void The_validator_of_the_options_checks_the_values_of_the_section()
    {
        var configuration = Memory(("Athena:MaxConcurrentQueries", "0"), ("Athena:OutputLocation", "athena-results/out"));

        var failures = Failures(() => Read(configuration.GetSection("Athena")));

        Assert.Equal(2, failures.Length);
        Assert.Contains("AthenaOptions.MaxConcurrentQueries (0) has to be positive", string.Join(';', failures));
    }

    [Fact]
    public void The_validator_checks_what_the_code_after_the_section_made_of_it()
    {
        var configuration = Memory(("Athena:DefaultLimit", "500"));

        Assert.Equal(500, Read(configuration.GetSection("Athena")).DefaultLimit);

        var failures = Failures(() => Read(configuration.GetSection("Athena"), o => o.MaxLimit = 100));

        Assert.Contains("DefaultLimit (500) is bigger than MaxLimit (100)", Assert.Single(failures));
    }

    [Fact]
    public async Task A_host_does_not_start_with_a_section_the_check_refuses()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddAthenaGateway(Memory(("Athena:MaxRetrys", "3")).GetSection("Athena")))
            .Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Configuration key Athena:MaxRetrys is not a property of AthenaOptions; did you mean MaxRetries?", exception.Message);
    }

    [Fact]
    public async Task A_host_does_not_start_with_a_value_of_the_section_the_validator_refuses()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddAthenaGateway(Memory(("Athena:MaxConcurrentQueries", "0")).GetSection("Athena")))
            .Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("AthenaOptions.MaxConcurrentQueries (0) has to be positive", exception.Message);
    }

    // ---- providers

    [Fact]
    public void Environment_variables_override_the_file_and_name_a_key_with_a_dot()
    {
        var prefix = "ATHENA_DX06_" + Guid.NewGuid().ToString("N") + "_";
        var variables = new Dictionary<string, string>
        {
            [prefix + "Athena__MaxRetries"] = "7",
            [prefix + "Athena__Fields__Query.orders__MaxLimit"] = "60",
            [prefix + "Athena__PreviousCursorSigningKeys__0"] = Convert.ToBase64String([4, 5, 6])
        };

        try
        {
            foreach (var (name, value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            var configuration = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream("""{ "Athena": { "MaxRetries": 5, "CursorSigningKey": "AQID", "Fields": { "Query.orders": { "DefaultLimit": 10, "MaxLimit": 20 } } } }"""u8.ToArray()))
                .AddEnvironmentVariables(prefix)
                .Build();

            var options = Read(configuration.GetSection("Athena"));

            Assert.Equal(7, options.MaxRetries);
            Assert.Equal((10, 60), (options.Fields["Query.orders"].DefaultLimit, options.Fields["Query.orders"].MaxLimit));
            Assert.Equal([4, 5, 6], Assert.Single(options.PreviousCursorSigningKeys));
        }
        finally
        {
            foreach (var name in variables.Keys)
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    [Fact]
    public void A_key_that_two_providers_write_in_different_cases_is_one_key_in_the_case_of_the_last()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Athena:Entities:Order:MaxLimit"] = "5" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ATHENA:ENTITIES:ORDER:DefaultLimit"] = "3" })
            .Build();

        var options = Read(configuration.GetSection("Athena"));

        // The dictionary of the layers tells the cases apart; the lookup by "Order" does not find "ORDER".
        var (key, layer) = Assert.Single(options.Entities);

        Assert.Equal("ORDER", key);
        Assert.Equal((5, 3), (layer.MaxLimit, layer.DefaultLimit));
        Assert.False(options.Entities.ContainsKey("Order"));
    }

    // ---- a change of the file

    [Fact]
    public void A_change_of_the_configuration_after_the_first_read_is_not_seen()
    {
        var configuration = Memory(("Athena:MaxRetries", "5"));
        using var provider = new ServiceCollection().AddAthenaGateway(configuration.GetSection("Athena")).BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AthenaOptions>>();

        Assert.Equal(5, monitor.CurrentValue.MaxRetries);
        Assert.Equal(5, provider.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxRetries);

        configuration["Athena:MaxRetries"] = "9";
        configuration.Reload();

        Assert.Equal(5, monitor.CurrentValue.MaxRetries);
        Assert.Equal(5, provider.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxRetries);

        // The call that Configure<AthenaOptions>(section) makes also registers the change token: DX-05 will decide what the gateway does with it.
        var configured = Memory(("Athena:MaxRetries", "5"));
        using var other = new ServiceCollection().Configure<AthenaOptions>(configured.GetSection("Athena")).BuildServiceProvider();
        var otherMonitor = other.GetRequiredService<IOptionsMonitor<AthenaOptions>>();

        Assert.Equal(5, otherMonitor.CurrentValue.MaxRetries);

        configured["Athena:MaxRetries"] = "9";
        configured.Reload();

        Assert.Equal(9, otherMonitor.CurrentValue.MaxRetries);
    }

    // ---- the call itself

    [Fact]
    public void The_call_refuses_no_configuration_and_a_mode_that_does_not_exist()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddAthenaGateway((IConfiguration)null!));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ServiceCollection().AddAthenaGateway(Memory().GetSection("Athena"), checkMode: (AthenaConfigurationCheckMode)42));
    }

    [Fact]
    public void The_gateway_is_registered_once_however_many_times_it_is_called()
    {
        var services = new ServiceCollection()
            .AddAthenaGateway(o => o.MaxRetries = 1)
            .AddAthenaGateway(Memory(("Athena:MaxRetries", "2")).GetSection("Athena"));

        Assert.Single(services, d => d.ServiceType == typeof(IAthenaQueryRunner));
        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<AthenaOptions>));

        using var provider = services.BuildServiceProvider();

        // The later registration has the last word.
        Assert.Equal(2, provider.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxRetries);
    }

    [Fact]
    public void The_call_without_a_configuration_is_as_it_was()
    {
        var options = Read(services => services.AddAthenaGateway(o => o.MaxRetries = 8));

        Assert.Equal(8, options.MaxRetries);
        Assert.Equal(1000, options.MaxLimit);
        Assert.Equal(1000, Read(services => services.AddAthenaGateway()).MaxLimit);
    }

    [Fact]
    public void A_missing_section_leaves_the_defaults_and_says_so_in_the_log()
    {
        var capture = new LogCapture();
        var options = Read(services => services
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(Memory(("Athena:MaxRetries", "5")).GetSection("Athna")));

        Assert.Equal(3, options.MaxRetries);
        Assert.Equal(["HotChocolate.Data.Athena.Configuration"], capture.Categories);
        Assert.Contains("\"Athna\"", Assert.Single(capture.Warnings));
    }

    [Fact]
    public void A_section_that_exists_does_not_warn_and_the_mode_that_ignores_does_not_either()
    {
        var capture = new LogCapture();

        Read(services => services.AddLogging(logging => logging.AddProvider(capture)).AddAthenaGateway(Memory(("Athena:MaxRetries", "5")).GetSection("Athena")));
        Assert.Empty(capture.Warnings);

        Read(services => services
            .AddLogging(logging => logging.AddProvider(capture))
            .AddAthenaGateway(Memory().GetSection("Athna"), checkMode: AthenaConfigurationCheckMode.Ignore));
        Assert.Empty(capture.Warnings);
    }

    public class Query
    {
        [UseAthenaArguments]
        public IExecutable<Item> GetItems(IResolverContext context) => context.AthenaQuery<Item>("items");

        [UseAthenaArguments]
        public IExecutable<Item> GetCrates(IResolverContext context) => context.AthenaQuery<Item>("crates");
    }

    public class Item
    {
        public string Id { get; set; } = string.Empty;
    }
}
