using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

// The result types of the analytic fields that the server describes in C#. The client still chooses the filter of the source
// rows (`where`), the order, the page and the fields; the server chooses the keys, the functions and the windows.

/// <summary>The price of a series of instance types against the other series of its family.</summary>
public class SeriesEconomics
{
    public string Family { get; set; } = string.Empty;

    public string Series { get; set; } = string.Empty;

    [GraphQLDescription("How many SKUs of the selection the series has.")]
    public long Skus { get; set; }

    [GraphQLDescription("The average on-demand price per hour.")]
    public double? AvgPrice { get; set; }

    [GraphQLDescription("The average on-demand price of one vCPU per hour.")]
    public double? AvgPerVcpu { get; set; }

    [GraphQLDescription("The type of the series with the lowest price of a vCPU (min_by).")]
    public string? CheapestType { get; set; }

    [GraphQLDescription("The place of the series in its family by the price of a vCPU: 1 is the cheapest.")]
    public long RankInFamily { get; set; }

    [GraphQLDescription("The average price of a vCPU over the series of the family (a window over the groups).")]
    public double? FamilyAvgPerVcpu { get; set; }

    [GraphQLDescription("How much dearer (positive) or cheaper (negative) the series is than the average of its family, 0.1 is +10%.")]
    public double? VsFamily { get; set; }
}

/// <summary>The cheapest series of every family.</summary>
public class CheapestSeries
{
    public string Family { get; set; } = string.Empty;

    public string Series { get; set; } = string.Empty;

    public double? AvgPerVcpu { get; set; }

    [GraphQLDescription("The place of the series in its family by the price of a vCPU.")]
    public long RankInFamily { get; set; }
}

/// <summary>The price of a type against the next smaller type of its series, so the growth of the price with the size is visible.</summary>
public class SizeStep
{
    public string Series { get; set; } = string.Empty;

    public string InstanceType { get; set; } = string.Empty;

    public int? Vcpu { get; set; }

    [GraphQLDescription("The average on-demand price per hour of the type.")]
    public double? Price { get; set; }

    [GraphQLDescription("The price of the previous size of the series (lag over the number of vCPUs).")]
    public double? Previous { get; set; }

    [GraphQLDescription("The price against the previous size: 2 means the price doubled.")]
    public double? Ratio { get; set; }

    [GraphQLDescription("The price of one vCPU per hour.")]
    public double? PerVcpu { get; set; }

    [GraphQLDescription("The average price of a vCPU over the sizes of the series, so the sizes that are cheaper per vCPU than average stand out.")]
    public double? SeriesAvgPerVcpu { get; set; }
}

/// <summary>The quartile of an instance type by the price of a vCPU.</summary>
public class PriceTier
{
    public string InstanceType { get; set; } = string.Empty;

    public string Family { get; set; } = string.Empty;

    public double? PerVcpu { get; set; }

    [GraphQLDescription("1 is the cheapest quarter of the selection by the price of a vCPU, 4 is the dearest (ntile).")]
    public long Quartile { get; set; }

    [GraphQLDescription("The share of the types that are cheaper than this one, 0..1 (percent_rank).")]
    public double? PercentRank { get; set; }

    [GraphQLDescription("The share of the types that are not dearer than this one, 0..1 (cume_dist).")]
    public double? CumeDist { get; set; }
}

/// <summary>What a reservation saves: one row per decoded term, over the SKUs that have both the term and an on-demand price (a select of the server).</summary>
public class TermSaving
{
    public string TermKey { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string OfferingClass { get; set; } = string.Empty;

    public int LeaseYears { get; set; }

    public string PaymentOption { get; set; } = string.Empty;

    [GraphQLDescription("How many SKUs have this term and a positive on-demand price.")]
    public long Skus { get; set; }

    [GraphQLDescription("The average effective hourly cost against on-demand: the hourly rate plus the upfront payment spread over the hours of the term; 0.6 means 40% saved.")]
    public double? AvgRatio { get; set; }

    [GraphQLDescription("The median of the same ratio.")]
    public double? MedianRatio { get; set; }

    [GraphQLDescription("The best (lowest) ratio among the SKUs.")]
    public double? BestRatio { get; set; }

    [GraphQLDescription("The worst (highest) ratio among the SKUs.")]
    public double? WorstRatio { get; set; }
}

/// <summary>The price of the same instance type with different systems, side by side (a select of the server).</summary>
public class OsPremium
{
    public string InstanceType { get; set; } = string.Empty;

    public int? Vcpu { get; set; }

    public double? MemoryGib { get; set; }

    [GraphQLDescription("The on-demand price per hour with Linux.")]
    public double? Linux { get; set; }

    [GraphQLDescription("The same with Windows.")]
    public double? Windows { get; set; }

    [GraphQLDescription("The same with RHEL.")]
    public double? Rhel { get; set; }

    [GraphQLDescription("The same with SUSE.")]
    public double? Suse { get; set; }

    [GraphQLDescription("How much dearer Windows is than Linux, 0.3 is +30%.")]
    public double? WindowsPremium { get; set; }

    [GraphQLDescription("How much dearer RHEL is than Linux.")]
    public double? RhelPremium { get; set; }
}
