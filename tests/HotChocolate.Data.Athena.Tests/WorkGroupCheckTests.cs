using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace HotChocolate.Data.Athena.Tests;

// API-06
public class WorkGroupCheckTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();
    private readonly AthenaOptions _options = new() { WorkGroup = "reports" };

    [Fact]
    public async Task A_workgroup_as_required_has_no_findings()
    {
        Returns(Good());

        Assert.Empty(await CheckAsync());
        await _athena.Received(1).GetWorkGroupAsync(
            Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "reports"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_primary_workgroup_is_checked_when_none_is_configured()
    {
        _options.WorkGroup = null;
        Returns(Good());

        await CheckAsync();

        await _athena.Received(1).GetWorkGroupAsync(
            Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "primary"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_disabled_workgroup_is_found()
    {
        Returns(Good(w => w.State = WorkGroupState.DISABLED));

        Assert.Equal(["The workgroup `reports` is DISABLED: Athena rejects its queries."], await CheckAsync());
    }

    [Theory]
    [InlineData("Athena engine version 2")]
    [InlineData("AUTO")]
    [InlineData(null)]
    public async Task Another_engine_version_is_found(string? version)
    {
        Returns(Good(w => w.Configuration.EngineVersion = version is null ? null : new EngineVersion { EffectiveEngineVersion = version }));

        var finding = Assert.Single(await CheckAsync());

        Assert.Contains("the gateway needs Athena engine version 3", finding);
        Assert.Contains(version ?? "an unknown engine version", finding);
    }

    [Fact]
    public async Task The_engine_version_rule_can_be_changed_or_skipped()
    {
        Returns(Good(w => w.Configuration.EngineVersion.EffectiveEngineVersion = "Athena engine version 4"));

        Assert.Single(await CheckAsync());

        _options.WorkGroupCheck.RequiredEngineVersion = 4;
        Assert.Empty(await CheckAsync());

        _options.WorkGroupCheck.RequiredEngineVersion = null;
        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task A_workgroup_without_a_scan_limit_is_found()
    {
        Returns(Good(w => w.Configuration.BytesScannedCutoffPerQuery = null));

        Assert.Contains("has no BytesScannedCutoffPerQuery", Assert.Single(await CheckAsync()));

        _options.WorkGroupCheck.RequireBytesScannedCutoff = false;
        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task A_scan_limit_above_the_allowed_one_is_found()
    {
        _options.WorkGroupCheck.MaxBytesScannedCutoff = 1_000_000_000;
        Returns(Good());

        Assert.Contains(
            "lets a query scan 10000000000 bytes (BytesScannedCutoffPerQuery), more than the 1000000000 bytes",
            Assert.Single(await CheckAsync()));

        _options.WorkGroupCheck.MaxBytesScannedCutoff = 10_000_000_000;
        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task A_configuration_that_is_not_enforced_is_found_when_required()
    {
        Returns(Good(w => w.Configuration.EnforceWorkGroupConfiguration = false));

        Assert.Empty(await CheckAsync());

        _options.WorkGroupCheck.RequireEnforcedConfiguration = true;
        Assert.Contains("does not enforce its configuration", Assert.Single(await CheckAsync()));
    }

    [Fact]
    public async Task An_output_location_that_the_workgroup_overrides_is_found()
    {
        _options.OutputLocation = "s3://mine/";
        Returns(Good());

        Assert.Equal(
            ["The workgroup `reports` enforces its configuration: OutputLocation of the gateway is ignored, the results go to `s3://results/`."],
            await CheckAsync());

        // The same location, or a workgroup that leaves the choice to the caller, is fine.
        _options.OutputLocation = "s3://results/";
        Assert.Empty(await CheckAsync());

        _options.OutputLocation = "s3://mine/";
        Returns(Good(w => w.Configuration.EnforceWorkGroupConfiguration = false));
        Assert.Empty(await CheckAsync());
    }

    // TEN-03
    [Fact]
    public async Task A_location_for_each_principal_that_the_workgroup_overrides_is_found()
    {
        _options.PrincipalOutputLocation = "s3://mine/{principal}/";
        Returns(Good());

        Assert.Equal(
            ["The workgroup `reports` enforces its configuration: PrincipalOutputLocation of the gateway is ignored, the results of all principals go to one location."],
            await CheckAsync());

        Returns(Good(w => w.Configuration.EnforceWorkGroupConfiguration = false));
        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task A_missing_result_location_is_found()
    {
        Returns(Good(w => w.Configuration.ResultConfiguration = null));

        Assert.Contains("queries cannot store their results", Assert.Single(await CheckAsync()));
    }

    [Fact]
    public async Task The_location_of_the_gateway_or_managed_results_are_a_result_location()
    {
        Returns(Good(w =>
        {
            w.Configuration.ResultConfiguration = null;
            w.Configuration.EnforceWorkGroupConfiguration = false;
        }));
        _options.OutputLocation = "s3://mine/";

        Assert.Empty(await CheckAsync());

        _options.OutputLocation = null;
        Returns(Good(w =>
        {
            w.Configuration.ResultConfiguration = null;
            w.Configuration.ManagedQueryResultsConfiguration = new ManagedQueryResultsConfiguration { Enabled = true };
        }));

        Assert.Empty(await CheckAsync());
    }

    [Fact]
    public async Task Additional_workgroups_are_checked_too()
    {
        _options.WorkGroupCheck.AdditionalWorkGroups.Add("adhoc");
        _options.WorkGroupCheck.AdditionalWorkGroups.Add("reports");
        Returns(Good());
        _athena.GetWorkGroupAsync(Arg.Is<GetWorkGroupRequest>(r => r.WorkGroup == "adhoc"), Arg.Any<CancellationToken>())
            .Returns(new GetWorkGroupResponse { WorkGroup = Good(w => w.State = WorkGroupState.DISABLED) });

        Assert.Equal(["The workgroup `adhoc` is DISABLED: Athena rejects its queries."], await CheckAsync());
        await _athena.Received(2).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_workgroup_that_cannot_be_read_is_a_finding()
    {
        _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidRequestException("WorkGroup reports is not found."));

        Assert.Equal(["The workgroup `reports` could not be read: WorkGroup reports is not found."], await CheckAsync());
    }

    // ---- at startup

    [Fact]
    public async Task By_default_Athena_is_not_called_at_startup()
    {
        Returns(Good(w => w.State = WorkGroupState.DISABLED));

        await StartAsync(_ => { });

        await _athena.DidNotReceive().GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Findings_do_not_stop_the_start_in_warn_mode()
    {
        Returns(Good(w => w.State = WorkGroupState.DISABLED));

        await StartAsync(o => o.WorkGroupCheck.Mode = AthenaStartupCheckMode.Warn);

        await _athena.Received(1).GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Findings_stop_the_start_in_fail_mode()
    {
        Returns(Good(w =>
        {
            w.State = WorkGroupState.DISABLED;
            w.Configuration.BytesScannedCutoffPerQuery = null;
        }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => StartAsync(o => o.WorkGroupCheck.Mode = AthenaStartupCheckMode.Fail));

        Assert.Contains("is DISABLED", exception.Message);
        Assert.Contains("has no BytesScannedCutoffPerQuery", exception.Message);
    }

    [Fact]
    public async Task A_good_workgroup_starts_in_fail_mode()
    {
        Returns(Good());

        await StartAsync(o => o.WorkGroupCheck.Mode = AthenaStartupCheckMode.Fail);
    }

    private async Task StartAsync(Action<AthenaOptions> configure)
    {
        using var services = new ServiceCollection()
            .AddSingleton(_athena)
            .AddAthenaGateway(o =>
            {
                o.WorkGroup = "reports";
                configure(o);
            })
            // Registering the gateway twice must not run the check twice.
            .AddAthenaGateway()
            .BuildServiceProvider();

        foreach (var service in services.GetServices<IHostedService>())
        {
            await service.StartAsync(CancellationToken.None);
        }
    }

    private Task<IReadOnlyList<string>> CheckAsync()
        => new AthenaWorkGroupChecker(_athena, Options.Create(_options)).CheckAsync();

    private void Returns(WorkGroup workGroup)
        => _athena.GetWorkGroupAsync(Arg.Any<GetWorkGroupRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetWorkGroupResponse { WorkGroup = workGroup });

    private static WorkGroup Good(Action<WorkGroup>? change = null)
    {
        var workGroup = new WorkGroup
        {
            Name = "reports",
            State = WorkGroupState.ENABLED,
            Configuration = new WorkGroupConfiguration
            {
                BytesScannedCutoffPerQuery = 10_000_000_000,
                EnforceWorkGroupConfiguration = true,
                EngineVersion = new EngineVersion { EffectiveEngineVersion = "Athena engine version 3" },
                ResultConfiguration = new ResultConfiguration { OutputLocation = "s3://results/" }
            }
        };

        change?.Invoke(workGroup);
        return workGroup;
    }
}
