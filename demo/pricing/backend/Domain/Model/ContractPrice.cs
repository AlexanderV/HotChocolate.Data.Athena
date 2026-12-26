using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// The same table as <see cref="Price"/>, declared with a partition contract: every query has to name the kind of the term with
/// <c>eq</c> or <c>in</c>. The file has no physical partitions, but the guard works the way it does on a table partitioned by
/// that column (or one with an injected partition projection), where a query without it scans everything or fails.
/// </summary>
public class ContractPrice
{
    [AthenaPartition(Equality = true)]
    [AthenaColumn("termtype")]
    [GraphQLDescription("The partition column: the query has to restrict it with eq or in (OnDemand, Reserved); a range or a pattern is not enough.")]
    public string TermType { get; set; } = string.Empty;

    [AthenaColumn("sku")]
    public string Sku { get; set; } = string.Empty;

    [AthenaColumn("termkey")]
    public string TermKey { get; set; } = string.Empty;

    [AthenaColumn("pricekey")]
    public string PriceKey { get; set; } = string.Empty;

    [AthenaColumn("priceperunit_usd")]
    public double PriceUsd { get; set; }
}
