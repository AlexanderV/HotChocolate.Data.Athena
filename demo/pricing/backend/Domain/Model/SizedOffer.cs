using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// The same table as <see cref="Offer"/>, declared with a contract on the size: every query has to bound the number of vCPUs from both
/// sides, at most 16 apart. A table partitioned by a size class would behave the same way; here the guard shows how a bounded numeric range
/// is checked before the query is sent.
/// </summary>
public class SizedOffer
{
    [AthenaPartition(BoundedRange = true, MaxRange = 16)]
    [AthenaColumn("vcpu")]
    [GraphQLDescription("The partition column: the query has to bound it from both sides, at most 16 apart.")]
    public int? Vcpu { get; set; }

    [AthenaColumn("instance_type")]
    public string InstanceType { get; set; } = string.Empty;

    [AthenaColumn("operating_system")]
    public string OperatingSystem { get; set; } = string.Empty;

    [AthenaColumn("tenancy")]
    public string Tenancy { get; set; } = string.Empty;

    [AthenaColumn("memory_gib")]
    public double? MemoryGib { get; set; }

    [AthenaColumn("on_demand")]
    public double? OnDemand { get; set; }
}
