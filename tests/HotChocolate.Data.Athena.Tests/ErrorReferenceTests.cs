using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// DOC-04: the reference of the error codes, doc/errors.md, cannot drift from the code: a code, an extension or a claim about
// the circuit breaker that is not in both places, a link that leads nowhere and a hard-wrapped paragraph fail here.
public partial class ErrorReferenceTests
{
    private static readonly string[] s_labels =
    [
        "Що означає",
        "Коли виникає",
        "Що бачить клієнт",
        "Повтор і circuit breaker",
        "Що робити клієнтові",
        "Що перевірити оператору"
    ];

    private static readonly string[] s_groups =
    [
        "відмова політики",
        "запит клієнта",
        "помилка сервера",
        "межа вартості",
        "збій Athena",
        "дані",
        "ресурс шлюзу",
        "аудит"
    ];

    private static readonly string[] s_breakerWords = ["збій", "відповідь", "нейтрально", "залежить", "не доходить", "саме коло"];

    // ---- the codes

    [Fact]
    public void Every_code_has_a_section_in_the_reference()
    {
        var headings = Sections().Select(section => section.Code).ToList();

        Assert.Empty(headings.GroupBy(code => code).Where(group => group.Count() > 1).Select(group => group.Key));
        Assert.Equal(Codes().Values.Order(StringComparer.Ordinal), headings.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_code_has_a_row_in_the_summary_table()
    {
        var rows = Rows().Select(row => row.Code).ToList();

        Assert.Empty(rows.GroupBy(code => code).Where(group => group.Count() > 1).Select(group => group.Key));
        Assert.Equal(Codes().Values.Order(StringComparer.Ordinal), rows.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_reference_names_no_code_that_does_not_exist()
    {
        var known = Codes().Values.ToHashSet(StringComparer.Ordinal);

        var unknown = CodeToken().Matches(Document()).Select(match => match.Value).Where(code => !known.Contains(code)).Distinct().Order().ToList();

        Assert.True(unknown.Count == 0, $"doc/errors.md names codes that AthenaErrorCodes does not have: {string.Join(", ", unknown)}");
    }

    [Fact]
    public void Every_section_answers_the_same_questions()
    {
        foreach (var section in Sections())
        {
            foreach (var label in s_labels)
            {
                Assert.True(
                    section.Body.Contains($"- **{label}.**", StringComparison.Ordinal),
                    $"The section of {section.Code} has no item \"{label}\".");
            }
        }
    }

    [Fact]
    public void Every_group_of_the_table_is_one_the_reference_explains()
    {
        foreach (var row in Rows())
        {
            Assert.True(s_groups.Contains(row.Group), $"{row.Code} is in the group \"{row.Group}\", which the reference does not explain.");
        }

        foreach (var group in s_groups)
        {
            Assert.Contains($"`{group}` — ", Document(), StringComparison.Ordinal);
        }
    }

    // ---- the extensions

    [Fact]
    public void The_extensions_of_the_table_are_those_the_sources_set()
    {
        var inTable = Rows().SelectMany(row => row.Extensions).ToHashSet(StringComparer.Ordinal);
        var inSources = ExtensionNames().ToHashSet(StringComparer.Ordinal);

        Assert.Empty(inSources.Except(inTable).Order());
        Assert.Empty(inTable.Except(inSources).Order());
    }

    [Fact]
    public void The_extensions_a_code_has_in_the_sources_are_in_its_row()
    {
        var rows = Rows().ToDictionary(row => row.Code);

        foreach (var (code, inSources) in ExtensionsOfCodes())
        {
            Assert.True(rows.TryGetValue(code, out var row), $"{code} has no row in the summary table.");

            var inRow = row.Extensions;

            Assert.True(
                inSources.IsSubsetOf(inRow),
                $"{code} carries {string.Join(", ", inSources.Except(inRow))} in the sources, which its row does not name.");
            Assert.True(
                inRow.IsSubsetOf(inSources),
                $"The row of {code} names {string.Join(", ", inRow.Except(inSources))}, which the sources do not set for it.");
        }
    }

    [Fact]
    public void The_section_of_a_code_names_its_extensions()
    {
        var sections = Sections().ToDictionary(section => section.Code);

        foreach (var row in Rows())
        {
            foreach (var name in row.Extensions)
            {
                Assert.True(
                    Regex.IsMatch(sections[row.Code].Body, $"`[^`]*\\b{name}\\b[^`]*`"),
                    $"The section of {row.Code} does not say what {name} is.");
            }
        }
    }

    // The three codes that Athena's own failure gets are set from one place, with a variable: the runtime answers for them.
    [Theory]
    [InlineData(false, 1, AthenaErrorCodes.ServiceError)]
    [InlineData(false, 2, AthenaErrorCodes.QueryFailed)]
    [InlineData(true, 2, AthenaErrorCodes.QueryCancelled)]
    public async Task A_failed_query_carries_the_extensions_of_the_table(bool cancelled, int category, string code)
    {
        var athena = Substitute.For<IAmazonAthena>();

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    Status = new QueryExecutionStatus
                    {
                        State = cancelled ? QueryExecutionState.CANCELLED : QueryExecutionState.FAILED,
                        AthenaError = new AthenaError { ErrorCategory = category, ErrorType = 1100, Retryable = false }
                    }
                }
            });

        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions { MaxRetries = 0, PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) }),
            NullLogger<AthenaQueryRunner>.Instance);

        var error = (await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"))).Errors[0];

        Assert.Equal(code, error.Code);
        Assert.Equal(Rows().Single(row => row.Code == code).Extensions.Order(), error.Extensions!.Keys.Where(key => key != "code").Order());
    }

    // ---- the circuit breaker

    [Fact]
    public void The_column_of_the_circuit_breaker_says_what_the_breaker_does()
    {
        foreach (var row in Rows())
        {
            Assert.True(s_breakerWords.Contains(row.Breaker), $"{row.Code} says \"{row.Breaker}\" of the circuit breaker, which is not a word of the reference.");

            var code = row.Code;

            switch (row.Breaker)
            {
                case "збій":
                    Assert.True(AthenaCircuitBreaker.IsServiceFailure(Error(code)), $"{code} is no failure of the service for the breaker.");
                    break;

                case "відповідь":
                    Assert.False(AthenaCircuitBreaker.IsServiceFailure(Error(code)), $"{code} counts as a failure of the service.");
                    Assert.True(AthenaCircuitBreaker.IsAnswer(Error(code)), $"{code} is no answer of Athena for the breaker.");
                    break;

                case "нейтрально":
                    Assert.False(AthenaCircuitBreaker.IsServiceFailure(Error(code)));

                    // The queue of the gateway refuses before the breaker is asked: that is a test of its own.
                    if (code != AthenaErrorCodes.Busy)
                    {
                        Assert.False(AthenaCircuitBreaker.IsAnswer(Error(code)), $"{code} is an answer of Athena for the breaker.");
                    }

                    break;

                case "залежить":
                    DependsOn(code);
                    break;

                case "саме коло":
                    Assert.Equal(AthenaErrorCodes.CircuitOpen, code);
                    break;

                default:
                    // The code stops before the query runs or has nothing to say about Athena afterwards: the breaker never counts it.
                    Assert.False(AthenaCircuitBreaker.IsServiceFailure(Error(code)), $"{code} would count as a failure of the service if it got to the breaker.");
                    break;
            }
        }
    }

    private static void DependsOn(string code)
    {
        switch (code)
        {
            case AthenaErrorCodes.QueryFailed or AthenaErrorCodes.QueryCancelled:
                Assert.True(AthenaCircuitBreaker.IsServiceFailure(Error(code, retryable: true)));
                Assert.False(AthenaCircuitBreaker.IsServiceFailure(Error(code, retryable: false)));
                Assert.True(AthenaCircuitBreaker.IsAnswer(Error(code, retryable: false)));
                break;

            case AthenaErrorCodes.RequestFailed:
                // The breaker sees the call that was rejected, and the code is made of it afterwards.
                Assert.True(AthenaCircuitBreaker.IsServiceFailure(new InternalServerException("down")));
                Assert.False(AthenaCircuitBreaker.IsServiceFailure(new InvalidRequestException("no such workgroup")));
                Assert.True(AthenaCircuitBreaker.IsAnswer(new InvalidRequestException("no such workgroup")));
                break;

            default:
                Assert.Fail($"{code} depends on something, and the test does not know on what.");
                break;
        }
    }

    [Fact]
    public async Task A_refusal_of_the_queue_tells_the_breaker_nothing()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var started = new TaskCompletionSource();
        var gate = new TaskCompletionSource<StartQueryExecutionResponse>();
        var start = () => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"));

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => start());

        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions
            {
                MaxRetries = 0,
                Jitter = 0,
                MaxConcurrentQueries = 1,
                MaxQueuedQueries = 0,
                CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 3, BreakDuration = TimeSpan.FromSeconds(30) }
            }),
            NullLogger<AthenaQueryRunner>.Instance);

        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"));
        await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 2"));

        // The only place is taken by a query that waits for Athena; the next one is turned away by the queue.
        start = () =>
        {
            started.TrySetResult();

            return gate.Task;
        };

        var running = runner.ExecuteAsync("SELECT 3");

        await started.Task;

        var busy = await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 4"));

        Assert.Equal(AthenaErrorCodes.Busy, busy.Errors[0].Code);
        Assert.Equal("нейтрально", Rows().Single(row => row.Code == AthenaErrorCodes.Busy).Breaker);

        // Two failures stand: the refusal did not count as a failure, and it was no answer that would have started the count again.
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);

        gate.SetException(new InternalServerException("down"));
        await Assert.ThrowsAnyAsync<GraphQLException>(() => running);

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    // ---- a call Athena rejected is an answer of Athena (the fix of DOC-04, PERF-05)

    [Fact]
    public async Task A_call_that_athena_rejected_is_an_answer_and_starts_the_count_of_failures_again()
    {
        var athena = Substitute.For<IAmazonAthena>();
        var start = () => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"));

        athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => start());

        var runner = new AthenaQueryRunner(
            athena,
            Options.Create(new AthenaOptions
            {
                MaxRetries = 0,
                Jitter = 0,
                CircuitBreaker = new AthenaCircuitBreakerOptions { FailureThreshold = 3, BreakDuration = TimeSpan.FromSeconds(30) }
            }),
            NullLogger<AthenaQueryRunner>.Instance);

        async Task Run() => await Assert.ThrowsAnyAsync<GraphQLException>(() => runner.ExecuteAsync("SELECT 1"));

        await Run();
        await Run();

        start = () => Task.FromException<StartQueryExecutionResponse>(new InvalidRequestException("no such workgroup"));
        await Run();

        start = () => Task.FromException<StartQueryExecutionResponse>(new InternalServerException("down"));
        await Run();
        await Run();

        // Two failures, the rejected call, two failures: the rejected call ended the first run of two.
        Assert.Equal(AthenaCircuitState.Closed, runner.CircuitState);

        await Run();

        Assert.Equal(AthenaCircuitState.Open, runner.CircuitState);
    }

    // ---- the links and the shape of the page

    [Fact]
    public void Every_link_of_the_reference_leads_somewhere()
    {
        var folder = System.IO.Path.GetDirectoryName(DocumentPath())!;
        var broken = new List<string>();

        foreach (Match link in Link().Matches(Document()))
        {
            var target = link.Groups["target"].Value;

            if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hash = target.IndexOf('#', StringComparison.Ordinal);
            var path = hash < 0 ? target : target[..hash];
            var fragment = hash < 0 ? null : target[(hash + 1)..];
            var file = path.Length == 0 ? DocumentPath() : System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, path));

            if (!File.Exists(file))
            {
                broken.Add(target);
            }
            else if (fragment is { Length: > 0 } && !Slugs(File.ReadAllText(file)).Contains(fragment))
            {
                broken.Add(target);
            }
        }

        Assert.True(broken.Count == 0, $"doc/errors.md has links that lead nowhere: {string.Join(", ", broken)}");
    }

    [Fact]
    public void No_paragraph_of_the_reference_is_wrapped_by_length()
    {
        var wrapped = new List<string>();
        var fenced = false;
        string? previous = null;

        foreach (var line in Document().Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                previous = null;

                continue;
            }

            if (fenced)
            {
                continue;
            }

            var plain = line.Length > 0 && !"#-|>".Contains(line[0]) && !char.IsDigit(line[0]) && line[0] != ' ';

            // A line that goes on from a text line, or one that is indented under it, is the same paragraph or item written on two lines.
            if (line.Length > 0 && previous is { Length: > 0 } && (plain && IsText(previous) || line[0] == ' ' && previous.Length > 0))
            {
                wrapped.Add(line.Length > 60 ? line[..60] : line);
            }

            previous = line;
        }

        Assert.True(wrapped.Count == 0, $"doc/errors.md wraps a paragraph or an item at: {string.Join(" | ", wrapped)}");

        static bool IsText(string line) => line.Length > 0 && !line.StartsWith("```", StringComparison.Ordinal) && !"#|>".Contains(line[0]);
    }

    [Fact]
    public void The_document_ends_with_the_links_every_page_has()
    {
        Assert.EndsWith(
            "---\n\n[Усі можливості](features/README.md) · [Чекліст](checklist.md)\n",
            Document().ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    // ---- reading the document and the sources

    private sealed record Section(string Code, string Body);

    private sealed record Row(string Code, string Group, string Retry, string Breaker, IReadOnlySet<string> Extensions);

    [GeneratedRegex(@"\bATHENA_[A-Z0-9_]+\b")]
    private static partial Regex CodeToken();

    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"SetExtension\(\s*""(?<name>[A-Za-z]+)""")]
    private static partial Regex SetExtension();

    [GeneratedRegex(@"SetCode\(\s*AthenaErrorCodes\.(?<name>\w+)\s*\)")]
    private static partial Regex SetCode();

    private static string? s_root;

    // The folder above the test assembly that holds doc/errors.md; no document, no test passes.
    private static string Root()
    {
        if (s_root is not null)
        {
            return s_root;
        }

        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "doc", "errors.md")))
            {
                return s_root = folder.FullName;
            }
        }

        throw new FileNotFoundException($"doc/errors.md was not found in any folder above {AppContext.BaseDirectory}.");
    }

    private static string DocumentPath() => System.IO.Path.Combine(Root(), "doc", "errors.md");

    private static string Document() => File.ReadAllText(DocumentPath()).ReplaceLineEndings("\n");

    // The public constants of AthenaErrorCodes: the name and the value.
    private static SortedDictionary<string, string> Codes()
        => new(
            typeof(AthenaErrorCodes)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field is { IsLiteral: true, IsInitOnly: false } && field.FieldType == typeof(string))
                .ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!),
            StringComparer.Ordinal);

    private static IEnumerable<Section> Sections()
    {
        var headings = Regex.Matches(Document(), @"^### (?<code>ATHENA_[A-Z0-9_]+)[ \t]*$", RegexOptions.Multiline).ToList();
        var document = Document();

        foreach (var heading in headings)
        {
            var start = heading.Index + heading.Length;
            var next = Regex.Match(document[start..], @"^#{1,3} ", RegexOptions.Multiline);

            yield return new Section(heading.Groups["code"].Value, next.Success ? document[start..(start + next.Index)] : document[start..]);
        }
    }

    private static IEnumerable<Row> Rows()
    {
        foreach (Match match in Regex.Matches(Document(), @"^\| `(?<code>ATHENA_[A-Z0-9_]+)` \|(?<cells>.+)\|[ \t]*$", RegexOptions.Multiline))
        {
            var cells = match.Groups["cells"].Value.Split('|').Select(cell => cell.Trim()).ToArray();

            Assert.True(cells.Length == 4, $"The row of {match.Groups["code"].Value} has {cells.Length + 1} cells, not 5.");

            yield return new Row(
                match.Groups["code"].Value,
                cells[0],
                cells[1],
                cells[2],
                Regex.Matches(cells[3], "`(?<name>[A-Za-z]+)`").Select(name => name.Groups["name"].Value).ToHashSet(StringComparer.Ordinal));
        }
    }

    private static IEnumerable<string> SourceFiles()
    {
        var separator = System.IO.Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(System.IO.Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal));
    }

    private static IEnumerable<string> ExtensionNames()
        => SourceFiles().SelectMany(file => SetExtension().Matches(File.ReadAllText(file)).Select(match => match.Groups["name"].Value));

    // What the sources set on the error of a code: from the builder that starts before the code is set to the one that builds the error.
    private static IEnumerable<KeyValuePair<string, HashSet<string>>> ExtensionsOfCodes()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var codes = Codes();

        foreach (var file in SourceFiles())
        {
            var text = File.ReadAllText(file);

            foreach (Match setCode in SetCode().Matches(text))
            {
                var start = text.LastIndexOf("ErrorBuilder.New()", setCode.Index, StringComparison.Ordinal);
                var end = text.IndexOf(".Build()", setCode.Index, StringComparison.Ordinal);

                Assert.True(start >= 0 && end > start, $"{System.IO.Path.GetFileName(file)}: the error of {setCode.Groups["name"].Value} is not built by a builder this test can read.");

                var code = codes[setCode.Groups["name"].Value];

                if (!result.TryGetValue(code, out var names))
                {
                    result[code] = names = new HashSet<string>(StringComparer.Ordinal);
                }

                foreach (Match extension in SetExtension().Matches(text[start..end]))
                {
                    names.Add(extension.Groups["name"].Value);
                }
            }
        }

        return result;
    }

    private static HashSet<string> Slugs(string markdown)
        => Regex.Matches(markdown, @"^#{1,6} (?<title>.+?)[ \t]*$", RegexOptions.Multiline)
            .Select(match => Regex.Replace(Regex.Replace(match.Groups["title"].Value.ToLowerInvariant(), @"[^\p{L}\p{N}\s_-]", string.Empty), @"\s", "-"))
            .ToHashSet(StringComparer.Ordinal);

    private static GraphQLException Error(string code, bool? retryable = null)
    {
        var builder = ErrorBuilder.New().SetMessage(string.Create(CultureInfo.InvariantCulture, $"Error {code}")).SetCode(code);

        if (retryable is { } value)
        {
            builder.SetException(new AthenaQueryException("Athena says so") { Retryable = value });
        }

        return new GraphQLException(builder.Build());
    }
}
