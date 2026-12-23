using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A set of <see cref="AthenaSampleMethod"/>s, as the server names the methods a client may choose with <c>sampleMethod</c>
/// (<see cref="AthenaArgumentPolicy.AllowedSampleMethods"/>). <see cref="None"/> allows no method.
/// </summary>
[Flags]
public enum AthenaSampleMethods
{
    /// <summary>No method: the client may not choose one.</summary>
    None = 0,

    /// <summary><see cref="AthenaSampleMethod.Bernoulli"/>.</summary>
    Bernoulli = 1,

    /// <summary><see cref="AthenaSampleMethod.System"/>.</summary>
    System = 2,

    /// <summary>Both methods.</summary>
    All = Bernoulli | System
}

/// <summary>The names of the methods of sampling in the schema and in the statement.</summary>
internal static class AthenaSampling
{
    public const string TypeName = "AthenaSampleMethod";

    /// <summary>The name of the method as GraphQL and SQL write it: <c>BERNOULLI</c>, <c>SYSTEM</c>.</summary>
    public static string Keyword(AthenaSampleMethod method) => method == AthenaSampleMethod.System ? "SYSTEM" : "BERNOULLI";

    public static bool Contains(AthenaSampleMethods set, AthenaSampleMethod method)
        => set.HasFlag(method == AthenaSampleMethod.System ? AthenaSampleMethods.System : AthenaSampleMethods.Bernoulli);

    public static IEnumerable<AthenaSampleMethod> Members(AthenaSampleMethods set)
        => Enum.GetValues<AthenaSampleMethod>().Where(method => Contains(set, method));
}

/// <summary>The enum of <c>sampleMethod</c> (SRC-28): the two methods that Trino and Athena sample with.</summary>
internal sealed class AthenaSampleMethodType : EnumType<AthenaSampleMethod>
{
    protected override void Configure(IEnumTypeDescriptor<AthenaSampleMethod> descriptor)
    {
        descriptor.Name(AthenaSampling.TypeName).Description("How `sample` picks the rows: TABLESAMPLE BERNOULLI or TABLESAMPLE SYSTEM.");
        descriptor.BindValuesExplicitly();

        descriptor.Value(AthenaSampleMethod.Bernoulli)
            .Name(AthenaSampling.Keyword(AthenaSampleMethod.Bernoulli))
            .Description("Picks every row with the probability of the percentage.");

        descriptor.Value(AthenaSampleMethod.System)
            .Name(AthenaSampling.Keyword(AthenaSampleMethod.System))
            .Description("Picks whole blocks of the data instead of single rows: the sample is coarser.");
    }
}
