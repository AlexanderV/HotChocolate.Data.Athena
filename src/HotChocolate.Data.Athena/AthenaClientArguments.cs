using System.Globalization;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads the arguments of <see cref="UseAthenaArgumentsAttribute"/> (or arguments with the same names that were
/// declared by hand) and applies them to a query under the <see cref="AthenaArgumentPolicy"/> of the field.
/// </summary>
internal static class AthenaClientArguments
{
    public static AthenaPrestoExecutable<T> Apply<T>(IResolverContext context, AthenaPrestoExecutable<T> query)
        where T : class
    {
        var policy = query.Options.Arguments;
        policy.Validate();

        var field = context.Selection.Field;
        var has = (string name) => field.Arguments.ContainsField(name);

        if (new[] { "skip", "take", "distinct", "asOf", "asOfVersion", "sample", AthenaArgumentFields.FullScan, AthenaArgumentFields.MaxAge }.Any(has))
        {
            query = query.ClientArgumentsRead();
        }

        if (has(AthenaArgumentFields.FullScan))
        {
            query = query.Revise(definition => FullScan(context, definition, policy));
        }

        if (has("skip") && context.ArgumentValue<int?>("skip") is { } skip)
        {
            Demand(policy.AllowSkip, "skip");
            query = query.Skip(skip);
        }

        if (has("take") && context.ArgumentValue<int?>("take") is { } take)
        {
            Demand(policy.AllowTake, "take");
            query = query.Take(take);
        }

        if (has("distinct"))
        {
            var distinct = context.ArgumentValue<bool?>("distinct");

            if (distinct is not null)
            {
                Demand(policy.AllowDistinct, "distinct");
            }

            if (distinct ?? policy.DefaultDistinct ?? false)
            {
                query = query.Distinct();
            }
        }

        var asOf = has("asOf") ? context.ArgumentValue<DateTimeOffset?>("asOf") : null;
        var version = has("asOfVersion") ? context.ArgumentValue<long?>("asOfVersion") : null;

        if (asOf is not null && version is not null)
        {
            // A table is read at one point of its history.
            throw AthenaException.Create("Use either `asOf` or `asOfVersion`, not both.");
        }

        if (asOf is { } moment)
        {
            Demand(policy.AllowAsOf, "asOf");
            CheckMoment(policy, moment, (context.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
            query = query.AsOf(moment);
        }

        if (version is { } snapshot)
        {
            Demand(policy.AllowAsOfVersion, "asOfVersion");

            if (policy.EarliestAsOf is not null || policy.AgeLimit is not null)
            {
                // The snapshot cannot be placed in time, so the bound of asOf would not hold for it.
                throw Refused(
                    AthenaErrorCodes.ArgumentNotAllowed,
                    "`asOfVersion` is not allowed while the time of `asOf` is limited: a snapshot has no known time.");
            }

            query = query.AsOfVersion(snapshot);
        }

        if (has(AthenaArgumentFields.MaxAge))
        {
            if (context.ArgumentValue<int?>(AthenaArgumentFields.MaxAge) is { } seconds)
            {
                Demand(policy.AllowMaxAge, AthenaArgumentFields.MaxAge);
                CheckMaxAge(policy, seconds);
                query = query.WithMaxAge(TimeSpan.FromSeconds(seconds));
            }
            else if (policy.DefaultMaxAge is { } age && age != Timeout.InfiniteTimeSpan)
            {
                query = query.WithMaxAge(age);
            }
        }

        // The method of sampling (SRC-28): the client's own, else the default of the server, else BERNOULLI as before.
        var chosen = has(AthenaArgumentFields.SampleMethod) ? context.ArgumentValue<AthenaSampleMethod?>(AthenaArgumentFields.SampleMethod) : null;

        if (chosen is { } method)
        {
            Demand(policy.AllowSampleMethod, AthenaArgumentFields.SampleMethod);
            CheckMethod(policy, method);
        }

        var sampled = false;

        if (has("sample"))
        {
            var how = chosen ?? policy.DefaultSampleMethod ?? AthenaSampleMethod.Bernoulli;

            if (context.ArgumentValue<double?>("sample") is { } sample)
            {
                Demand(policy.AllowSample, "sample");

                if (sample is not (> 0 and <= 100))
                {
                    throw AthenaException.Create("`sample` has to be within (0, 100] percent.");
                }

                CheckSample(policy, sample);
                query = query.Sample(sample, how);
                sampled = true;
            }
            else if (policy.DefaultSample is { } percent and > 0)
            {
                query = query.Sample(percent, how);
                sampled = true;
            }
        }

        if (chosen is not null && !sampled)
        {
            // A mistake of the query, not a rule of the server, so there is no ATHENA_* code. Ignoring the method would read the
            // whole table for a client that asked for a sample.
            throw AthenaException.Create("`sampleMethod` chooses how `sample` reads the table: there is no sample without `sample`.");
        }

        return query;
    }

    /// <summary>The client passed <c>fullScan: true</c> to this field (GQL-26); whether the server lets it is checked where the consent is taken.</summary>
    public static bool Consents(IResolverContext context)
        => context.Selection.Field.Arguments.ContainsField(AthenaArgumentFields.FullScan)
            && context.ArgumentValue<bool?>(AthenaArgumentFields.FullScan) is true;

    /// <summary>
    /// Takes the consent of the client to a full scan (GQL-26), or notes that it could have given it.
    /// </summary>
    /// <exception cref="GraphQLException">The server does not let the client consent here.</exception>
    public static AthenaQueryDefinition FullScan(IResolverContext context, AthenaQueryDefinition query, AthenaArgumentPolicy policy)
    {
        if (!context.Selection.Field.Arguments.ContainsField(AthenaArgumentFields.FullScan))
        {
            return query;
        }

        if (context.ArgumentValue<bool?>(AthenaArgumentFields.FullScan) is not true)
        {
            return query with { FullScanOffered = policy.AllowFullScan != false };
        }

        Demand(policy.AllowFullScan, AthenaArgumentFields.FullScan);

        return query with { AllowFullScan = true };
    }

    private static void Demand(bool? allowed, string argument)
    {
        if (allowed == false)
        {
            throw Refused(AthenaErrorCodes.ArgumentNotAllowed, $"The argument `{argument}` is not allowed here.");
        }
    }

    internal static void CheckMoment(AthenaArgumentPolicy policy, DateTimeOffset moment, DateTimeOffset now)
    {
        if (policy.EarliestAsOf is { } earliest && moment < earliest)
        {
            throw Refused(
                AthenaErrorCodes.ArgumentOutOfRange,
                $"`asOf` cannot be earlier than {earliest.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.");
        }

        if (policy.AgeLimit is { } age && now - moment > age)
        {
            throw Refused(AthenaErrorCodes.ArgumentOutOfRange, $"`asOf` cannot be more than {Describe(age)} in the past.");
        }
    }

    private static void CheckMaxAge(AthenaArgumentPolicy policy, int seconds)
    {
        if (seconds < 0)
        {
            throw Refused(AthenaErrorCodes.ArgumentOutOfRange, "`maxAge` must not be negative.");
        }

        if (policy.MinMaxAge is { } floor && seconds < floor.TotalSeconds)
        {
            throw Refused(
                AthenaErrorCodes.ArgumentOutOfRange,
                $"`maxAge` has to be at least {Math.Ceiling(floor.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds.");
        }
    }

    private static void CheckMethod(AthenaArgumentPolicy policy, AthenaSampleMethod method)
    {
        if (policy.AllowedSampleMethods is not { } allowed || AthenaSampling.Contains(allowed, method))
        {
            return;
        }

        var names = string.Join(", ", AthenaSampling.Members(allowed).Select(AthenaSampling.Keyword));

        throw Refused(
            AthenaErrorCodes.ArgumentNotAllowed,
            names.Length == 0
                ? "The argument `sampleMethod` is not allowed here."
                : $"`sampleMethod: {AthenaSampling.Keyword(method)}` is not allowed here. Allowed: {names}.");
    }

    private static void CheckSample(AthenaArgumentPolicy policy, double sample)
    {
        if (policy.LowestSample is { } low && sample < low)
        {
            throw Refused(
                AthenaErrorCodes.ArgumentOutOfRange,
                $"`sample` has to be at least {low.ToString("R", CultureInfo.InvariantCulture)} percent.");
        }

        if (policy.HighestSample is { } high && sample > high)
        {
            throw Refused(
                AthenaErrorCodes.ArgumentOutOfRange,
                $"`sample` has to be at most {high.ToString("R", CultureInfo.InvariantCulture)} percent.");
        }
    }

    private static string Describe(TimeSpan span)
        => span.Ticks % TimeSpan.TicksPerDay == 0 ? $"{span.Days} day(s)"
            : span.Ticks % TimeSpan.TicksPerHour == 0 ? $"{(long)span.TotalHours} hour(s)"
            : span.ToString("c", CultureInfo.InvariantCulture);

    private static AthenaException Refused(string code, string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(code).Build());
}
