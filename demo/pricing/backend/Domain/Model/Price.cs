using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// One price of the AWS price list for EC2: the price of one SKU under one term of one kind of charge, in US dollars.
/// The table is the file price_pricing_temp.parquet (7.8 million rows, 2.26 million SKUs) read in place by the engine. The SKUs of the
/// price list cover many regions; the attributes of a SKU (instance type, system, tenancy) are in <see cref="Product"/>, and only for
/// the 95 thousand SKUs of Frankfurt.
/// </summary>
public class Price
{
    [AthenaKey(Order = 1)]
    [AthenaColumn("sku")]
    [GraphQLDescription("The SKU of the price list: 16 characters, the identifier of one product (an instance type with a system, a tenancy and a region).")]
    public string Sku { get; set; } = string.Empty;

    [AthenaKey(Order = 2)]
    [AthenaColumn("termtype")]
    [GraphQLDescription("The kind of the term: OnDemand (pay by the hour, no commitment) or Reserved (a commitment for one or three years).")]
    public string TermType { get; set; } = string.Empty;

    [AthenaKey(Order = 3)]
    [AthenaColumn("termkey")]
    [GraphQLDescription("The code of the term in the price list. The directory `terms` says what the twelve main reserved codes mean; the file itself does not.")]
    public string TermKey { get; set; } = string.Empty;

    [AthenaKey(Order = 4)]
    [AthenaColumn("pricekey")]
    [GraphQLDescription("The code of the price inside the term: 6YS6EN2CT7 is the hourly rate, 2TG2D8R56U is the one-off (upfront) payment of a reservation; a few special SKUs have other codes.")]
    public string PriceKey { get; set; } = string.Empty;

    [AthenaColumn("priceperunit_usd")]
    [GraphQLDescription("The price in US dollars: per hour for the hourly rate, once for the upfront payment. The unit is not in the file (its column is empty in every row), it follows from the price key.")]
    public double PriceUsd { get; set; }

    // Computed columns: the engine calculates them, the client filters, sorts and groups by them like by any column.
    [AthenaExpression("CASE \"pricekey\" WHEN '6YS6EN2CT7' THEN 'Hourly' WHEN '2TG2D8R56U' THEN 'Upfront' ELSE 'Other' END")]
    [GraphQLDescription("The kind of the charge by the price key: Hourly, Upfront (a one-off payment of a reservation) or Other. A computed column (SRC-07): it can be a group key.")]
    public string Charge { get; set; } = string.Empty;

    [AthenaExpression("CASE WHEN \"pricekey\" = '6YS6EN2CT7' THEN \"priceperunit_usd\" * 730 END")]
    [GraphQLDescription("The hourly rate for a month of 730 hours; empty for the charges that are not hourly. A computed column.")]
    public double? MonthlyUsd { get; set; }

    // Relations: the row of the directory is read together with the price (a LEFT JOIN), so the client can also filter and sort by it.
    [AthenaRelation("products", nameof(Sku), nameof(Model.Product.Sku), Join = true)]
    public Product? Product { get; set; }

    [AthenaRelation("terms", nameof(TermKey), nameof(Model.Term.TermKey), Join = true)]
    public Term? Term { get; set; }
}
