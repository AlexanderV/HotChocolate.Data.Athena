using HotChocolate.Data;
using HotChocolate.Data.Athena;
using HotChocolate.Types;

namespace Demo.Api.Domain.Model;

/// <summary>
/// What a term code of the price list means. The directory is made by the demo, not read from the file: the twelve main reserved codes
/// are decoded from the data (two classes, two lengths and three payment options, told apart by the number of SKUs and by the price against
/// the on-demand price of the same SKU), the other reserved codes are listed as not decoded.
/// </summary>
[AthenaTable("terms")]
public class Term
{
    [AthenaKey]
    [AthenaColumn("term_key")]
    [GraphQLDescription("The code of the term, the same as Price.termKey.")]
    public string TermKey { get; set; } = string.Empty;

    [AthenaColumn("term_type")]
    [GraphQLDescription("OnDemand or Reserved.")]
    public string TermType { get; set; } = string.Empty;

    [AthenaColumn("offering_class")]
    [GraphQLDescription("Decoded from the data: Standard (cheaper, fixed instance type) or Convertible (dearer, may be exchanged). Empty for the on-demand term and for the codes that are not decoded.")]
    public string? OfferingClass { get; set; }

    [AthenaColumn("lease_years")]
    [GraphQLDescription("Decoded from the data: the length of the commitment, 1 or 3 years.")]
    public int? LeaseYears { get; set; }

    [AthenaColumn("payment_option")]
    [GraphQLDescription("Decoded from the data: No Upfront (an hourly rate only), Partial Upfront (a payment at the start and a lower rate) or All Upfront (one payment, the hourly rate is zero).")]
    public string? PaymentOption { get; set; }

    [AthenaColumn("decoded")]
    [GraphQLDescription("False for the codes that are in the file but are not decoded: their SKUs are not among the products of Frankfurt, so there is nothing to compare them with.")]
    public bool Decoded { get; set; }

    [AthenaColumn("label")]
    [GraphQLDescription("The name of the term for people.")]
    public string Label { get; set; } = string.Empty;

    // At most N prices of each term (SRC-03) and the totals of each term (MIX-03).
    [AthenaRelation("prices", nameof(TermKey), nameof(Price.TermKey))]
    [UseAthenaArguments(AthenaArguments.Paging)]
    [UseFiltering]
    [UseSorting]
    public List<Price> Prices { get; set; } = [];

    [AthenaRelationAggregate<Price>("prices", nameof(TermKey), nameof(Price.TermKey))]
    public AthenaAggregateRow? Stats { get; set; }
}
