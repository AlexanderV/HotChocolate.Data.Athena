using Demo.Api.Domain.Model;
using HotChocolate.Data;
using HotChocolate.Data.Athena;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace Demo.Api.Domain;

public class Query
{
    private const string PricesTable = "prices";
    private const string OffersTable = "offers";

    // -- The prices as they are in the file: the client chooses the fields, the filter, the order and the page ------------

    [UseAthenaArguments]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The prices of the AWS price list (the table prices, 7.8 million rows). `where`, `order`, `skip`, `take`, `distinct`, `sample` come from the request.")]
    public IExecutable<Price> GetPrices(IResolverContext context) => context.AthenaQuery<Price>(PricesTable);

    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The prices in pages by offset, with the total count.")]
    public Task<CollectionSegment<Price>> GetPricePages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Price>(PricesTable).ToCollectionSegmentAsync(context, ct);

    [UsePaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The prices in pages by cursor (keyset): every page costs the same however deep it is.")]
    public Task<Connection<Price>> GetPriceConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Price>(PricesTable).ToConnectionAsync(context, ct);

    [UseAthenaAggregation<Price>]
    [GraphQLDescription("Groups of the prices: the client names the keys (`groupBy`, `valueBuckets`), the functions and the `having`.")]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetPricesAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Price>(PricesTable).ExecuteAsync(ct);

    [UseAthenaAggregation<Price>(Connection = true)]
    [GraphQLDescription("The same groups in pages by cursor.")]
    public Task<Connection<AthenaAggregateRow>> GetPricesAggregateConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Price>(PricesTable).ToConnectionAsync(context, ct);

    // -- The price list of Frankfurt, one row per SKU ---------------------------------------------------------------------

    [UseAthenaArguments]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The price list of Frankfurt: one row per SKU with the attributes of the product and the prices of the main terms side by side (the table offers, 95 thousand rows).")]
    public IExecutable<Offer> GetOffers(IResolverContext context) => context.AthenaQuery<Offer>(OffersTable);

    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The offers in pages by offset, with the total count.")]
    public Task<CollectionSegment<Offer>> GetOfferPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Offer>(OffersTable).ToCollectionSegmentAsync(context, ct);

    [UsePaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The offers in pages by cursor (keyset).")]
    public Task<Connection<Offer>> GetOfferConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Offer>(OffersTable).ToConnectionAsync(context, ct);

    [UseAthenaAggregation<Offer>]
    [GraphQLDescription("Groups of the offers: the client names the keys (`groupBy`, `valueBuckets`), the functions and the `having`. The prices are in US dollars per hour.")]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetOffersAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Offer>(OffersTable).ExecuteAsync(ct);

    [UseAthenaAggregation<Offer>(Connection = true)]
    [GraphQLDescription("The same groups in pages by cursor.")]
    public Task<Connection<AthenaAggregateRow>> GetOffersAggregateConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Offer>(OffersTable).ToConnectionAsync(context, ct);

    // -- Reports the server describes in C#: windows, ranks and ratios over the groups --------------------------------------

    [UseOffsetPaging]
    [UseFiltering(typeof(Offer))]
    [UseSorting]
    [GraphQLDescription("The series of instance types against their family: the price of a vCPU, the cheapest type, the place in the family and the difference from the family average. `where` filters the offers that are counted (a system, a tenancy, a generation).")]
    public Task<CollectionSegment<SeriesEconomics>> GetSeriesEconomics(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregate<Offer, SeriesEconomics>(OffersTable, g => g
            .Key(r => r.Family, s => s.Family)
            .Key(r => r.Series, s => s.Series)
            .Count(r => r.Skus)
            .Avg(r => r.AvgPrice, s => s.OnDemand)
            .Avg(r => r.AvgPerVcpu, s => s.PricePerVcpu)
            .MinBy(r => r.CheapestType, s => s.InstanceType, s => s.PricePerVcpu)
            .Rank(r => r.RankInFamily, w => w.PartitionBy(r => r.Family).OrderBy(r => r.AvgPerVcpu))
            .WindowAvg(r => r.FamilyAvgPerVcpu, r => r.AvgPerVcpu, w => w.PartitionBy(r => r.Family))
            .Compute(r => r.VsFamily, r => r.AvgPerVcpu / r.FamilyAvgPerVcpu - 1)).ToCollectionSegmentAsync(context, ct);

    [UseOffsetPaging]
    [UseFiltering(typeof(Offer))]
    [UseSorting]
    [GraphQLDescription("The three cheapest series of every family by the price of a vCPU: a condition on the result of a window.")]
    public Task<CollectionSegment<CheapestSeries>> GetCheapestSeries(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregate<Offer, CheapestSeries>(OffersTable, g => g
            .Key(r => r.Family, s => s.Family)
            .Key(r => r.Series, s => s.Series)
            .Avg(r => r.AvgPerVcpu, s => s.PricePerVcpu)
            .Rank(r => r.RankInFamily, w => w.PartitionBy(r => r.Family).OrderBy(r => r.AvgPerVcpu))
            .WhereResult(r => r.RankInFamily <= 3)).ToCollectionSegmentAsync(context, ct);

    [UseOffsetPaging]
    [UseFiltering(typeof(Offer))]
    [UseSorting]
    [GraphQLDescription("The price of every size of a series against the next smaller size: does the price double when the size doubles?")]
    public Task<CollectionSegment<SizeStep>> GetSizeSteps(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregate<Offer, SizeStep>(OffersTable, g => g
            .Key(r => r.Series, s => s.Series)
            .Key(r => r.InstanceType, s => s.InstanceType)
            .Key(r => r.Vcpu, s => s.Vcpu)
            .Avg(r => r.Price, s => s.OnDemand)
            .Lag(r => r.Previous, r => r.Price, w => w.PartitionBy(r => r.Series).OrderBy(r => r.Vcpu))
            .Compute(r => r.Ratio, r => r.Price / r.Previous)
            .Compute(r => r.PerVcpu, r => r.Price / r.Vcpu)
            .WindowAvg(r => r.SeriesAvgPerVcpu, r => r.PerVcpu, w => w.PartitionBy(r => r.Series))).ToCollectionSegmentAsync(context, ct);

    [UseOffsetPaging]
    [UseFiltering(typeof(Offer))]
    [UseSorting]
    [GraphQLDescription("Instance types in quartiles by the price of a vCPU, with the percent rank and the cumulative distribution.")]
    public Task<CollectionSegment<PriceTier>> GetPriceTiers(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregate<Offer, PriceTier>(OffersTable, g => g
            .Key(r => r.InstanceType, s => s.InstanceType)
            .Key(r => r.Family, s => s.Family)
            .Avg(r => r.PerVcpu, s => s.PricePerVcpu)
            .Ntile(r => r.Quartile, 4, w => w.OrderBy(r => r.PerVcpu))
            .PercentRank(r => r.PercentRank, w => w.OrderBy(r => r.PerVcpu))
            .CumeDist(r => r.CumeDist, w => w.OrderBy(r => r.PerVcpu))).ToCollectionSegmentAsync(context, ct);

    // -- A select of the server as a table (SRC-11) --------------------------------------------------------------------------

    [UseOffsetPaging]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("What a reservation saves, per decoded term: for every SKU the hourly rate plus the upfront payment spread over the hours of the term, against the on-demand price of the same SKU. The whole price table is read, with a join to the terms and a pivot of the charges.")]
    public Task<CollectionSegment<TermSaving>> GetTermSavings(IResolverContext context, CancellationToken ct)
        => context.AthenaSql<TermSaving>(
            """
            WITH od AS (
                SELECT sku, priceperunit_usd AS price
                FROM prices
                WHERE termtype = 'OnDemand' AND pricekey = '6YS6EN2CT7' AND priceperunit_usd > 0
            ),
            rs AS (
                SELECT sku, termkey,
                       sum(CASE WHEN pricekey = '6YS6EN2CT7' THEN priceperunit_usd ELSE 0 END) AS hourly,
                       sum(CASE WHEN pricekey = '2TG2D8R56U' THEN priceperunit_usd ELSE 0 END) AS upfront
                FROM prices
                WHERE termtype = 'Reserved'
                GROUP BY sku, termkey
            )
            SELECT t.term_key AS termkey, t.label AS label, t.offering_class AS offeringclass, t.lease_years AS leaseyears,
                   t.payment_option AS paymentoption, count(*) AS skus,
                   avg((rs.hourly + rs.upfront / (8760.0 * t.lease_years)) / od.price) AS avgratio,
                   approx_percentile((rs.hourly + rs.upfront / (8760.0 * t.lease_years)) / od.price, 0.5) AS medianratio,
                   min((rs.hourly + rs.upfront / (8760.0 * t.lease_years)) / od.price) AS bestratio,
                   max((rs.hourly + rs.upfront / (8760.0 * t.lease_years)) / od.price) AS worstratio
            FROM rs
            JOIN od ON od.sku = rs.sku
            JOIN terms t ON t.term_key = rs.termkey
            WHERE t.decoded
            GROUP BY t.term_key, t.label, t.offering_class, t.lease_years, t.payment_option
            """).ToCollectionSegmentAsync(context, ct);

    [UseOffsetPaging]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The on-demand price of a type with Linux, Windows, RHEL and SUSE side by side, for ordinary hours on shared hosts without pre-installed software, with the premium of the paid systems over Linux.")]
    public Task<CollectionSegment<OsPremium>> GetOsPremiums(IResolverContext context, CancellationToken ct)
        => context.AthenaSql<OsPremium>(
            """
            SELECT instancetype, vcpu, memorygib, linux, windows, rhel, suse,
                   windows / NULLIF(linux, 0) - 1 AS windowspremium,
                   rhel / NULLIF(linux, 0) - 1 AS rhelpremium
            FROM (
                SELECT instance_type AS instancetype, max(vcpu) AS vcpu, max(memory_gib) AS memorygib,
                       max(on_demand) FILTER (WHERE operating_system = 'Linux') AS linux,
                       max(on_demand) FILTER (WHERE operating_system = 'Windows') AS windows,
                       max(on_demand) FILTER (WHERE operating_system = 'RHEL') AS rhel,
                       max(on_demand) FILTER (WHERE operating_system = 'SUSE') AS suse
                FROM offers
                WHERE tenancy = 'Shared' AND capacity_status = 'Used' AND software = 'NA'
                GROUP BY instance_type
            )
            """).ToCollectionSegmentAsync(context, ct);

    // -- The contracts of the tables ------------------------------------------------------------------------------------------

    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The same prices with a contract: `termType` has to be restricted with eq or in.")]
    public Task<CollectionSegment<ContractPrice>> GetContractPrices(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<ContractPrice>(PricesTable).ToCollectionSegmentAsync(context, ct);

    [UseAthenaAggregation<ContractPrice>]
    [GraphQLDescription("Groups of the prices with the same contract.")]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetContractPricesAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<ContractPrice>(PricesTable).ExecuteAsync(ct);

    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    [GraphQLDescription("The offers with a contract on the size: `vcpu` has to be bounded from both sides, at most 16 apart.")]
    public Task<CollectionSegment<SizedOffer>> GetSizedOffers(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<SizedOffer>(OffersTable).ToCollectionSegmentAsync(context, ct);
}
