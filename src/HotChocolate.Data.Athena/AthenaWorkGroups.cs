namespace HotChocolate.Data.Athena;

/// <summary>
/// The workgroups the gateway uses, as far as the server knows them before a query runs: the one of <see cref="AthenaOptions.WorkGroup"/>
/// (<c>primary</c> when none is set), those the server names in its settings (<see cref="AthenaOptions.PriorityClasses"/>,
/// <see cref="AthenaOptions.Entities"/>, <see cref="AthenaOptions.Fields"/>, <see cref="AthenaOptions.Operations"/>) and those it lists
/// itself (<see cref="AthenaWorkGroupCheckOptions.AdditionalWorkGroups"/>). The startup check of the workgroups (API-06) and the
/// readiness check (OBS-11) read the same set. What is decided while a query runs is not known: <c>WithWorkGroup</c>, <c>[AthenaSettings]</c>
/// and the answer of <c>AddAthenaUserSettings</c> name their workgroup in <see cref="AthenaWorkGroupCheckOptions.AdditionalWorkGroups"/> too.
/// </summary>
internal static class AthenaWorkGroups
{
    /// <summary>The names without repeats, the default workgroup first.</summary>
    public static IReadOnlyList<string> Used(AthenaOptions options)
        => new[] { options.WorkGroup ?? "primary" }
            .Concat(options.WorkGroupCheck.AdditionalWorkGroups)
            .Concat(options.PriorityClasses.Values.Select(c => c.WorkGroup))
            .Concat(options.Entities.Values.Select(l => l.WorkGroup))
            .Concat(options.Fields.Values.Select(l => l.WorkGroup))
            .Concat(options.Operations.Values.Select(o => o.Query.WorkGroup))
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}
