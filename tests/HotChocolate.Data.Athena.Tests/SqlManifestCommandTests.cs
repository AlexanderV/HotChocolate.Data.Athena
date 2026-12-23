using System.Text.Json;
using HotChocolate.Data.Athena.Tool;
using HotChocolate.Execution;

namespace HotChocolate.Data.Athena.Tests;

// SEC-16: the command that writes and checks the manifest of the SQL, and its entry in the tool
public sealed class SqlManifestCommandTests : IDisposable
{
    private readonly string _directory = SqlManifestTests.NewDirectory();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly FakeRunner _runner = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // ---- generate

    [Fact]
    public async Task Generate_writes_the_manifest_of_the_operations_of_the_application_to_the_output()
    {
        var code = await RunAsync(Source(Day("today")), "generate");

        Assert.Equal(0, code);

        using var document = JsonDocument.Parse(_output.ToString());

        Assert.Equal("athena-sql-manifest", document.RootElement.GetProperty("format").GetString());
        Assert.Equal("today", document.RootElement.GetProperty("operations")[0].GetProperty("name").GetString());
        Assert.Equal(string.Empty, _error.ToString());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Generate_writes_a_file_and_says_what_is_in_it()
    {
        var file = Path("manifests/sql.json");

        var code = await RunAsync(
            Source(Day("today"), new AthenaManifestOperation { Name = "scan", Query = "{ events { id } }" }, new AthenaManifestOperation { Name = "old", Query = "{ vanished { id } }" }),
            "generate",
            "--output",
            file);

        Assert.Equal(0, code);
        Assert.Contains("\"name\": \"today\"", File.ReadAllText(file));
        Assert.Equal($"{file}: 3 operations: 1 allowed, 1 refused, 1 invalid.{Environment.NewLine}", _output.ToString());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_operations_of_files_come_after_the_ones_the_application_lists()
    {
        File.WriteAllText(Path("persisted.json"), """{ "operations": [ { "id": "c9a1", "query": "{ fullEvents { id } }" } ] }""");
        var queries = Path("queries");
        Directory.CreateDirectory(queries);
        File.WriteAllText(System.IO.Path.Combine(queries, "b2.graphql"), "{ dayEvents { id kind } }");

        var code = await RunAsync(Source(Day("today")), "generate", "--operations", Path("persisted.json"), "--operations", queries);

        Assert.Equal(0, code);

        using var document = JsonDocument.Parse(_output.ToString());

        Assert.Equal(["b2", "c9a1", "today"], document.RootElement.GetProperty("operations").EnumerateArray().Select(o => o.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task The_values_of_the_statements_are_shown_only_when_the_command_is_told_to()
    {
        var hidden = await RunAsync(Source(Day("today")), "generate");
        var hiddenText = _output.ToString();
        _output.GetStringBuilder().Clear();
        var shown = await RunAsync(Source(Day("today")), "generate", "--values");

        Assert.Equal((0, 0), (hidden, shown));
        Assert.Contains("\\\"day\\\" = ?", hiddenText);
        Assert.Contains("\\\"day\\\" = '2024-01-15'", _output.ToString());
    }

    [Fact]
    public async Task An_operation_with_an_id_and_a_text_goes_by_its_id_with_by_id()
    {
        File.WriteAllText(Path("persisted.json"), """{ "operations": [ { "id": "c9a1", "query": "{ dayEvents { id } }" } ] }""");

        var byText = await RunAsync(Source(), "generate", "--operations", Path("persisted.json"));
        var text = _output.ToString();
        _output.GetStringBuilder().Clear();
        var byId = await RunAsync(Source(), "generate", "--operations", Path("persisted.json"), "--by-id");

        // The schema of the test has no store of persisted operations: the id is not known there.
        Assert.Equal((0, 0), (byText, byId));
        Assert.Contains("\"status\": \"allowed\"", text);
        Assert.Contains("\"status\": \"invalid\"", _output.ToString());
    }

    [Fact]
    public async Task Fail_on_refused_turns_a_refusal_or_an_invalid_operation_into_exit_1_after_the_manifest_is_written()
    {
        var file = Path("sql.json");
        var scan = new AthenaManifestOperation { Name = "scan", Query = "{ events { id } }" };

        var allowed = await RunAsync(Source(Day("today")), "generate", "--output", file, "--fail-on-refused");
        var refused = await RunAsync(Source(Day("today"), scan), "generate", "--output", file, "--fail-on-refused");

        Assert.Equal((0, 1), (allowed, refused));
        Assert.Contains("The operation `scan` is refused: " + AthenaErrorCodes.PartitionFilterRequired, _error.ToString());
        Assert.Contains("\"status\": \"refused\"", File.ReadAllText(file));
    }

    [Fact]
    public async Task A_refused_operation_is_not_a_failure_without_the_option()
    {
        var code = await RunAsync(Source(new AthenaManifestOperation { Name = "scan", Query = "{ events { id } }" }), "generate");

        Assert.Equal(0, code);
        Assert.Contains("\"status\": \"refused\"", _output.ToString());
    }

    [Fact]
    public async Task Generate_without_operations_or_with_a_file_that_is_not_one_fails_with_exit_3()
    {
        var none = await RunAsync(Source(), "generate");
        var missing = await RunAsync(Source(Day("today")), "generate", "--operations", Path("nothing.json"));

        File.WriteAllText(Path("bad.json"), "{");
        var bad = await RunAsync(Source(Day("today")), "generate", "--operations", Path("bad.json"));

        Assert.Equal([3, 3, 3], [none, missing, bad]);
        Assert.Contains("There are no operations", _error.ToString());
        Assert.Contains("neither a file nor a directory", _error.ToString());
        Assert.Contains("It is not JSON", _error.ToString());
    }

    [Fact]
    public async Task A_source_that_fails_is_exit_3_with_its_message()
    {
        var code = await RunAsync(new FailingSource(), "generate");

        Assert.Equal(3, code);
        Assert.Contains("the schema does not build", _error.ToString());
    }

    // ---- check

    [Fact]
    public async Task Check_passes_when_the_application_makes_the_manifest_that_was_written()
    {
        var file = Path("sql.json");
        await RunAsync(Source(Day("today")), "generate", "--output", file);
        _output.GetStringBuilder().Clear();

        var code = await RunAsync(Source(Day("today")), "check", "--manifest", file);

        Assert.Equal(0, code);
        Assert.Equal($"The manifest is as it was written.{Environment.NewLine}", _output.ToString());
        Assert.Equal(string.Empty, _error.ToString());
    }

    [Fact]
    public async Task Check_exits_with_1_and_names_every_difference_when_the_sql_of_an_operation_changed()
    {
        var file = Path("sql.json");
        await RunAsync(Source(Day("today"), new AthenaManifestOperation { Name = "old", Query = "{ fullEvents { id } }" }), "generate", "--output", file);
        _output.GetStringBuilder().Clear();

        var code = await RunAsync(
            Source(new AthenaManifestOperation { Name = "today", Query = "{ dayEvents { id kind } }" }, new AthenaManifestOperation { Name = "new", Query = "{ fullEvents { id } }" }),
            "check",
            "--manifest",
            file);

        var lines = _error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(1, code);
        Assert.StartsWith("The manifest differs: ", lines[0]);
        Assert.Contains(lines, l => l.StartsWith("removed operations[old]: ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("added operations[new]: ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("removed operations[today].fields[dayEvents].statements[", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("added operations[today].fields[dayEvents].statements[", StringComparison.Ordinal));
        Assert.Equal(string.Empty, _output.ToString());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task Check_with_fail_on_refused_fails_for_a_refused_operation_that_was_written_that_way()
    {
        var file = Path("sql.json");
        var scan = new AthenaManifestOperation { Name = "scan", Query = "{ events { id } }" };
        await RunAsync(Source(scan), "generate", "--output", file);

        var plain = await RunAsync(Source(scan), "check", "--manifest", file);
        var strict = await RunAsync(Source(scan), "check", "--manifest", file, "--fail-on-refused");

        Assert.Equal((0, 1), (plain, strict));
        Assert.Contains("The operation `scan` is refused", _error.ToString());
    }

    [Fact]
    public async Task Check_of_a_file_that_is_not_there_is_exit_3_before_the_application_is_built()
    {
        var source = new CountingSource();

        var code = await RunAsync(source, "check", "--manifest", Path("nothing.json"));

        Assert.Equal(3, code);
        Assert.Equal(0, source.Built);
        Assert.NotEqual(string.Empty, _error.ToString());
    }

    // ---- diff

    [Fact]
    public async Task Diff_compares_two_files_without_the_application()
    {
        var first = Path("a.json");
        var second = Path("b.json");
        await RunAsync(Source(Day("today")), "generate", "--output", first);
        File.Copy(first, second);
        _output.GetStringBuilder().Clear();

        var same = await RunAsync(null, "diff", first, second);

        await RunAsync(Source(new AthenaManifestOperation { Name = "today", Query = "{ fullEvents { id } }" }), "generate", "--output", second);
        _output.GetStringBuilder().Clear();

        var different = await RunAsync(null, "diff", first, second);

        Assert.Equal((0, 1), (same, different));
        Assert.Contains("The manifest differs", _error.ToString());
    }

    [Fact]
    public async Task Diff_of_a_file_that_is_not_json_or_not_there_is_exit_3()
    {
        File.WriteAllText(Path("bad.json"), "{");
        File.WriteAllText(Path("good.json"), "{}");

        var bad = await RunAsync(null, "diff", Path("bad.json"), Path("good.json"));
        var missing = await RunAsync(null, "diff", Path("nothing.json"), Path("good.json"));

        Assert.Equal((3, 3), (bad, missing));
    }

    // ---- the arguments

    [Theory]
    [InlineData("frobnicate", "Unknown command")]
    [InlineData("generate --nothing", "Unknown argument `--nothing`")]
    [InlineData("generate --operations", "`--operations` needs a value")]
    [InlineData("generate --output a --output b", "`--output` is given twice")]
    [InlineData("generate --manifest a", "`--manifest` is for `check`")]
    [InlineData("generate extra", "Unexpected `extra`")]
    [InlineData("check", "`check` needs `--manifest")]
    [InlineData("check --manifest a --output b", "`--output` is for `generate`")]
    [InlineData("diff a", "`diff` takes two files")]
    [InlineData("diff a b --output c", "`diff` takes two files")]
    public async Task Wrong_arguments_are_exit_2_with_a_reason_and_nothing_runs(string line, string reason)
    {
        var source = new CountingSource();

        var code = await RunAsync(source, line.Split(' '));

        Assert.Equal(2, code);
        Assert.Contains(reason, _error.ToString());
        Assert.Contains("manifest --help", _error.ToString());
        Assert.Equal(0, source.Built);
    }

    [Fact]
    public async Task Generate_and_check_need_the_application_and_help_needs_nothing()
    {
        var noSource = await RunAsync(null, "generate");
        var help = await RunAsync(null, "check", "--help");
        var nothing = await RunAsync(null);

        Assert.Equal((2, 0, 2), (noSource, help, nothing));
        Assert.Contains("needs the application", _error.ToString());
        Assert.Contains("--fail-on-refused", _output.ToString());
        Assert.Contains("manifest generate", _error.ToString());
    }

    [Fact]
    public async Task A_value_may_be_joined_to_its_option_with_an_equals_sign()
    {
        var file = Path("sql.json");

        var code = await RunAsync(Source(Day("today")), "generate", $"--output={file}", "--values");

        Assert.Equal(0, code);
        Assert.Contains("'2024-01-15'", File.ReadAllText(file));
    }

    // ---- the tool

    [Fact]
    public async Task The_tool_loads_the_source_from_the_assembly_by_the_name_of_the_class()
    {
        var code = await ToolAsync("manifest", "generate", "--assembly", TestAssembly, "--source", "HotChocolate.Data.Athena.Tests.SqlManifestCommandTests+ToolSource");

        Assert.Equal(0, code);

        using var document = JsonDocument.Parse(_output.ToString());

        Assert.Equal("from-the-tool", document.RootElement.GetProperty("operations")[0].GetProperty("name").GetString());
        Assert.Equal(string.Empty, _error.ToString());
        Assert.Empty(ToolSource.Runner.Statements);
    }

    [Theory]
    [InlineData("HotChocolate.Data.Athena.Tests.SqlManifestCommandTests.ToolSource")]
    [InlineData("ToolSource")]
    public async Task The_class_may_be_named_with_dots_or_by_its_own_name(string name)
    {
        var code = await ToolAsync("manifest", "generate", "--assembly", TestAssembly, "--source", name);

        Assert.Equal(0, code);
        Assert.Contains("from-the-tool", _output.ToString());
    }

    [Fact]
    public async Task The_tool_checks_a_written_manifest_against_the_application()
    {
        var file = Path("sql.json");
        await ToolAsync("manifest", "generate", "--assembly", TestAssembly, "--source", "ToolSource", "--output", file);
        _output.GetStringBuilder().Clear();

        var same = await ToolAsync("manifest", "check", "--assembly", TestAssembly, "--source", "ToolSource", "--manifest", file);
        File.WriteAllText(file, File.ReadAllText(file).Replace("from-the-tool", "renamed", StringComparison.Ordinal));
        var different = await ToolAsync("manifest", "check", "--assembly", TestAssembly, "--source", "ToolSource", "--manifest", file);

        Assert.Equal((0, 1), (same, different));
        Assert.Contains("removed operations[renamed]", _error.ToString());
        Assert.Contains("added operations[from-the-tool]", _error.ToString());
    }

    [Fact]
    public async Task The_tool_asks_for_the_source_when_the_assembly_has_several()
    {
        var code = await ToolAsync("manifest", "generate", "--assembly", TestAssembly);

        Assert.Equal(3, code);
        Assert.Contains("several sources of the manifest: name one with `--source`", _error.ToString());
        Assert.Contains("SqlManifestCommandTests+ToolSource", _error.ToString());
        Assert.Contains("SqlManifestCommandTests+OtherToolSource", _error.ToString());
    }

    [Fact]
    public async Task The_tool_says_what_is_wrong_with_the_assembly_or_the_class()
    {
        var unknown = await ToolAsync("manifest", "generate", "--assembly", TestAssembly, "--source", "Nothing");
        var none = await ToolAsync("manifest", "generate", "--assembly", typeof(AthenaSqlManifest).Assembly.Location);
        var missing = await ToolAsync("manifest", "generate", "--assembly", Path("app.dll"));
        File.WriteAllText(Path("fake.dll"), "not an assembly");
        var broken = await ToolAsync("manifest", "generate", "--assembly", Path("fake.dll"));
        var failing = await ToolAsync("manifest", "generate", "--assembly", TestAssembly, "--source", "BrokenToolSource");

        Assert.Equal([3, 3, 3, 3, 3], [unknown, none, missing, broken, failing]);

        var errors = _error.ToString();

        Assert.Contains("has no public class `Nothing`", errors);
        Assert.Contains("has no public class that implements IAthenaManifestSource", errors);
        Assert.Contains("is not found", errors);
        Assert.Contains("could not be loaded", errors);
        Assert.Contains("the constructor fails", errors);
    }

    [Fact]
    public async Task The_tool_compares_two_files_and_helps_without_an_assembly()
    {
        File.WriteAllText(Path("a.json"), """{ "operations": [] }""");
        File.WriteAllText(Path("b.json"), """{ "operations": [] }""");

        var same = await ToolAsync("manifest", "diff", Path("a.json"), Path("b.json"));
        var help = await ToolAsync("manifest", "--help");
        var nothing = await ToolAsync("manifest");

        Assert.Equal((0, 0, 2), (same, help, nothing));
        Assert.Contains("athena-entities manifest generate --assembly", _output.ToString());
        Assert.Contains("athena-entities manifest check", _error.ToString());
    }

    [Fact]
    public async Task The_arguments_of_the_tool_are_checked_before_anything_is_loaded()
    {
        var twice = await ToolAsync("manifest", "generate", "--assembly", "a.dll", "--assembly", "b.dll");
        var noValue = await ToolAsync("manifest", "generate", "--source");
        var sourceAlone = await ToolAsync("manifest", "generate", "--source", "X");
        var noAssembly = await ToolAsync("manifest", "check", "--manifest", "m.json");
        var diffWithAssembly = await ToolAsync("manifest", "diff", "a", "b", "--assembly", TestAssembly);

        Assert.Equal([2, 2, 2, 2, 2], [twice, noValue, sourceAlone, noAssembly, diffWithAssembly]);
        Assert.Contains("`--assembly` is given twice", _error.ToString());
        Assert.Contains("`--source` needs a value", _error.ToString());
        Assert.Contains("`--source` needs `--assembly`", _error.ToString());
        Assert.Contains("`check` needs `--assembly <app.dll>`", _error.ToString());
        Assert.Contains("`--assembly` and `--source` are for `generate` and `check`", _error.ToString());
    }

    [Fact]
    public async Task Without_the_word_manifest_the_tool_still_writes_entities()
    {
        var code = await ToolAsync("--help");

        Assert.Equal(0, code);
        Assert.Contains("athena-entities --database", _output.ToString());
        Assert.DoesNotContain("manifest generate", _output.ToString());
    }

    // ---- helpers

    private static string TestAssembly => typeof(SqlManifestCommandTests).Assembly.Location;

    private string Path(string name) => System.IO.Path.Combine(_directory, name);

    private static AthenaManifestOperation Day(string name)
        => new() { Name = name, Query = "{ dayEvents { id } }" };

    private TestSource Source(params AthenaManifestOperation[] operations) => new(_runner, operations);

    private Task<int> RunAsync(IAthenaManifestSource? source, params string[] args)
        => AthenaSqlManifestCommand.RunAsync(args, source, _output, _error);

    private Task<int> ToolAsync(params string[] args)
        => AthenaToolCommands.RunAsync(args, _ => throw new InvalidOperationException("The entities command is not under test."), _output, _error);

    private sealed class TestSource(FakeRunner runner, AthenaManifestOperation[] operations) : IAthenaManifestSource
    {
        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
            => TestGateway.CreateExecutorAsync<SqlManifestTests.Query>(runner);

        public Task<IReadOnlyList<AthenaManifestOperation>> GetOperationsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AthenaManifestOperation>>(operations);
    }

    private sealed class FailingSource : IAthenaManifestSource
    {
        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("the schema does not build");

        public Task<IReadOnlyList<AthenaManifestOperation>> GetOperationsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AthenaManifestOperation>>([new AthenaManifestOperation { Name = "a", Query = "{ a }" }]);
    }

    private sealed class CountingSource : IAthenaManifestSource
    {
        public int Built { get; private set; }

        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
        {
            Built++;

            throw new InvalidOperationException("not built");
        }

        public Task<IReadOnlyList<AthenaManifestOperation>> GetOperationsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AthenaManifestOperation>>([new AthenaManifestOperation { Name = "a", Query = "{ a }" }]);
    }

    /// <summary>What the tool finds in this assembly, the way it finds the class of an application.</summary>
    public sealed class ToolSource : IAthenaManifestSource
    {
        internal static FakeRunner Runner { get; } = new();

        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
            => TestGateway.CreateExecutorAsync<SqlManifestTests.Query>(Runner);

        public Task<IReadOnlyList<AthenaManifestOperation>> GetOperationsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<AthenaManifestOperation>>([new AthenaManifestOperation { Name = "from-the-tool", Query = "{ dayEvents { id } }" }]);
    }

    /// <summary>A second one, so that the assembly has to be asked which.</summary>
    public sealed class OtherToolSource : IAthenaManifestSource
    {
        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
            => TestGateway.CreateExecutorAsync<SqlManifestTests.Query>(ToolSource.Runner);
    }

    /// <summary>One that cannot be made.</summary>
    public sealed class BrokenToolSource : IAthenaManifestSource
    {
        public BrokenToolSource() => throw new InvalidOperationException("the constructor fails");

        public Task<IRequestExecutor> CreateExecutorAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
