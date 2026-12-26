using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// The price list of Frankfurt in one row per SKU. The demo builds the table at the start from the two files: the attributes of the product
/// (numbers read from their text) and the prices of the main terms next to each other, so the client can group, filter and compare by them.
/// The hourly prices are in US dollars per hour; the all-upfront columns are the one-off payment for the whole term.
/// </summary>
public class Offer
{
    [AthenaKey]
    [AthenaColumn("sku")]
    [GraphQLDescription("The SKU of the price list.")]
    public string Sku { get; set; } = string.Empty;

    [AthenaColumn("instance_type")]
    [GraphQLDescription("The instance type, e.g. m6i.xlarge.")]
    public string InstanceType { get; set; } = string.Empty;

    [AthenaColumn("series")]
    [GraphQLDescription("The series of the type: m6i for m6i.xlarge.")]
    public string Series { get; set; } = string.Empty;

    [AthenaColumn("family")]
    [GraphQLDescription("The family of the type by purpose.")]
    public string Family { get; set; } = string.Empty;

    [AthenaColumn("current_generation")]
    [GraphQLDescription("Whether the type is of the current generation.")]
    public bool CurrentGeneration { get; set; }

    [AthenaColumn("vcpu")]
    [GraphQLDescription("The number of virtual CPUs.")]
    public int? Vcpu { get; set; }

    [AthenaColumn("memory_gib")]
    [GraphQLDescription("The memory in GiB.")]
    public double? MemoryGib { get; set; }

    [AthenaColumn("storage")]
    [GraphQLDescription("The local storage: EBS only or the NVMe disks.")]
    public string Storage { get; set; } = string.Empty;

    [AthenaColumn("network")]
    [GraphQLDescription("The network performance as text.")]
    public string Network { get; set; } = string.Empty;

    [AthenaColumn("processor")]
    [GraphQLDescription("The processor: Intel, AMD or Graviton, with the generation.")]
    public string Processor { get; set; } = string.Empty;

    [AthenaColumn("architecture")]
    [GraphQLDescription("The architecture of the processor.")]
    public string Architecture { get; set; } = string.Empty;

    [AthenaColumn("tenancy")]
    [GraphQLDescription("Shared, Dedicated, Host or NA.")]
    public string Tenancy { get; set; } = string.Empty;

    [AthenaColumn("operating_system")]
    [GraphQLDescription("The system the price includes: Linux, Windows, RHEL, SUSE and others.")]
    public string OperatingSystem { get; set; } = string.Empty;

    [AthenaColumn("software")]
    [GraphQLDescription("The pre-installed software of the price: SQL Std, SQL Web, SQL Ent or NA.")]
    public string Software { get; set; } = string.Empty;

    [AthenaColumn("license_model")]
    [GraphQLDescription("No License required, Bring your own license, License Included - Infrastructure or NA.")]
    public string LicenseModel { get; set; } = string.Empty;

    [AthenaColumn("capacity_status")]
    [GraphQLDescription("Used (an ordinary hour), AllocatedCapacityReservation (already paid, the price is zero) or UnusedCapacityReservation.")]
    public string CapacityStatus { get; set; } = string.Empty;

    [AthenaColumn("on_demand")]
    [GraphQLDescription("The on-demand price per hour, in US dollars.")]
    public double? OnDemand { get; set; }

    [AthenaColumn("std_1y_no_upfront")]
    [GraphQLDescription("The hourly rate of the reservation for 1 year, Standard, No Upfront. Empty when the SKU has no such reservation.")]
    public double? Std1yNoUpfront { get; set; }

    [AthenaColumn("std_3y_no_upfront")]
    [GraphQLDescription("The hourly rate of the reservation for 3 years, Standard, No Upfront.")]
    public double? Std3yNoUpfront { get; set; }

    [AthenaColumn("std_1y_all_upfront")]
    [GraphQLDescription("The one-off payment of the reservation for 1 year, Standard, All Upfront (the hourly rate is zero).")]
    public double? Std1yAllUpfront { get; set; }

    [AthenaColumn("std_3y_all_upfront")]
    [GraphQLDescription("The one-off payment of the reservation for 3 years, Standard, All Upfront.")]
    public double? Std3yAllUpfront { get; set; }

    // Computed columns: the engine calculates them, the client filters, sorts and groups by them like by any column.
    [AthenaExpression("\"on_demand\" * 730")]
    [GraphQLDescription("The on-demand price for a month of 730 hours. A computed column (SRC-07).")]
    public double? MonthlyOnDemand { get; set; }

    [AthenaExpression("\"on_demand\" / NULLIF(\"vcpu\", 0)")]
    [GraphQLDescription("The on-demand price of one vCPU per hour. A computed column.")]
    public double? PricePerVcpu { get; set; }

    [AthenaExpression("\"on_demand\" / NULLIF(\"memory_gib\", 0)")]
    [GraphQLDescription("The on-demand price of one GiB of memory per hour. A computed column.")]
    public double? PricePerGib { get; set; }

    [AthenaExpression("1 - \"std_1y_no_upfront\" / NULLIF(\"on_demand\", 0)")]
    [GraphQLDescription("The saving of the 1-year Standard No Upfront reservation against on-demand, 0.37 is 37%. A computed column.")]
    public double? Saving1y { get; set; }

    [AthenaExpression("1 - \"std_3y_no_upfront\" / NULLIF(\"on_demand\", 0)")]
    [GraphQLDescription("The saving of the 3-year Standard No Upfront reservation against on-demand. A computed column.")]
    public double? Saving3y { get; set; }

    [AthenaExpression("\"std_1y_all_upfront\" / NULLIF(\"on_demand\" * 730, 0)")]
    [GraphQLDescription("The months of on-demand use that cost as much as the 1-year All Upfront payment: after so many months the reservation is cheaper. A computed column.")]
    public double? BreakEvenMonths1y { get; set; }
}
