using HotChocolate.Data;
using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// The attributes of an EC2 product of the price list: the instance type with the system, the tenancy and the capacity status. The table is
/// the file price_products_temp.parquet (95,079 products of one region, eu-central-1, Frankfurt); every attribute is text in the file, so the
/// numbers (vCPU, memory) are read from the text by the engine.
/// </summary>
[AthenaTable("products")]
public class Product
{
    [AthenaKey]
    [AthenaColumn("sku")]
    [GraphQLDescription("The SKU of the price list: the key that joins the product to its prices.")]
    public string Sku { get; set; } = string.Empty;

    [AthenaColumn("instancetype")]
    [GraphQLDescription("The instance type, e.g. m6i.xlarge: the series (m6i) and the size (xlarge). 770 types.")]
    public string InstanceType { get; set; } = string.Empty;

    [AthenaColumn("instancefamily")]
    [GraphQLDescription("The family of the type by purpose: General purpose, Compute optimized, Memory optimized, Storage optimized, GPU instance and others.")]
    public string Family { get; set; } = string.Empty;

    [AthenaColumn("currentgeneration")]
    [GraphQLDescription("Yes for the current generation, No for the previous ones, as the text of the file.")]
    public string CurrentGeneration { get; set; } = string.Empty;

    [AthenaColumn("vcpu", TryCast = true)]
    [GraphQLDescription("The number of virtual CPUs. The file keeps it as text; the property reads it as a number, and the engine compares and sorts it as a number (TryCast).")]
    public int? Vcpu { get; set; }

    [AthenaColumn("memory")]
    [GraphQLDescription("The memory as the text of the file, e.g. 16 GiB.")]
    public string Memory { get; set; } = string.Empty;

    [AthenaColumn("storage")]
    [GraphQLDescription("The local storage as text: EBS only, or the number and size of the NVMe disks.")]
    public string Storage { get; set; } = string.Empty;

    [AthenaColumn("networkperformance")]
    [GraphQLDescription("The network performance as text: Up to 10 Gigabit, 25 Gigabit, 12500 Megabit and so on.")]
    public string NetworkPerformance { get; set; } = string.Empty;

    [AthenaColumn("physicalprocessor")]
    [GraphQLDescription("The processor: Intel Xeon, AMD EPYC or AWS Graviton, with the generation.")]
    public string PhysicalProcessor { get; set; } = string.Empty;

    [AthenaColumn("processorarchitecture")]
    [GraphQLDescription("64-bit, or 32-bit or 64-bit for the old types.")]
    public string ProcessorArchitecture { get; set; } = string.Empty;

    [AthenaColumn("tenancy")]
    [GraphQLDescription("Shared (a multi-tenant host), Dedicated (a dedicated instance), Host (a dedicated host) or NA.")]
    public string Tenancy { get; set; } = string.Empty;

    [AthenaColumn("operatingsystem")]
    [GraphQLDescription("The system the price includes: Linux, Windows, RHEL, Red Hat Enterprise Linux with HA, SUSE, Ubuntu Pro, or NA.")]
    public string OperatingSystem { get; set; } = string.Empty;

    [AthenaColumn("licensemodel")]
    [GraphQLDescription("No License required, Bring your own license, License Included - Infrastructure, or NA.")]
    public string LicenseModel { get; set; } = string.Empty;

    [AthenaColumn("preinstalledsw")]
    [GraphQLDescription("The pre-installed software the price includes: SQL Std, SQL Web, SQL Ent or NA.")]
    public string PreInstalledSoftware { get; set; } = string.Empty;

    [AthenaColumn("capacitystatus")]
    [GraphQLDescription("Used (an ordinary instance hour), AllocatedCapacityReservation (a reservation that is in use: the hour is already paid, the price is zero) or UnusedCapacityReservation (a reserved capacity that stands idle).")]
    public string CapacityStatus { get; set; } = string.Empty;

    [AthenaColumn("usagetype")]
    [GraphQLDescription("The usage type of the bill, e.g. EUC1-BoxUsage:m6i.xlarge.")]
    public string UsageType { get; set; } = string.Empty;

    [AthenaColumn("operation")]
    [GraphQLDescription("The operation of the bill, e.g. RunInstances or RunInstances:0002 (the code says the system and the license).")]
    public string Operation { get; set; } = string.Empty;

    [AthenaColumn("regioncode")]
    [GraphQLDescription("The region: eu-central-1 in every row of this file.")]
    public string RegionCode { get; set; } = string.Empty;

    // Computed columns.
    [AthenaExpression("\"currentgeneration\" = 'Yes'")]
    [GraphQLDescription("The current generation as a boolean. A computed column.")]
    public bool IsCurrentGeneration { get; set; }

    [AthenaExpression("TRY_CAST(regexp_extract(\"memory\", '([0-9.]+)', 1) AS double)")]
    [GraphQLDescription("The memory in GiB, read from the text by a regular expression. A computed column: it can be filtered, sorted and grouped by.")]
    public double? MemoryGib { get; set; }

    [AthenaExpression("regexp_extract(\"instancetype\", '^([a-z0-9-]+)\\.', 1)")]
    [GraphQLDescription("The series of the type: m6i for m6i.xlarge. A computed column.")]
    public string Series { get; set; } = string.Empty;

    // The prices of the product: one query for the prices of all products of the request, at most N rows of each (SRC-03).
    [AthenaRelation("prices", nameof(Sku), nameof(Price.Sku))]
    [UseAthenaArguments(AthenaArguments.Paging)]
    [UseFiltering]
    [UseSorting]
    public List<Price> Prices { get; set; } = [];

    // The count and the totals of the prices of each product: one grouped statement for all products (MIX-03).
    [AthenaRelationAggregate<Price>("prices", nameof(Sku), nameof(Price.Sku))]
    public AthenaAggregateRow? Stats { get; set; }
}
