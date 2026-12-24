using System.Globalization;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What limits the Athena work of one GraphQL request on top of <see cref="AthenaOptions"/>. A limit can
/// only narrow the options: the smaller of the two applies.
/// </summary>
public sealed record AthenaRequestLimits
{
    /// <summary>The time the Athena queries of the request may take altogether, from the first of them.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The bytes the request may scan, see <see cref="AthenaOptions.MaxScannedBytesPerRequest"/>.</summary>
    public long? MaxScannedBytes { get; init; }

    /// <summary>The number of Athena queries the request may run, see <see cref="AthenaOptions.MaxQueriesPerRequest"/>.</summary>
    public int? MaxQueries { get; init; }

    /// <summary>
    /// How old a result of the gateway cache or of the reuse in Athena may be. Zero asks for fresh data.
    /// Reuse in Athena counts whole minutes, so anything under a minute turns it off.
    /// </summary>
    public TimeSpan? MaxAge { get; init; }

    /// <summary>
    /// A <c>take</c> above <see cref="AthenaOptions.MaxLimit"/> and a <c>skip</c> above
    /// <see cref="AthenaOptions.MaxOffset"/> are refused, whatever <see cref="AthenaOptions.TakeOverLimit"/> and
    /// <see cref="AthenaOptions.SkipOverLimit"/> say: the client gets an error instead of fewer or other rows.
    /// </summary>
    public bool Strict { get; init; }

    /// <summary>
    /// The moment the Iceberg tables of the request are read at, <c>@athena(asOf: …)</c> (SRC-17). Where both sides name one,
    /// the earlier applies: the client cannot read newer data than the server allows.
    /// </summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>
    /// The response carries the statements of the request, <c>@athena(explain: true)</c> (GQL-14), as far as
    /// <c>AddAthenaExplain</c> lets the request see them.
    /// </summary>
    public bool Explain { get; init; }

    /// <summary>
    /// The statements of the request are written and checked but not sent to Athena, <c>@athena(dryRun: true)</c> (GQL-14):
    /// the fields get no rows. Allowed like <see cref="Explain"/>.
    /// </summary>
    public bool DryRun { get; init; }

    /// <summary>
    /// The class the client chose for the request, <c>@athena(priority: REPORT)</c> (PERF-14). Only the directive sets it: it is
    /// a wish that holds when it is not more urgent than what the server assigned, not a limit of the server.
    /// </summary>
    internal string? Priority { get; init; }

    /// <summary>The smaller of every limit that both sides set; strict when either side is.</summary>
    public AthenaRequestLimits Narrow(AthenaRequestLimits? other)
        => other is null
            ? this
            : new AthenaRequestLimits
            {
                Timeout = Smaller(Timeout, other.Timeout),
                MaxScannedBytes = Smaller(MaxScannedBytes, other.MaxScannedBytes),
                MaxQueries = Smaller(MaxQueries, other.MaxQueries),
                MaxAge = Smaller(MaxAge, other.MaxAge),
                Strict = Strict || other.Strict,
                AsOf = Smaller(AsOf, other.AsOf),
                Explain = Explain || other.Explain,
                DryRun = DryRun || other.DryRun,
                Priority = other.Priority
            };

    internal static T? Smaller<T>(T? first, T? second) where T : struct, IComparable<T>
        => first is null ? second : second is null || first.Value.CompareTo(second.Value) <= 0 ? first : second;

    /// <summary>
    /// The limits of the request of <paramref name="context"/>: those of <see cref="IAthenaRequestLimitsProvider"/>
    /// and those of the directive <c>@athena</c> on the operation, the smaller of each.
    /// </summary>
    internal static AthenaRequestLimits Read(IResolverContext context)
    {
        var fromServer = context.Services.GetService<IAthenaRequestLimitsProvider>()?.GetLimits(context) ?? new AthenaRequestLimits();

        foreach (var directive in context.Operation.Definition.Directives)
        {
            if (directive.Name.Value != AthenaDirectiveType.DirectiveName)
            {
                continue;
            }

            return fromServer.Narrow(new AthenaRequestLimits
            {
                Timeout = Seconds(context, directive, AthenaDirectiveType.Timeout),
                MaxScannedBytes = Number(context, directive, AthenaDirectiveType.MaxScannedBytes, minimum: 1),
                MaxQueries = (int?)Number(context, directive, AthenaDirectiveType.MaxQueries, minimum: 1),
                MaxAge = Seconds(context, directive, AthenaDirectiveType.MaxAge, minimum: 0),
                Strict = Value(context, directive, AthenaDirectiveType.Strict) is BooleanValueNode { Value: true },
                AsOf = Moment(context, directive, AthenaDirectiveType.AsOf),
                Explain = Value(context, directive, AthenaDirectiveType.Explain) is BooleanValueNode { Value: true },
                DryRun = Value(context, directive, AthenaDirectiveType.DryRun) is BooleanValueNode { Value: true },
                Priority = Value(context, directive, AthenaDirectiveType.Priority) is EnumValueNode name ? name.Value : null
            });
        }

        return fromServer;
    }

    private static IValueNode? Value(IResolverContext context, DirectiveNode directive, string argument)
    {
        var node = directive.Arguments.FirstOrDefault(a => a.Name.Value == argument)?.Value;

        return node is VariableNode variable ? context.Variables.GetValue<IValueNode>(variable.Name.Value) : node;
    }

    private static DateTimeOffset? Moment(IResolverContext context, DirectiveNode directive, string argument)
        => Value(context, directive, argument) is StringValueNode text
            && DateTimeOffset.TryParse(text.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
                ? moment.ToUniversalTime()
                : null;

    private static TimeSpan? Seconds(IResolverContext context, DirectiveNode directive, string argument, long minimum = 1)
        => Number(context, directive, argument, minimum) is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    private static long? Number(IResolverContext context, DirectiveNode directive, string argument, long minimum)
    {
        if (Value(context, directive, argument) is not IntValueNode integer)
        {
            return null;
        }

        var value = long.Parse(integer.Value, CultureInfo.InvariantCulture);

        return value >= minimum
            ? value
            : throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"`@athena({argument}:)` must be at least {minimum}.")
                .SetCode(AthenaErrorCodes.ArgumentOutOfRange)
                .Build());
    }
}

/// <summary>
/// Sets limits for a request from the server's side: from a header behind a gateway, from the claims of the
/// user, from a plan. It is asked once per request, by the first Athena query a resolver creates.
/// </summary>
public interface IAthenaRequestLimitsProvider
{
    /// <summary>The limits of the request, <c>null</c> for none. They narrow the options like the directive does.</summary>
    AthenaRequestLimits? GetLimits(IResolverContext context);
}

/// <summary>Which arguments the directive <c>@athena</c> has. An argument that is off is not in the schema.</summary>
public sealed class AthenaDirectiveOptions
{
    /// <summary><c>timeout</c>: seconds for the Athena queries of the request altogether.</summary>
    public bool Timeout { get; set; } = true;

    /// <summary><c>maxScannedBytes</c>: the bytes the request may scan.</summary>
    public bool MaxScannedBytes { get; set; } = true;

    /// <summary><c>maxQueries</c>: the number of Athena queries of the request.</summary>
    public bool MaxQueries { get; set; } = true;

    /// <summary><c>maxAge</c>: the age in seconds a result may have.</summary>
    public bool MaxAge { get; set; } = true;

    /// <summary>
    /// <c>priority</c>: the class of the queue of the gateway for the request (PERF-14). Only there when the server has a class that a client
    /// may choose (<see cref="AthenaPriorityClass.ClientSelectable"/>); a class more urgent than the server's is refused.
    /// </summary>
    public bool Priority { get; set; } = true;

    /// <summary><c>strict</c>: a <c>take</c> or <c>skip</c> above the limits of the server is an error, not lowered.</summary>
    public bool Strict { get; set; } = true;

    /// <summary><c>asOf</c>: the moment the Iceberg tables of the request are read at (<see cref="AthenaOptions.ConsistentRead"/>).</summary>
    public bool AsOf { get; set; } = true;

    /// <summary>
    /// <c>explain</c>: the response carries the statements and plans of the request (GQL-14). Off by default; who may use it
    /// is decided by <c>AddAthenaExplain</c>.
    /// </summary>
    public bool Explain { get; set; }

    /// <summary><c>dryRun</c>: the statements are written but not sent to Athena. Off by default, allowed like <see cref="Explain"/>.</summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// <c>statistics</c>: the client asks for the statistics of the request in the response (OBS-12). Off by default; whether the
    /// statistics are shown to the request is decided by the rule of <c>AddAthenaStatistics(request =&gt; ...)</c>, which is told
    /// whether the client asked. Without a rule the argument changes nothing.
    /// </summary>
    public bool Statistics { get; set; }
}

internal sealed class AthenaDirectiveType(AthenaDirectiveOptions options) : DirectiveType
{
    public const string DirectiveName = "athena";
    public const string Timeout = "timeout";
    public const string MaxScannedBytes = "maxScannedBytes";
    public const string MaxQueries = "maxQueries";
    public const string MaxAge = "maxAge";
    public const string Strict = "strict";
    public const string AsOf = "asOf";
    public const string Explain = "explain";
    public const string DryRun = "dryRun";
    public const string Statistics = "statistics";
    public const string Priority = "priority";

    protected override void Configure(IDirectiveTypeDescriptor descriptor)
    {
        descriptor
            .Name(DirectiveName)
            .Description("Limits the Athena work of the operation. The server's limits stay: the smaller of the two applies.")
            .Location(Types.DirectiveLocation.Query | Types.DirectiveLocation.Mutation);

        if (options.Timeout)
        {
            descriptor.Argument(Timeout).Type<IntType>().Description("Seconds the Athena queries of the operation may take altogether.");
        }

        if (options.MaxScannedBytes)
        {
            descriptor.Argument(MaxScannedBytes).Type<LongType>().Description("Bytes the operation may have Athena scan.");
        }

        if (options.MaxQueries)
        {
            descriptor.Argument(MaxQueries).Type<IntType>().Description("Athena queries the operation may run.");
        }

        if (options.MaxAge)
        {
            descriptor.Argument(MaxAge).Type<IntType>().Description("Seconds old a result may be; 0 asks for fresh data.");
        }

        if (options.AsOf)
        {
            descriptor.Argument(AsOf).Type<DateTimeType>()
                .Description("The moment the Iceberg tables of the operation are read at, the same for all its queries; within the limits the server sets.");
        }

        if (options.Explain)
        {
            descriptor.Argument(Explain).Type<BooleanType>()
                .Description("The response carries the SQL of the operation, and the plan of Athena where the server allows it.");
        }

        if (options.DryRun)
        {
            descriptor.Argument(DryRun).Type<BooleanType>()
                .Description("The SQL is written and checked but not sent to Athena: the fields get no rows.");
        }

        if (options.Statistics)
        {
            descriptor.Argument(Statistics).Type<BooleanType>()
                .Description("The response carries the statistics of the operation (queries, bytes scanned, time) where the server allows it.");
        }

        // The enum has a value for every class a client may choose; without one it would have none.
        if (options.Priority && AthenaPriorities.Selectable(descriptor.Extend().Context.Services).Count > 0)
        {
            descriptor.Argument(Priority).Type<AthenaPriorityType>()
                .Description("The class of the queue of the gateway the operation runs in; never more urgent than the server gave it.");
        }

        if (options.Strict)
        {
            descriptor.Argument(Strict).Type<BooleanType>()
                .Description("A `take` or `skip` above the limits of the server is an error instead of being lowered.");
        }
    }
}
