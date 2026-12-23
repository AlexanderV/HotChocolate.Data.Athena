using System.Diagnostics.Metrics;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// OBS-11: liveness without a call to AWS, and a deep readiness check with SELECT 1 in every workgroup, cached for a short time
public class ReadinessCheckTests
{
    private const string ProbeComment = "/* athena-gateway probe=readiness */ SELECT 1";

    // The meter is shared by every test of the process: only what this test counts is kept.
    private static readonly AsyncLocal<List<string>?> s_current = new();

    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly Clock _clock = new();
    private readonly List<StartQueryExecutionRequest> _starts = [];
    private readonly List<object> _events = [];
    private readonly Dictionary<string, WorkGroupState> _states = new(StringComparer.Ordinal);

    private Func<string, Task<GetWorkGroupResponse>> _group;
    private Func<StartQueryExecutionRequest, Task<StartQueryExecutionResponse>> _start = _ => Task.FromResult(Started());
    private Func<GetQueryExecutionResponse> _execution = () => Status(QueryExecutionState.SUCCEEDED);
    private Func<GetQueryResultsResponse> _results = () => Answer("1");

    public ReadinessCheckTests()
    {
        _group = name => Task.FromResult(new GetWorkGroupResponse
        {
            WorkGroup = new WorkGroup { Name = name, State = _states.GetValueOrDefault(name, WorkGroupState.ENABLED) }
        });

        _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => _group(call.Arg<GetWorkGroupRequest>().WorkGroup));
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<StartQueryExecutionRequest>();

                lock (_starts)
                {
                    _starts.Add(request);
                }

                return _start(request);
            });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => _execution());
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => _results());
    }

    // ---- liveness

    [Fact]
    public async Task Liveness_is_healthy_and_never_calls_athena()
    {
        using var services = Build();

        var report = await Run(services, AthenaHealthTags.Live);

        var entry = Assert.Single(report.Entries).Value;
        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal("The gateway is running.", entry.Description);
        Assert.Empty(_athena.ReceivedCalls());
    }

    [Fact]
    public async Task Liveness_does_not_follow_an_athena_that_is_down()
    {
        _group = _ => Task.FromException<GetWorkGroupResponse>(new AmazonAthenaException("down"));
        _start = _ => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"));
        using var services = Build();

        var live = await Run(services, AthenaHealthTags.Live);
        var ready = await Run(services, AthenaHealthTags.Ready);

        Assert.Equal(HealthStatus.Healthy, live.Status);
        Assert.Equal(HealthStatus.Unhealthy, ready.Status);
    }

    [Fact]
    public async Task Liveness_stays_healthy_while_the_circuit_is_open()
    {
        using var services = Build(o => o.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 2 });
        await OpenCircuit(services);

        var live = await Run(services, AthenaHealthTags.Live);
        var ready = await Run(services, AthenaHealthTags.Ready);

        Assert.Equal(HealthStatus.Healthy, live.Status);
        Assert.Equal(HealthStatus.Unhealthy, ready.Status);
    }

    [Fact]
    public async Task A_run_of_one_tag_does_not_run_the_other_check()
    {
        using var services = Build();

        var live = await Run(services, AthenaHealthTags.Live);
        var ready = await Run(services, AthenaHealthTags.Ready);

        Assert.Equal(["athena-live"], live.Entries.Keys);
        Assert.Equal(["athena-ready"], ready.Entries.Keys);
    }

    [Fact]
    public void The_checks_are_named_and_tagged_for_the_orchestrator()
    {
        using var services = Build();

        var registrations = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        Assert.Equal("live", AthenaHealthTags.Live);
        Assert.Equal("ready", AthenaHealthTags.Ready);
        Assert.Equal(["live"], registrations.Single(r => r.Name == "athena-live").Tags);
        Assert.Equal(["ready"], registrations.Single(r => r.Name == "athena-ready").Tags);
    }

    [Fact]
    public async Task The_name_the_tags_and_the_failure_status_can_be_chosen()
    {
        _start = _ => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"));
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddAthenaGateway(Configure(null));
        services.AddHealthChecks()
            .AddAthenaLiveness("alive", tags: ["a"])
            .AddAthenaReadiness("rdy", HealthStatus.Degraded, ["b", "c"]);
        using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Entries["alive"].Status);
        Assert.Equal(HealthStatus.Degraded, report.Entries["rdy"].Status);
        Assert.Equal(["a"], report.Entries["alive"].Tags);
        Assert.Equal(["b", "c"], report.Entries["rdy"].Tags);
    }

    // ---- what a probe is

    [Fact]
    public async Task A_workgroup_that_runs_a_query_is_ready()
    {
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal("The workgroup is enabled and runs queries.", entry.Description);
        Assert.Equal("query", entry.Data["depth"]);
        Assert.Equal(1, entry.Data["workGroups"]);
        Assert.Equal(false, entry.Data["cached"]);
        Assert.Equal(_clock.GetUtcNow().ToString("o"), entry.Data["checkedAt"]);

        var start = Assert.Single(_starts);
        Assert.Equal(ProbeComment, start.QueryString);
        Assert.Equal("reports", start.WorkGroup);
        await _athena.Received(1).GetWorkGroupAsync(
            Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "reports"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void The_probe_is_the_statement_SELECT_1_and_the_guard_lets_it_pass()
    {
        Assert.Equal("SELECT 1", AthenaProbe.Sql);
        Assert.Equal("SELECT 1", PrestoSqlAntlrProcessor.ValidateAndOptimize(AthenaProbe.Sql));
        Assert.Equal("SELECT 1", AthenaProbe.GuardedSql);
    }

    [Fact]
    public async Task The_probe_does_not_ask_athena_for_an_earlier_result()
    {
        using var services = Build(o => o.ResultReuseMaxAge = TimeSpan.FromMinutes(5));

        await Ready(services);

        Assert.Null(Assert.Single(_starts).ResultReuseConfiguration);
    }

    [Fact]
    public async Task The_probe_is_not_started_again_when_it_fails_with_a_retryable_error()
    {
        _execution = () => Status(QueryExecutionState.FAILED, retryable: true);
        using var services = Build(o => o.MaxRetries = 3);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Single(_starts);
    }

    [Fact]
    public async Task The_probe_does_not_read_a_big_result()
    {
        _results = () => Answer(new string('x', 5_000));
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query failed.", entry.Description);
    }

    [Fact]
    public async Task The_probe_is_not_served_from_the_cache_of_the_gateway()
    {
        using var services = Build(
            o => o.CacheDuration = TimeSpan.FromMinutes(5),
            health: h => h.CacheDuration = TimeSpan.Zero);

        await Ready(services);
        await Ready(services);

        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task The_lighter_depth_only_reads_the_workgroups()
    {
        using var services = Build(health: h => h.Depth = AthenaReadinessDepth.WorkGroups);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal("The workgroup is enabled.", entry.Description);
        Assert.Equal("workgroups", entry.Data["depth"]);
        Assert.Empty(_starts);
        await _athena.DidNotReceive().GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- what is wrong

    [Fact]
    public async Task A_disabled_workgroup_is_degraded_and_no_query_runs_in_it()
    {
        _states["reports"] = WorkGroupState.DISABLED;
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("The workgroup is DISABLED.", entry.Description);
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task The_workgroup_is_named_only_when_the_server_asks_for_details()
    {
        _states["reports"] = WorkGroupState.DISABLED;
        using var services = Build(o => o.IncludeErrorDetails = true);

        var entry = await Ready(services);

        Assert.Equal("The workgroup `reports` is DISABLED.", entry.Description);
        Assert.Equal("DISABLED", entry.Data["workGroup:reports"]);
    }

    [Fact]
    public async Task A_workgroup_that_cannot_be_read_is_unhealthy_and_the_text_of_aws_stays_hidden()
    {
        _group = _ => Task.FromException<GetWorkGroupResponse>(
            new AmazonAthenaException("User: arn:aws:iam::123456789012:user/gateway is not authorized"));
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Athena is not reachable.", entry.Description);
        Assert.IsType<AmazonAthenaException>(entry.Exception);
        Assert.DoesNotContain(entry.Data.Values, v => v is string text && text.Contains("arn:aws"));
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task The_server_can_see_why_a_workgroup_could_not_be_read()
    {
        _group = _ => Task.FromException<GetWorkGroupResponse>(new AmazonAthenaException("not authorized"));
        using var services = Build(o => o.IncludeErrorDetails = true);

        var entry = await Ready(services);

        Assert.Equal("The workgroup `reports` could not be read: not authorized.", entry.Description);
    }

    [Fact]
    public async Task A_probe_query_that_fails_makes_the_check_unhealthy()
    {
        _execution = () => Status(QueryExecutionState.FAILED, reason: "Insufficient permissions on s3://results-bucket");
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query failed.", entry.Description);
        Assert.NotNull(entry.Exception);
    }

    [Fact]
    public async Task The_server_can_see_why_the_probe_query_failed()
    {
        _execution = () => Status(QueryExecutionState.FAILED, reason: "Insufficient permissions on s3://results-bucket");
        using var services = Build(o => o.IncludeErrorDetails = true);

        var entry = await Ready(services);

        Assert.Equal(
            "The probe query in the workgroup `reports` failed: Insufficient permissions on s3://results-bucket.",
            entry.Description);
    }

    [Fact]
    public async Task A_start_that_athena_rejects_makes_the_check_unhealthy()
    {
        _start = _ => Task.FromException<StartQueryExecutionResponse>(new AmazonAthenaException("AccessDeniedException"));
        using var services = Build(o => o.IncludeErrorDetails = true);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query in the workgroup `reports` failed: AccessDeniedException.", entry.Description);
    }

    [Fact]
    public async Task An_answer_other_than_1_is_unhealthy()
    {
        _results = () => Answer("2");
        using var services = Build(o => o.IncludeErrorDetails = true);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query in the workgroup `reports` returned `2` instead of 1.", entry.Description);
    }

    [Fact]
    public async Task No_answer_rows_are_not_an_answer()
    {
        _results = () => new GetQueryResultsResponse { ResultSet = new ResultSet { Rows = [Line("_col0")] } };
        using var services = Build();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query returned an unexpected result.", entry.Description);
    }

    [Fact]
    public async Task The_server_sees_how_the_answer_differed_from_1()
    {
        _results = () => new GetQueryResultsResponse { ResultSet = new ResultSet { Rows = [Line("_col0")] } };
        using var services = Build(o => o.IncludeErrorDetails = true);

        Assert.Equal(
            "The probe query in the workgroup `reports` returned 0 rows instead of one.",
            (await Ready(services)).Description);

        _results = () => new GetQueryResultsResponse { ResultSet = new ResultSet { Rows = [Line("_col0"), Line("1"), Line("1")] } };
        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(
            "The probe query in the workgroup `reports` returned 2 rows instead of one.",
            (await Ready(services)).Description);
    }

    [Fact]
    public async Task A_probe_query_that_runs_out_of_its_own_time_is_a_timeout_and_not_a_failure_of_the_query()
    {
        _execution = () => Status(QueryExecutionState.RUNNING);
        using var services = Build(health: h => h.ProbeTimeout = TimeSpan.FromMilliseconds(50));

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Athena did not answer within 0.05 s.", entry.Description);
        await _athena.Received(1).StopQueryExecutionAsync(Arg.Any<StopQueryExecutionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_failure_status_of_the_registration_is_the_status_of_a_failure()
    {
        _start = _ => Task.FromException<StartQueryExecutionResponse>(new AmazonAthenaException("denied"));
        using var services = Build(failureStatus: HealthStatus.Degraded);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("The probe query failed.", entry.Description);
    }

    // ---- the workgroups the gateway uses

    [Fact]
    public async Task Every_workgroup_the_gateway_uses_is_checked_once()
    {
        using var services = Build(o =>
        {
            o.WorkGroup = "default";
            o.PriorityClasses["REPORT"] = new AthenaPriorityClass { WorkGroup = "of-class" };
            o.PriorityClasses["BULK"] = new AthenaPriorityClass { WorkGroup = "default" };
            o.PriorityClasses["PLAIN"] = new AthenaPriorityClass();
            o.WorkGroupCheck.AdditionalWorkGroups.Add("in-code");
            o.Entities["Order"] = new AthenaSettings { WorkGroup = "of-entity" };
            o.Fields["Query.orders"] = new AthenaSettings { WorkGroup = "of-field" };
            o.Fields["Query.events"] = new AthenaSettings { WorkGroup = "of-entity" };
            o.Operations["abc"] = new AthenaOperationSettings { Query = new AthenaSettings { WorkGroup = "of-operation" } };
        });

        var entry = await Ready(services);

        string[] expected = ["default", "in-code", "of-class", "of-entity", "of-field", "of-operation"];
        var read = _athena.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAmazonAthena.GetWorkGroupAsync))
            .Select(c => ((GetWorkGroupRequest)c.GetArguments()[0]!).WorkGroup)
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, read);
        Assert.Equal(expected, _starts.Select(s => s.WorkGroup).Order(StringComparer.Ordinal));
        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal("All 6 workgroups are enabled and run queries.", entry.Description);
        Assert.Equal(6, entry.Data["workGroups"]);
    }

    [Fact]
    public async Task The_primary_workgroup_is_checked_when_none_is_configured()
    {
        using var services = Build(o => o.WorkGroup = null);

        await Ready(services);

        await _athena.Received(1).GetWorkGroupAsync(
            Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "primary"),
            Arg.Any<CancellationToken>());
        Assert.Equal("primary", Assert.Single(_starts).WorkGroup);
    }

    [Fact]
    public async Task The_startup_check_reads_the_same_workgroups()
    {
        var options = new AthenaOptions { WorkGroup = "default" };
        options.Entities["Order"] = new AthenaSettings { WorkGroup = "of-entity" };
        options.Fields["Query.orders"] = new AthenaSettings { WorkGroup = "of-field" };
        options.Operations["abc"] = new AthenaOperationSettings { Query = new AthenaSettings { WorkGroup = "of-operation" } };
        options.PriorityClasses["REPORT"] = new AthenaPriorityClass { WorkGroup = "of-class" };
        options.WorkGroupCheck.AdditionalWorkGroups.Add("in-code");

        await new AthenaWorkGroupChecker(_athena, Options.Create(options)).CheckAsync();

        var read = _athena.ReceivedCalls()
            .Select(c => ((GetWorkGroupRequest)c.GetArguments()[0]!).WorkGroup)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["default", "in-code", "of-class", "of-entity", "of-field", "of-operation"], read);
    }

    [Fact]
    public async Task One_workgroup_that_is_not_ready_is_counted_and_the_others_are_still_probed()
    {
        _states["b"] = WorkGroupState.DISABLED;
        using var services = Build(o =>
        {
            o.WorkGroup = "a";
            o.WorkGroupCheck.AdditionalWorkGroups.Add("b");
            o.WorkGroupCheck.AdditionalWorkGroups.Add("c");
        });

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("1 of 3 workgroups are not ready.", entry.Description);
        Assert.Equal(["a", "c"], _starts.Select(s => s.WorkGroup).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_worst_workgroup_decides_the_status()
    {
        _states["b"] = WorkGroupState.DISABLED;
        _start = request => request.WorkGroup == "c"
            ? Task.FromException<StartQueryExecutionResponse>(new AmazonAthenaException("denied"))
            : Task.FromResult(Started());
        using var services = Build(o =>
        {
            o.WorkGroup = "a";
            o.IncludeErrorDetails = true;
            o.WorkGroupCheck.AdditionalWorkGroups.Add("b");
            o.WorkGroupCheck.AdditionalWorkGroups.Add("c");
        });

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal(
            "2 of 3 workgroups are not ready. The workgroup `b` is DISABLED. The probe query in the workgroup `c` failed: denied.",
            entry.Description);
        Assert.Equal("ready", entry.Data["workGroup:a"]);
    }

    [Fact]
    public async Task The_names_of_the_workgroups_are_not_in_the_data_without_details()
    {
        _states["b"] = WorkGroupState.DISABLED;
        using var services = Build(o =>
        {
            o.WorkGroup = "a";
            o.WorkGroupCheck.AdditionalWorkGroups.Add("b");
        });

        var entry = await Ready(services);

        Assert.DoesNotContain(entry.Data.Keys, key => key.StartsWith("workGroup:", StringComparison.Ordinal));
        Assert.DoesNotContain("`", entry.Description);
    }

    // ---- the cache

    [Fact]
    public async Task A_second_probe_inside_the_window_asks_nobody()
    {
        using var services = Build();

        var first = await Ready(services);
        var second = await Ready(services);

        Assert.Equal(false, first.Data["cached"]);
        Assert.Equal(true, second.Data["cached"]);
        Assert.Equal(first.Description, second.Description);
        Assert.Equal(first.Data["checkedAt"], second.Data["checkedAt"]);
        await _athena.Received(1).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
        Assert.Single(_starts);
    }

    [Fact]
    public async Task The_window_ends_exactly_at_the_cache_duration()
    {
        using var services = Build();
        await Ready(services);

        _clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        var inside = await Ready(services);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        var outside = await Ready(services);

        Assert.Equal(true, inside.Data["cached"]);
        Assert.Equal(false, outside.Data["cached"]);
        Assert.Equal(2, _starts.Count);
    }

    [Fact]
    public async Task A_failure_is_kept_for_the_shorter_failure_window_and_recovery_is_seen_after_it()
    {
        _start = _ => Task.FromException<StartQueryExecutionResponse>(new AmazonAthenaException("denied"));
        using var services = Build();

        Assert.Equal(HealthStatus.Unhealthy, (await Ready(services)).Status);

        _clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromMilliseconds(1));
        Assert.Equal(HealthStatus.Unhealthy, (await Ready(services)).Status);
        Assert.Single(_starts);

        _start = _ => Task.FromResult(Started());
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(HealthStatus.Healthy, (await Ready(services)).Status);
        Assert.Equal(2, _starts.Count);

        // The good answer is kept for the long window.
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(true, (await Ready(services)).Data["cached"]);
    }

    [Fact]
    public async Task A_degraded_answer_is_kept_for_the_failure_window_too()
    {
        _states["reports"] = WorkGroupState.DISABLED;
        using var services = Build();

        Assert.Equal(HealthStatus.Degraded, (await Ready(services)).Status);
        _states["reports"] = WorkGroupState.ENABLED;

        Assert.Equal(HealthStatus.Degraded, (await Ready(services)).Status);

        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(HealthStatus.Healthy, (await Ready(services)).Status);
    }

    [Fact]
    public async Task The_windows_can_be_set_and_zero_means_no_cache()
    {
        using var services = Build(health: h =>
        {
            h.CacheDuration = TimeSpan.Zero;
            h.FailureCacheDuration = TimeSpan.FromMinutes(1);
        });

        await Ready(services);
        await Ready(services);

        Assert.Equal(2, _starts.Count);

        _start = _ => Task.FromException<StartQueryExecutionResponse>(new AmazonAthenaException("denied"));
        await Ready(services);
        await Ready(services);
        _clock.Advance(TimeSpan.FromSeconds(59));
        await Ready(services);

        Assert.Equal(3, _starts.Count);
    }

    [Fact]
    public async Task A_burst_of_probes_shares_one_check()
    {
        var gate = new TaskCompletionSource<GetWorkGroupResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _group = _ => gate.Task;
        using var services = Build();
        var readiness = services.GetRequiredService<AthenaReadiness>();

        // Every call reads the clock once when it comes in; the check itself reads it when it ends.
        var calls = Enumerable.Range(0, 5).Select(_ => readiness.CheckAsync(CancellationToken.None)).ToArray();
        await Until(() => _clock.Reads >= 5);

        gate.SetResult(new GetWorkGroupResponse { WorkGroup = new WorkGroup { State = WorkGroupState.ENABLED } });
        var reports = await Task.WhenAll(calls);

        Assert.All(reports, r => Assert.Equal(AthenaReadinessKind.Healthy, r.Kind));
        Assert.All(reports, r => Assert.False(r.Cached));
        await _athena.Received(1).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
        Assert.Single(_starts);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_stop_the_check_for_the_others()
    {
        var gate = new TaskCompletionSource<GetWorkGroupResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _group = _ => gate.Task;
        using var services = Build();
        var readiness = services.GetRequiredService<AthenaReadiness>();
        using var cancel = new CancellationTokenSource();

        var impatient = readiness.CheckAsync(cancel.Token);
        var patient = readiness.CheckAsync(CancellationToken.None);
        await Until(() => _clock.Reads >= 2);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);

        gate.SetResult(new GetWorkGroupResponse { WorkGroup = new WorkGroup { State = WorkGroupState.ENABLED } });

        Assert.Equal(AthenaReadinessKind.Healthy, (await patient).Kind);
        await _athena.Received(1).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Two_registrations_share_one_check_and_one_window()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddSingleton<TimeProvider>(_clock)
            .AddAthenaGateway(Configure(null));
        services.AddHealthChecks().AddAthenaReadiness("first").AddAthenaReadiness("second");
        using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Status);
        Assert.Equal(2, report.Entries.Count);
        await _athena.Received(1).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
    }

    // ---- a check that does not end

    [Fact]
    public async Task A_workgroup_that_does_not_answer_in_time_is_unhealthy()
    {
        var asked = new TaskCompletionSource();
        _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());

                return new GetWorkGroupResponse();
            });
        using var services = Build(health: h => h.ProbeTimeout = TimeSpan.FromSeconds(7));

        var running = Ready(services);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(TimeSpan.FromSeconds(7));
        var entry = await running;

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Athena did not answer within 7 s.", entry.Description);
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task A_probe_query_that_does_not_end_in_time_is_stopped()
    {
        var polled = new TaskCompletionSource();
        _execution = () =>
        {
            polled.TrySetResult();

            return Status(QueryExecutionState.RUNNING);
        };
        using var services = Build(health: h => h.ProbeTimeout = TimeSpan.FromSeconds(10));

        var running = Ready(services);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(TimeSpan.FromSeconds(10));
        var entry = await running;

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Athena did not answer within 10 s.", entry.Description);
        await _athena.Received(1).StopQueryExecutionAsync(
            Arg.Is<StopQueryExecutionRequest>(r => r.QueryExecutionId == "q-1"),
            Arg.Any<CancellationToken>());
    }

    // ---- the circuit breaker

    [Fact]
    public async Task An_open_circuit_makes_the_check_unhealthy_without_a_call_to_athena()
    {
        using var services = Build(Circuit);
        await OpenCircuit(services);
        _athena.ClearReceivedCalls();

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("Athena is not answering: the circuit of the gateway is open for another 30 s.", entry.Description);
        Assert.Equal("open", entry.Data["circuit"]);
        Assert.Equal(30, entry.Data["retryAfterSeconds"]);
        Assert.Empty(_athena.ReceivedCalls());
    }

    [Fact]
    public async Task An_open_circuit_is_seen_at_once_even_when_a_good_answer_is_in_the_cache()
    {
        using var services = Build(Circuit);

        Assert.Equal(HealthStatus.Healthy, (await Ready(services)).Status);

        await OpenCircuit(services);
        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("open", entry.Data["circuit"]);
    }

    [Fact]
    public async Task The_remaining_break_is_told_in_whole_seconds_rounded_up()
    {
        using var services = Build(Circuit);
        await OpenCircuit(services);
        _clock.Advance(TimeSpan.FromMilliseconds(10_500));

        var entry = await Ready(services);

        Assert.Equal(20, entry.Data["retryAfterSeconds"]);
        Assert.Contains("for another 20 s", entry.Description);
    }

    [Fact]
    public async Task The_failure_status_of_the_registration_is_the_status_of_an_open_circuit_too()
    {
        using var services = Build(Circuit, failureStatus: HealthStatus.Degraded);
        await OpenCircuit(services);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
    }

    [Fact]
    public async Task After_the_break_the_probe_runs_and_the_check_is_degraded_until_a_query_closes_the_circuit()
    {
        using var services = Build(Circuit);
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        await OpenCircuit(services);
        _clock.Advance(TimeSpan.FromSeconds(30));

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("The circuit of the gateway is half-open: the next query tries Athena again.", entry.Description);
        Assert.Equal("halfopen", entry.Data["circuit"]);
        Assert.False(entry.Data.ContainsKey("retryAfterSeconds"));
        Assert.Single(_starts, s => s.QueryString == ProbeComment);

        // The probe has not closed it: the next query of a user does.
        Assert.Equal(AthenaCircuitState.HalfOpen, StateOf(runner));
        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
        Assert.Equal(HealthStatus.Healthy, (await Ready(services)).Status);
    }

    [Fact]
    public async Task A_circuit_whose_query_is_trying_is_half_open_too()
    {
        var trying = new TaskCompletionSource();
        var release = new TaskCompletionSource<StartQueryExecutionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = Build(Circuit);
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        await OpenCircuit(services);
        _clock.Advance(TimeSpan.FromSeconds(30));
        _start = request =>
        {
            if (request.QueryString.Contains("probe=readiness", StringComparison.Ordinal))
            {
                return Task.FromResult(Started());
            }

            trying.TrySetResult();

            return release.Task;
        };

        var query = runner.ExecuteAsync("SELECT 2");
        await trying.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AthenaCircuitState.HalfOpen, runner.CircuitState);

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal("halfopen", entry.Data["circuit"]);

        release.SetResult(Started());
        await query;

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task A_probe_that_fails_does_not_open_the_circuit_again()
    {
        using var services = Build(Circuit);
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        await OpenCircuit(services);
        _clock.Advance(TimeSpan.FromSeconds(30));
        _down.Add("probe");

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("The probe query failed.", entry.Description);
        Assert.Equal("halfopen", entry.Data["circuit"]);

        // The break is not renewed, and the query that tries is not taken by the probe.
        Assert.Equal(AthenaCircuitState.HalfOpen, StateOf(runner));
        _down.Clear();
        await runner.ExecuteAsync("SELECT 2");
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
    }

    [Fact]
    public async Task Probes_that_fail_do_not_count_toward_opening_the_circuit()
    {
        using var services = Build(
            o => o.CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 2 },
            health: h =>
            {
                h.CacheDuration = TimeSpan.Zero;
                h.FailureCacheDuration = TimeSpan.Zero;
            });
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        _down.Add("probe");

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HealthStatus.Unhealthy, (await Ready(services)).Status);
        }

        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);
        await runner.ExecuteAsync("SELECT 2");
    }

    [Fact]
    public async Task Probes_that_succeed_do_not_close_a_circuit_that_is_open()
    {
        using var services = Build(
            Circuit,
            health: h =>
            {
                h.CacheDuration = TimeSpan.Zero;
                h.FailureCacheDuration = TimeSpan.Zero;
            });
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        await OpenCircuit(services);
        _clock.Advance(TimeSpan.FromSeconds(30));

        await Ready(services);
        await Ready(services);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    [Fact]
    public async Task A_closed_circuit_is_told_in_the_data_and_a_gateway_without_one_says_nothing()
    {
        using (var services = Build(Circuit))
        {
            Assert.Equal("closed", (await Ready(services)).Data["circuit"]);
        }

        using var without = Build();

        Assert.False((await Ready(without)).Data.ContainsKey("circuit"));
    }

    [Fact]
    public async Task A_busy_gateway_is_still_ready_because_the_probe_does_not_wait_in_the_queue()
    {
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource<StartQueryExecutionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _start = request =>
        {
            if (request.QueryString.Contains("probe=readiness", StringComparison.Ordinal))
            {
                return Task.FromResult(Started());
            }

            held.TrySetResult();

            return release.Task;
        };
        using var services = Build(o =>
        {
            o.MaxConcurrentQueries = 1;
            o.MaxQueuedQueries = 0;
        });
        var runner = services.GetRequiredService<AthenaQueryRunner>();
        var user = runner.ExecuteAsync("SELECT 2");
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Healthy, entry.Status);

        release.SetResult(Started());
        await user;
    }

    // ---- not a query of a user

    [Fact]
    public async Task The_probe_is_not_counted_as_a_query_of_a_user()
    {
        var counted = new List<string>();
        s_current.Value = counted;
        using var listener = Listen(counted);
        using var services = Build();
        var runner = services.GetRequiredService<AthenaQueryRunner>();

        await Ready(services);

        Assert.Empty(counted);

        await runner.ExecuteAsync("SELECT 2");

        Assert.Equal(["succeeded"], counted);
    }

    [Fact]
    public async Task The_probe_is_not_told_to_the_listeners()
    {
        using var services = Build(configureServices: s => s.AddSingleton<IAthenaDiagnosticEventListener>(new Recorder(_events)));

        var entry = await Ready(services);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Single(_starts);
        Assert.Empty(_events);

        await services.GetRequiredService<AthenaQueryRunner>().ExecuteAsync("SELECT 2");

        Assert.Equal(["started", "completed"], _events.Select(e => e is AthenaQueryStartedEvent ? "started" : "completed"));
    }

    // ---- registration and options

    [Fact]
    public async Task The_old_check_is_unchanged_and_asks_athena_every_time()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddAthenaGateway(Configure(null));
        services.AddHealthChecks().AddAthena();
        using var provider = services.BuildServiceProvider();
        var health = provider.GetRequiredService<HealthCheckService>();

        var first = await health.CheckHealthAsync();
        var second = await health.CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, first.Entries["athena"].Status);
        Assert.Empty(provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single().Tags);
        Assert.Equal("The workgroup is enabled.", second.Entries["athena"].Description);
        await _athena.Received(2).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task The_lighter_depth_needs_nothing_but_the_client_and_the_options()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddSingleton(Options.Create(new AthenaOptions
            {
                WorkGroup = "reports",
                Health = new AthenaHealthOptions { Depth = AthenaReadinessDepth.WorkGroups }
            }));
        services.AddHealthChecks().AddAthenaReadiness();
        using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public async Task A_query_probe_without_the_gateway_says_what_is_missing()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddSingleton(Options.Create(new AthenaOptions { WorkGroup = "reports" }));
        services.AddHealthChecks().AddAthenaReadiness();
        using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        var entry = report.Entries["athena-ready"];
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Contains("AddAthenaGateway", entry.Exception!.Message);
    }

    [Fact]
    public void The_defaults_are_a_deep_probe_with_a_short_cache()
    {
        var health = new AthenaOptions().Health;

        Assert.Equal(AthenaReadinessDepth.Query, health.Depth);
        Assert.Equal(TimeSpan.FromSeconds(30), health.CacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), health.FailureCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(10), health.ProbeTimeout);
        Assert.True(new AthenaOptionsValidator().Validate(null, new AthenaOptions()).Succeeded);
    }

    [Theory]
    [InlineData(-1, 5, 10)]
    [InlineData(30, -1, 10)]
    [InlineData(30, 5, 0)]
    [InlineData(30, 5, -3)]
    public void A_window_or_a_timeout_that_cannot_work_is_refused(int cacheSeconds, int failureSeconds, int timeoutSeconds)
    {
        var result = new AthenaOptionsValidator().Validate(null, new AthenaOptions
        {
            Health = new AthenaHealthOptions
            {
                CacheDuration = TimeSpan.FromSeconds(cacheSeconds),
                FailureCacheDuration = TimeSpan.FromSeconds(failureSeconds),
                ProbeTimeout = TimeSpan.FromSeconds(timeoutSeconds)
            }
        });

        Assert.True(result.Failed);
        Assert.Contains("Health", result.FailureMessage);
    }

    [Fact]
    public void Health_options_must_not_be_null_and_the_depth_must_be_a_known_one()
    {
        Assert.Contains("Health", new AthenaOptionsValidator().Validate(null, new AthenaOptions { Health = null! }).FailureMessage);
        Assert.Contains(
            "Depth",
            new AthenaOptionsValidator().Validate(null, new AthenaOptions { Health = new AthenaHealthOptions { Depth = (AthenaReadinessDepth)7 } }).FailureMessage);
    }

    // ---- helpers

    private static Action<AthenaOptions> Circuit { get; } = o => o.CircuitBreaker = new AthenaCircuitBreakerOptions
    {
        FailureThreshold = 2,
        BreakDuration = TimeSpan.FromSeconds(30)
    };

    // What fails in the tests of the circuit: the probe or the queries of users. A query is told from the probe by its text.
    private readonly HashSet<string> _down = [];

    private Action<AthenaOptions> Configure(Action<AthenaOptions>? configure, Action<AthenaHealthOptions>? health = null)
        => o =>
        {
            o.WorkGroup = "reports";
            o.PollInterval = TimeSpan.FromMilliseconds(1);
            o.MaxPollInterval = TimeSpan.FromMilliseconds(2);
            o.RetryDelay = TimeSpan.FromMilliseconds(1);
            o.Jitter = 0;
            o.MaxRetries = 0;
            configure?.Invoke(o);
            health?.Invoke(o.Health);
        };

    private ServiceProvider Build(
        Action<AthenaOptions>? configure = null,
        HealthStatus? failureStatus = null,
        Action<AthenaHealthOptions>? health = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var previous = _start;
        _start = request =>
        {
            var probe = request.QueryString.Contains("probe=readiness", StringComparison.Ordinal);

            return _down.Contains(probe ? "probe" : "user")
                ? Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"))
                : previous(request);
        };

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_athena)
            .AddSingleton<TimeProvider>(_clock)
            .AddAthenaGateway(Configure(configure, health));
        configureServices?.Invoke(services);
        services.AddHealthChecks()
            .AddAthenaLiveness()
            .AddAthenaReadiness(failureStatus: failureStatus);

        return services.BuildServiceProvider();
    }

    private static Task<HealthReport> Run(ServiceProvider services, string tag)
        => services.GetRequiredService<HealthCheckService>().CheckHealthAsync(r => r.Tags.Contains(tag));

    private static async Task<HealthReportEntry> Ready(ServiceProvider services)
        => (await Run(services, AthenaHealthTags.Ready)).Entries["athena-ready"];

    // The queries of the users fail until the circuit has opened.
    private async Task OpenCircuit(ServiceProvider services)
    {
        var runner = services.GetRequiredService<AthenaQueryRunner>();

        _down.Add("user");

        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => runner.ExecuteAsync("SELECT 2"));
        }

        _down.Remove("user");
        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    private static AthenaCircuitState StateOf(AthenaQueryRunner runner) => runner.CircuitStatus!.Value.State;

    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (!condition())
        {
            await Task.Delay(1, limit.Token);
        }
    }

    private static StartQueryExecutionResponse Started() => new() { QueryExecutionId = "q-1" };

    private static GetQueryExecutionResponse Status(QueryExecutionState state, string? reason = null, bool? retryable = null)
        => new()
        {
            QueryExecution = new QueryExecution
            {
                StatementType = StatementType.DML,
                Status = new QueryExecutionStatus
                {
                    State = state,
                    StateChangeReason = reason ?? "reason",
                    AthenaError = retryable is null ? null : new AthenaError { ErrorCategory = 3, Retryable = retryable }
                },
                Statistics = new QueryExecutionStatistics { DataScannedInBytes = 0 }
            }
        };

    private static Row Line(string value) => new() { Data = [new Datum { VarCharValue = value }] };

    private static GetQueryResultsResponse Answer(string value)
        => new()
        {
            ResultSet = new ResultSet
            {
                ResultSetMetadata = new ResultSetMetadata { ColumnInfo = [new ColumnInfo { Name = "_col0", Type = "integer" }] },
                Rows = [Line("_col0"), Line(value)]
            }
        };

    private static MeterListener Listen(List<string> counted)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == AthenaDiagnostics.Name && instrument.Name == "athena.queries")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!ReferenceEquals(s_current.Value, counted))
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    lock (counted)
                    {
                        counted.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        return listener;
    }

    private sealed class Recorder(List<object> events) : AthenaDiagnosticEventListener
    {
        public override void QueryStarted(AthenaQueryStartedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }

        public override void QueryCompleted(AthenaQueryCompletedEvent e)
        {
            lock (events)
            {
                events.Add(e);
            }
        }
    }

    // A clock that stands still until the test moves it, with timers that fire when it is moved past them.
    private sealed class Clock : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref _reads);

            lock (_sync)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);

            lock (_sync)
            {
                timer.Change(dueTime, period);
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;

            lock (_sync)
            {
                _now += by;
                due = _timers.Where(t => t.Due <= _now).ToList();

                foreach (var timer in due)
                {
                    timer.Due = null;
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._sync)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock._sync)
                {
                    Due = null;
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();

                return ValueTask.CompletedTask;
            }
        }
    }
}
