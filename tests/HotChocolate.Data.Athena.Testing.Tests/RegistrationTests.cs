using HotChocolate.Data.Athena.Testing;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// Putting the fake in the place of the real runner: the way of the registration and the place under or above the cache.
public class RegistrationTests
{
    [Fact]
    public async Task The_fake_is_the_runner_the_gateway_uses()
    {
        var fake = new FakeAthenaRunner();
        var services = new ServiceCollection().AddAthenaGateway().AddFakeAthena(fake);
        await using var provider = services.BuildServiceProvider();

        Assert.Same(fake, provider.GetRequiredService<IAthenaQueryRunner>());
    }

    [Fact]
    public async Task The_fake_may_be_added_before_the_gateway()
    {
        var fake = new FakeAthenaRunner();
        var services = new ServiceCollection().AddFakeAthena(fake).AddAthenaGateway();
        await using var provider = services.BuildServiceProvider();

        Assert.Same(fake, provider.GetRequiredService<IAthenaQueryRunner>());
    }

    [Fact]
    public async Task The_fake_may_be_added_to_the_builder_of_the_schema()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        var executor = await new ServiceCollection()
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddFakeAthena(fake)
            .BuildRequestExecutorAsync();

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Contains("a-1", json);
        Assert.Single(fake.Statements);
    }

    [Fact]
    public async Task The_fake_can_be_made_by_the_registration_and_taken_from_the_container()
    {
        var services = new ServiceCollection()
            .AddAthenaGateway()
            .AddFakeAthena(fake => fake.Returns(AthenaResults.Of(["id"], ["a-1"])));
        await using var provider = services.BuildServiceProvider();

        var fake = provider.GetRequiredService<FakeAthenaRunner>();

        Assert.Same(fake, provider.GetRequiredService<IAthenaQueryRunner>());
        Assert.Single((await provider.GetRequiredService<IAthenaQueryRunner>().ExecuteAsync("SELECT 1")).Rows);
        Assert.Single(fake.Statements);
    }

    [Fact]
    public async Task The_fake_made_by_the_registration_serves_the_resolvers_of_the_schema()
    {
        var executor = await new ServiceCollection()
            .AddAthenaGateway()
            .AddFakeAthena(fake => fake.Returns(AthenaResults.Of(["id"], ["a-9"])))
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .BuildRequestExecutorAsync();

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Contains("a-9", json);
    }

    [Fact]
    public async Task The_fake_of_the_builder_can_be_made_by_the_registration_too()
    {
        var executor = await new ServiceCollection()
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting()
            .AddFakeAthena(fake => fake.Returns(AthenaResults.Of(["id"], ["a-3"])))
            .BuildRequestExecutorAsync();

        var json = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Contains("a-3", json);
    }

    [Fact]
    public void The_registration_checks_its_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddFakeAthena((FakeAthenaRunner)null!));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddFakeAthena(new FakeAthenaRunner()));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddFakeAthena(new FakeAthenaRunner(), (FakeAthenaPlacement)99));
    }

    [Fact]
    public async Task In_the_place_of_the_runner_the_fake_sees_every_statement_whatever_the_cache_is()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        var executor = await Zoo.BuildAsync(fake, o => o.CacheDuration = TimeSpan.FromMinutes(5));

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(2, fake.Statements.Count);
    }

    [Fact]
    public async Task Under_the_cache_the_fake_sees_what_would_have_gone_to_athena()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        var executor = await Zoo.BuildAsync(fake, o => o.CacheDuration = TimeSpan.FromMinutes(5), FakeAthenaPlacement.BelowCache);

        var first = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        var second = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        await Zoo.ExecuteAsync(executor, "{ keepers { id } }");

        Assert.Contains("a-1", first);
        Assert.Contains("a-1", second);
        Assert.Equal(
            [
                """SELECT "id" FROM "zoo_db"."animals" LIMIT 100""",
                """SELECT "id" FROM "zoo_db"."keepers" LIMIT 100"""
            ],
            fake.Statements.Sql);
    }

    [Fact]
    public async Task Under_the_cache_equal_statements_that_arrive_together_run_once()
    {
        var gate = new TaskCompletionSource();
        var fake = new FakeAthenaRunner();
        fake.WhenAny().Returns(async (_, _) =>
        {
            await gate.Task;

            return AthenaResults.Of(["id"], ["a-1"]);
        });
        var executor = await Zoo.BuildAsync(fake, placement: FakeAthenaPlacement.BelowCache);

        var first = Zoo.ExecuteAsync(executor, "{ animals { id } }");
        var second = Zoo.ExecuteAsync(executor, "{ animals { id } }");

        while (fake.Statements.Count == 0)
        {
            await Task.Delay(5);
        }

        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Single(fake.Statements);
        Assert.Contains("a-1", await first);
        Assert.Contains("a-1", await second);
    }

    [Fact]
    public async Task Under_the_cache_the_results_can_be_dropped_before_their_term()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        var executor = await Zoo.BuildAsync(fake, o => o.CacheDuration = TimeSpan.FromMinutes(5), FakeAthenaPlacement.BelowCache);
        var invalidator = executor.Schema.Services.GetRequiredService<IRootServiceProviderAccessor>().ServiceProvider.GetRequiredService<IAthenaCacheInvalidator>();

        await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        await invalidator.ClearAsync();
        await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(2, fake.Statements.Count);
    }

    [Fact]
    public async Task A_failure_under_the_cache_is_not_kept()
    {
        var fake = new FakeAthenaRunner().Returns(AthenaResults.Of(["id"], ["a-1"]));
        fake.WhenAny().Throws(AthenaFailures.Throttled(), times: 1);
        var executor = await Zoo.BuildAsync(fake, o => o.CacheDuration = TimeSpan.FromMinutes(5), FakeAthenaPlacement.BelowCache);

        var first = await Zoo.ExecuteAsync(executor, "{ animals { id } }");
        var second = await Zoo.ExecuteAsync(executor, "{ animals { id } }");

        Assert.Equal(AthenaErrorCodes.Throttled, Zoo.ErrorCode(first));
        Assert.Null(Zoo.ErrorCode(second));
        Assert.Equal(2, fake.Statements.Count);
    }
}
