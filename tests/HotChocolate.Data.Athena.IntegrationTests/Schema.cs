using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.IntegrationTests;

public class Query
{
    private const string Table = "memory.default.orders";

    [UseFiltering]
    [UseSorting]
    public IExecutable<Order> GetOrders(IResolverContext context, int? skip, int? take)
        => context.AthenaQuery<Order>(Table).Skip(skip).Take(take);

    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public Task<CollectionSegment<Order>> GetOrderPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).ToCollectionSegmentAsync(context, ct);

    [UsePaging(IncludeTotalCount = true, AllowBackwardPagination = false)]
    [UseSorting]
    public Task<Connection<Order>> GetOrderConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).ToConnectionAsync(context, o => o.Id, ct);

    [UseOffsetPaging(IncludeTotalCount = true)]
    public Task<CollectionSegment<Order>> GetDistinctOrders(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).Distinct().ToCollectionSegmentAsync(context, ct);

    [UsePaging(IncludeTotalCount = true)]
    [UseSorting]
    public Task<Connection<Order>> GetDistinctOrderConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).Distinct().ToConnectionAsync(context, o => o.Id, ct);

    public IExecutable<Order> GetSampledOrders(IResolverContext context)
        => context.AthenaQuery<Order>(Table).Sample(100);

    [UseFiltering(typeof(Order))]
    [UseSorting]
    public IExecutable<CustomerStats> GetCustomerStats(IResolverContext context)
        => context.AthenaAggregate<Order, CustomerStats>(Table, g => g
            .Key(s => s.Customer, o => o.Customer)
            .Count(s => s.Count)
            .Sum(s => s.Total, o => o.Amount)
            .Avg(s => s.AvgQty, o => o.Qty)
            .Max(s => s.MaxQty, o => o.Qty)
            .CountDistinct(s => s.Days, o => o.Day));

    // MIX-06: a table that the tests write to between two pages.
    [UsePaging(IncludeTotalCount = true)]
    public Task<Connection<Pin>> GetPins(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Pin>("iceberg.lake.pins").ToConnectionAsync(context, ct);

    [UseAthenaAggregation<Pin>(Connection = true)]
    public Task<Connection<AthenaAggregateRow>> GetPinsAggregateConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Pin>("iceberg.lake.pins").ToConnectionAsync(context, ct);

    // MIX-07: the same table as a list, as a list at a snapshot the client names, and as groups.
    public IExecutable<Pin> GetPinList(IResolverContext context) => context.AthenaQuery<Pin>("iceberg.lake.pins");

    public IExecutable<Pin> GetPinListAt(IResolverContext context, long version)
        => context.AthenaQuery<Pin>("iceberg.lake.pins").AsOfVersion(version);

    [UseAthenaAggregation<Pin>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetPinsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Pin>("iceberg.lake.pins").ExecuteAsync(ct);

    // MIX-05: the customer is not unique and may be missing, the customer with the id is unique.
    [UsePaging]
    [UseSorting]
    public Task<Connection<Order>> GetOrderKeyConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).ToConnectionAsync(context, o => new { o.Customer, o.Id }, ct);

    [UsePaging]
    [UseSorting]
    public Task<Connection<Order>> GetOrderConnectionBothWays(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).ToConnectionAsync(context, o => o.Id, ct);

    // MIX-09: the groups of the orders by customer carry the row of the customer and the orders of the group.
    [UseFiltering(typeof(Order))]
    [UseSorting]
    public IExecutable<CustomerGroup> GetCustomerGroups(IResolverContext context)
        => context.AthenaAggregate<Order, CustomerGroup>(Table, g => g
            .Key(s => s.Customer, o => o.Customer)
            .Count(s => s.Count)
            .Sum(s => s.Total, o => o.Amount));

    public IExecutable<CustomerStats> GetRollupStats(IResolverContext context, int minCount)
        => context.AthenaAggregate<Order, CustomerStats>(Table, g => g
            .Key(s => s.Customer, o => o.Customer)
            .Count(s => s.Count)
            .ApproxDistinct(s => s.Days, o => o.Day)
            .ApproxPercentile(s => s.AvgQty, o => o.Qty, 0.5)
            .Having(s => s.Count, AthenaComparison.GreaterThanOrEqual, minCount)
            .Rollup());

    [UseAthenaAggregation<Order>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetOrdersAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Order>(Table).ExecuteAsync(ct);

    // MIX-04: the groups in pages with cursors.
    [UseAthenaAggregation<Order>(Connection = true)]
    public Task<Connection<AthenaAggregateRow>> GetOrdersAggregateConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Order>(Table).ToConnectionAsync(context, ct);

    // MIX-10: the relations of the customer are fields of the keys of its groups.
    [UseAthenaAggregation<Customer>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetCustomersAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Customer>("memory.default.customers").ExecuteAsync(ct);

    [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.Sample)]
    [UseSorting]
    public IExecutable<Order> GetOrdersWithArguments(IResolverContext context) => context.AthenaQuery<Order>(Table);

    [UseFiltering]
    [UseSorting]
    public IExecutable<Customer> GetCustomers(IResolverContext context)
        => context.AthenaQuery<Customer>("memory.default.customers");

    // SRC-08: the server asks for the related rows in code.
    [UseSorting]
    public IExecutable<Customer> GetBigSpenders(IResolverContext context)
        => context.AthenaQuery<Customer>("memory.default.customers").WhereRelated(context, c => c.Orders, o => o.Amount > 15);

    [UseSorting]
    public IExecutable<Customer> GetCustomersWithoutBigOrders(IResolverContext context)
        => context.AthenaQuery<Customer>("memory.default.customers")
            .WhereRelated(context, c => c.Orders, o => o.Amount > 15, AthenaRelationMatch.None);

    // SRC-10: the rows of a table, one per element of an array.
    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public Task<CollectionSegment<OrderTag>> GetOrderTags(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<OrderTag>(Table).ToCollectionSegmentAsync(context, ct);

    [UseFiltering]
    [UseSorting]
    public IExecutable<KeptOrderTag> GetKeptOrderTags(IResolverContext context) => context.AthenaQuery<KeptOrderTag>(Table);

    [UseFiltering]
    [UseSorting]
    public IExecutable<BasketRow> GetBasketRows(IResolverContext context) => context.AthenaQuery<BasketRow>("memory.default.baskets");

    [UseAthenaAggregation<OrderTag>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetOrderTagsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<OrderTag>(Table).ExecuteAsync(ct);

    // SRC-11: a select of the server is the table; the client filters, sorts and pages on top of it.
    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public Task<CollectionSegment<CustomerSpend>> GetCustomerSpend(IResolverContext context, decimal minAmount, CancellationToken ct)
        => context.AthenaSql<CustomerSpend>(
            """
            SELECT c.name AS customer, sum(o.amount) AS total, count(*) AS orders
            FROM memory.default.orders o JOIN memory.default.customers c ON c.id = o.customer
            WHERE o.amount > {0}
            GROUP BY c.name
            """,
            minAmount).ToCollectionSegmentAsync(context, ct);

    // SRC-12
    [UseFiltering]
    [UseSorting]
    public IExecutable<Shipment> GetShipments(IResolverContext context) => context.AthenaQuery<Shipment>("memory.default.shipments");

    // SRC-14: computed columns with arguments.
    [UseFiltering]
    [UseSorting]
    public IExecutable<PricedOrder> GetPricedOrders(IResolverContext context) => context.AthenaQuery<PricedOrder>(Table);

    // SRC-15
    [UseFiltering]
    [UseSorting]
    public IExecutable<DirtyRow> GetDirtyRows(IResolverContext context) => context.AthenaQuery<DirtyRow>("memory.default.dirty_rows");

    [UseAthenaAggregation<DirtyRow>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetDirtyRowsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<DirtyRow>("memory.default.dirty_rows").ExecuteAsync(ct);

    [UseSorting]
    public IExecutable<Visit> GetVisits(IResolverContext context) => context.AthenaQuery<Visit>("memory.default.visits");

    [UseFiltering]
    [UseSorting]
    public IExecutable<Gadget> GetGadgets(IResolverContext context) => context.AthenaQuery<Gadget>("memory.default.gadgets");

    [UseSorting]
    public IExecutable<Basket> GetBaskets(IResolverContext context) => context.AthenaQuery<Basket>("memory.default.baskets");

    [UseFiltering]
    [UseSorting]
    public IExecutable<Calendar> GetCalendars(IResolverContext context) => context.AthenaQuery<Calendar>("memory.default.calendars");

    [UseFiltering]
    [UseSorting]
    public IExecutable<Moment> GetMoments(IResolverContext context) => context.AthenaQuery<Moment>("memory.default.moments");

    [UseFiltering]
    [UseSorting]
    public IExecutable<Envelope> GetEnvelopes(IResolverContext context) => context.AthenaQuery<Envelope>("memory.default.envelopes");

    [UseFiltering]
    [UseSorting]
    public IExecutable<Account> GetAccounts(IResolverContext context)
        => context.AthenaQuery<Account>("memory.default.accounts");

    [UseAthenaAggregation<Account>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetAccountsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Account>("memory.default.accounts").ExecuteAsync(ct);

    [UseFiltering]
    [UseSorting]
    public IExecutable<Metric> GetMetrics(IResolverContext context)
        => context.AthenaQuery<Metric>("memory.default.metrics");

    public IExecutable<Metric> GetNanMetrics(IResolverContext context)
        => context.AthenaQuery<Metric>("memory.default.metrics").WhereIn(m => m.Score, [double.NaN, double.NegativeInfinity]);

    [UseFiltering]
    [UseSorting]
    public IExecutable<HiddenClick> GetHiddenClicks(IResolverContext context)
        => context.AthenaQuery<HiddenClick>("iceberg.lake.clicks");

    // The memory connector has no partitions: the check is lifted, the predicates are what is tested.
    [UseFiltering]
    [UseSorting]
    public IExecutable<DailyFormatted> GetDailyFormatted(IResolverContext context)
        => context.AthenaQuery<DailyFormatted>("memory.default.daily").AllowFullScan();

    [UsePaging]
    [UseSorting]
    public Task<Connection<DailyFormatted>> GetDailyFormattedPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<DailyFormatted>("memory.default.daily").AllowFullScan().ToConnectionAsync(context, d => d.Id, ct);

    [UsePaging]
    [UseSorting]
    public Task<Connection<DailySplit>> GetDailySplitPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<DailySplit>("memory.default.daily").AllowFullScan().ToConnectionAsync(context, d => d.Id, ct);

    [UseFiltering]
    [UseSorting]
    public IExecutable<DailyEuropean> GetDailyEuropean(IResolverContext context)
        => context.AthenaQuery<DailyEuropean>("memory.default.daily").AllowFullScan();

    [UseFiltering]
    [UseSorting]
    public IExecutable<DailySplit> GetDailySplit(IResolverContext context)
        => context.AthenaQuery<DailySplit>("memory.default.daily").AllowFullScan();

    [UseFiltering]
    [UseSorting]
    public IExecutable<DailySplitText> GetDailySplitText(IResolverContext context)
        => context.AthenaQuery<DailySplitText>("memory.default.daily").AllowFullScan();

    [UseFiltering]
    [UseSorting]
    public IExecutable<Ticket> GetTickets(IResolverContext context)
        => context.AthenaQuery<Ticket>("memory.default.tickets");

    [UseAthenaAggregation<Ticket>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetTicketsAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Ticket>("memory.default.tickets").ExecuteAsync(ct);

    [UseAthenaArguments(AthenaArguments.TimeTravel | AthenaArguments.Sample)]
    [UseSorting]
    public IExecutable<LakeEvent> GetLakeEvents(IResolverContext context)
        => context.AthenaQuery<LakeEvent>("iceberg.lake.events");

    [UseFiltering]
    [UseSorting]
    public IExecutable<DatedOrder> GetDatedOrders(IResolverContext context)
        => context.AthenaQuery<DatedOrder>(Table);

    [UsePaging]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<PlainOrder>> GetPlainOrders(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<PlainOrder>(Table).ToConnectionAsync(context, o => o.Id, ct);

    [UseFiltering]
    [UseSorting]
    public IExecutable<Place> GetPlaces(IResolverContext context)
        => context.AthenaQuery<Place>("memory.default.places");

    [UseAthenaAggregation<Place>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetPlacesAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Place>("memory.default.places").ExecuteAsync(ct);

    [UseFiltering]
    [UseSorting]
    public IExecutable<Shape> GetShapes(IResolverContext context)
        => context.AthenaQuery<Shape>("memory.default.shapes");

    // MIX-01
    [UseFiltering]
    [UseSorting]
    public IExecutable<Route> GetRoutes(IResolverContext context)
        => context.AthenaQuery<Route>("memory.default.routes");

    // MIX-08: pages ordered by the fields of a row, of two rows, and of a table that the tests write to.
    [UsePaging]
    [UseSorting]
    public Task<Connection<Route>> GetRouteConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Route>("memory.default.routes").ToConnectionAsync(context, r => r.Id, ct);

    [UsePaging(IncludeTotalCount = true)]
    [UseSorting]
    public Task<Connection<NestPin>> GetNestPins(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<NestPin>("iceberg.lake.nest_pins").ToConnectionAsync(context, p => p.Id, ct);

    // MIX-02
    [UseAthenaAggregation<Route>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetRoutesAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Route>("memory.default.routes").ExecuteAsync(ct);

    // MIX-02: the keys and the values are fields of a row.
    public IExecutable<CityTotals> GetCityTotals(IResolverContext context)
        => context.AthenaAggregate<Order, CityTotals>(Table, g => g
            .Key(s => s.City, o => o.Address!.City)
            .Sum(s => s.Zips, o => o.Address!.Zip)
            .Count(s => s.Count));

    // TYPE-09
    [UseFiltering]
    [UseSorting]
    public IExecutable<PickLine> GetPickLines(IResolverContext context)
        => context.AthenaQuery<PickLine>("memory.default.pick_lines");

    // TYPE-09
    [UsePaging]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<PickLine>> GetPickLinePages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<PickLine>("memory.default.pick_lines").ToConnectionAsync(context, p => p.Id, ct);

    // TYPE-08: records without a constructor that has no parameters.
    [UseFiltering]
    [UseSorting]
    public IExecutable<TokenRecord> GetTokenRecords(IResolverContext context)
        => context.AthenaQuery<TokenRecord>("memory.default.tokens");

    // TYPE-08
    [UsePaging]
    [UseSorting]
    public Task<Connection<TokenRecord>> GetTokenRecordPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<TokenRecord>("memory.default.tokens").ToConnectionAsync(context, t => t.Id, ct);

    // TYPE-08
    public IExecutable<TokenRecordStats> GetTokenRecordStats(IResolverContext context)
        => context.AthenaAggregate<TokenRecord, TokenRecordStats>("memory.default.tokens", g => g.Count(s => s.Count));

    // TYPE-07
    [UseFiltering]
    [UseSorting]
    public IExecutable<Stamp> GetStamps(IResolverContext context)
        => context.AthenaQuery<Stamp>("memory.default.stamps");

    // TYPE-06
    [UseFiltering]
    [UseSorting]
    public IExecutable<Token> GetTokens(IResolverContext context)
        => context.AthenaQuery<Token>("memory.default.tokens");

    // TYPE-06: the same column, without saying that it is a uuid.
    [UseFiltering]
    public IExecutable<PlainToken> GetPlainTokens(IResolverContext context)
        => context.AthenaQuery<PlainToken>("memory.default.tokens");

    // TYPE-05
    [UseFiltering]
    [UseSorting]
    public IExecutable<Tick> GetTicks(IResolverContext context)
        => context.AthenaQuery<Tick>("memory.default.ticks");

    // TYPE-05: the same rows, a condition of the server written in code.
    public IExecutable<Tick> GetActiveTicks(IResolverContext context)
        => context.AthenaQuery<Tick>("memory.default.ticks").Where(t => t.Active && t.At >= new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero));

    // TYPE-05
    [UsePaging]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<Tick>> GetTickPages(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Tick>("memory.default.ticks").ToConnectionAsync(context, t => t.Id, ct);

    [UsePaging]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<Reading>> GetReadings(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Reading>("memory.default.readings").ToConnectionAsync(context, r => r.Id, ct);

    [UsePaging]
    [UseSorting]
    public Task<Connection<Reading>> GetDistinctReadings(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Reading>("memory.default.readings").Distinct().ToConnectionAsync(context, r => r.Id, ct);

    public IExecutable<Sale> GetSales(IResolverContext context)
        => context.AthenaQuery<Sale>(new AthenaTable("daily.sales", "dotted.schema", "memory"));

    public IExecutable<Totals> GetTotals(IResolverContext context)
        => context.AthenaAggregate<Order, Totals>(Table, g => g
            .Where(o => o.Day, "2024-01-15")
            .Count(t => t.Count)
            .Min(t => t.MinAmount, o => o.Amount));

    // GQL-16
    [UseSorting]
    public IExecutable<Order> GetOrdersByCustomer(IResolverContext context)
        => context.AthenaQuery<Order>(Table).OrderBy(o => o.Customer);

    [UsePaging]
    [UseSorting]
    public Task<Connection<Order>> GetNewestOrderConnection(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).OrderByDefault(o => o.Created, descending: true).ToConnectionAsync(context, ct);

    // AGG-05
    [UseSorting]
    public IExecutable<LedgerWindow> GetLedgerWindows(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerWindow>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .Key(r => r.Day, l => l.Day)
            .Sum(r => r.Total, l => l.Amount)
            .Rank(r => r.Position, w => w.PartitionBy(r => r.Account).OrderByDescending(r => r.Total))
            .WindowSum(r => r.Running, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day))
            .Lag(r => r.Previous, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day))
            .WindowAvg(r => r.Moving, r => r.Total, w => w.PartitionBy(r => r.Account).OrderBy(r => r.Day).Rows(1))
            .WindowSum(r => r.All, r => r.Total, w => w.PartitionBy(r => r.Account)));

    // AGG-25
    public IExecutable<LedgerMarked> GetLedgerMarked(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerMarked>("memory.default.ledger", g => g
            .Key(r => r.Note, l => l.Note)
            .Count(r => r.Count)
            .RolledUp(r => r.IsTotal, r => r.Note)
            .Rollup());

    // AGG-22
    [UseOffsetPaging(IncludeTotalCount = true)]
    [UseSorting]
    public Task<CollectionSegment<LedgerWindow>> GetLedgerTopDays(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregate<Ledger, LedgerWindow>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .Key(r => r.Day, l => l.Day)
            .Sum(r => r.Total, l => l.Amount)
            .Rank(r => r.Position, w => w.PartitionBy(r => r.Account).OrderByDescending(r => r.Total))
            .WhereResult(r => r.Position <= 2 && r.Total >= 15)).ToCollectionSegmentAsync(context, ct);

    public IExecutable<LedgerRolledUp> GetLedgerRolledUp(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerRolledUp>("memory.default.ledger", g => g
            .Key(r => r.AccountUpper, l => l.AccountUpper)
            .Count(r => r.Count)
            .WindowSum(r => r.Running, r => r.Count, w => w.OrderBy(r => r.AccountUpper, AthenaNullOrder.First))
            .Rollup());

    // AGG-06
    public IExecutable<LedgerConditions> GetLedgerConditions(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerConditions>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .Count(r => r.Count)
            .CountIf(r => r.Refunds, l => l.Kind == "refund")
            .CountIf(r => r.OkCount, l => l.Ok)
            .BoolAnd(r => r.AllOk, l => l.Ok)
            .BoolOr(r => r.AnyRefund, l => l.Kind == "refund")
            .Sum(r => r.SaleTotal, l => l.Amount).Filter(l => l.Kind == "sale")
            .Count(r => r.Big).Filter(l => l.Amount >= 30));

    // AGG-07
    public IExecutable<LedgerExtremes> GetLedgerExtremes(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerExtremes>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .MaxBy(r => r.Newest, l => l.Note, l => l.Day)
            .MinBy(r => r.Oldest, l => l.Note, l => l.Day)
            .MaxBy(r => r.Biggest, l => l.Id, l => l.Amount)
            .MinBy(r => r.Smallest, l => l.Id, l => l.Amount)
            .MaxBy(r => r.BiggestDay, l => l.Day, l => l.Amount));

    // AGG-08
    public IExecutable<LedgerCollected> GetLedgerCollected(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerCollected>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .ArrayAgg(r => r.TopIds, l => l.Id, l => l.Amount, descending: true, limit: 2)
            .ArrayAgg(r => r.Days, l => l.Day, l => l.Amount)
            .ListAgg(r => r.Notes, l => l.Note, l => l.Amount, " | ")
            .MapAgg(r => r.Amounts, l => l.Id, l => l.Amount)
            .ArrayAgg(r => r.Notes2, l => l.Note, l => l.Amount, skipNulls: true));

    // AGG-09
    [UseFiltering(typeof(Ledger))]
    [UseSorting]
    public IExecutable<LedgerRatios> GetLedgerRatios(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerRatios>("memory.default.ledger", g => RatioDescription(g));

    [UseFiltering(typeof(Ledger))]
    public IExecutable<LedgerRatios> GetLedgerRatioTotals(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerRatios>("memory.default.ledger", g => g
            .Sum(r => r.Total, l => l.Amount)
            .Count(r => r.Count)
            .CountIf(r => r.Refunds, l => l.Kind == "refund")
            .Compute(r => r.Average, r => r.Total / r.Count)
            .Compute(r => r.RefundRate, r => (double)r.Refunds / r.Count));

    public IExecutable<LedgerRatios> GetLedgerBigAverages(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerRatios>("memory.default.ledger", g => RatioDescription(g)
            .Having(r => r.Average, AthenaComparison.GreaterThan, 20));

    public IExecutable<LedgerLabels> GetLedgerLabels(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerLabels>("memory.default.ledger", g => g
            .Key(r => r.AccountUpper, l => l.AccountUpper)
            .Compute(r => r.Label, r => r.AccountUpper + "!")
            .Rollup());

    private static AthenaAggregateBuilder<Ledger, LedgerRatios> RatioDescription(AthenaAggregateBuilder<Ledger, LedgerRatios> g)
        => g.Key(r => r.Account, l => l.Account)
            .Sum(r => r.Total, l => l.Amount)
            .Count(r => r.Count)
            .CountIf(r => r.Refunds, l => l.Kind == "refund")
            .Compute(r => r.Average, r => r.Total / r.Count)
            .Compute(r => r.RefundRate, r => (double)r.Refunds / r.Count)
            .WindowSum(r => r.Grand, r => r.Total)
            .Compute(r => r.Share, r => r.Total / r.Grand)
            .Compute(r => r.Percent, r => Math.Round(r.Share!.Value * 100, 1))
            .Compute(r => r.Level, r => r.Count > 3 ? "many" : "few");

    // AGG-10
    [UseFiltering(typeof(Change))]
    public IExecutable<ChangeStats> GetAllChangeStats(IResolverContext context)
        => context.AthenaAggregate<Change, ChangeStats>("memory.default.changes", g => g
            .Key(r => r.Region, c => c.Region)
            .Count(r => r.Count)
            .Sum(r => r.Total, c => c.Amount));

    [UseFiltering(typeof(Change))]
    public IExecutable<ChangeStats> GetCurrentChangeStats(IResolverContext context)
        => context.AthenaAggregate<Change, ChangeStats>("memory.default.changes", g => g
            .LatestBy(c => c.Id, c => c.Version)
            .Key(r => r.Region, c => c.Region)
            .Count(r => r.Count)
            .Sum(r => r.Total, c => c.Amount));

    [UseFiltering(typeof(Change))]
    public IExecutable<ChangeStats> GetLiveChangeStats(IResolverContext context)
        => context.AthenaAggregate<Change, ChangeStats>("memory.default.changes", g => g
            .LatestBy(c => c.Id, c => c.Version)
            .WhereLatest(c => c.Op != "delete")
            .Key(r => r.Region, c => c.Region)
            .Count(r => r.Count)
            .Sum(r => r.Total, c => c.Amount));

    [UseAthenaAggregation<Change>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetChangesAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Change>("memory.default.changes")
            .LatestBy(c => c.Id, c => c.Version)
            .WhereLatest(c => c.Op != "delete")
            .ExecuteAsync(ct);

    // AGG-11
    public IExecutable<TagCount> GetTagCounts(IResolverContext context)
        => context.AthenaAggregate<Order, TagCount>(Table, g => g
            .KeyOfElements(r => r.Tag, o => o.Tags)
            .Count(r => r.Count));

    public IExecutable<TagCount> GetAllTagCounts(IResolverContext context)
        => context.AthenaAggregate<Order, TagCount>(Table, g => g
            .KeyOfElements(r => r.Tag, o => o.Tags, keepEmpty: true)
            .Count(r => r.Count));

    // AGG-12
    public IExecutable<LedgerSets> GetLedgerSets(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerSets>("memory.default.ledger", g => g
            .Key(r => r.Account, l => l.Account)
            .Key(r => r.Kind, l => l.Kind)
            .Count(r => r.Count)
            .GroupingSets([[r => r.Account, r => r.Kind], [r => r.Account], []]));

    public IExecutable<LedgerUpperSets> GetLedgerUpperSets(IResolverContext context)
        => context.AthenaAggregate<Ledger, LedgerUpperSets>("memory.default.ledger", g => g
            .Key(r => r.AccountUpper, l => l.AccountUpper)
            .Key(r => r.Kind, l => l.Kind)
            .Count(r => r.Count)
            .GroupingSets([[r => r.AccountUpper], [r => r.Kind]]));

    [UseAthenaAggregation<Ledger>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetLedgerAggregate(IResolverContext context, CancellationToken ct)
        => context.AthenaAggregation<Ledger>("memory.default.ledger").ExecuteAsync(ct);
}

public class LedgerConditions
{
    public string? Account { get; set; }

    public long Count { get; set; }

    public long Refunds { get; set; }

    public long OkCount { get; set; }

    public bool? AllOk { get; set; }

    public bool? AnyRefund { get; set; }

    public decimal? SaleTotal { get; set; }

    public long Big { get; set; }
}

public class LedgerExtremes
{
    public string? Account { get; set; }

    public string? Newest { get; set; }

    public string? Oldest { get; set; }

    public string? Biggest { get; set; }

    public string? Smallest { get; set; }

    public DateOnly? BiggestDay { get; set; }
}

public class LedgerCollected
{
    public string? Account { get; set; }

    public List<string>? TopIds { get; set; }

    public List<DateOnly>? Days { get; set; }

    public string? Notes { get; set; }

    public Dictionary<string, decimal>? Amounts { get; set; }

    public List<string>? Notes2 { get; set; }
}

public class LedgerRatios
{
    public string? Account { get; set; }

    public decimal? Total { get; set; }

    public long Count { get; set; }

    public long Refunds { get; set; }

    public double? Average { get; set; }

    public double? RefundRate { get; set; }

    public decimal? Grand { get; set; }

    public double? Share { get; set; }

    public double? Percent { get; set; }

    public string? Level { get; set; }
}

public class LedgerLabels
{
    public string? AccountUpper { get; set; }

    public string? Label { get; set; }
}

public class Change
{
    public string Id { get; set; } = string.Empty;

    public string? Region { get; set; }

    public string? Status { get; set; }

    public long Amount { get; set; }

    public int Version { get; set; }

    public string? Op { get; set; }
}

public class ChangeStats
{
    public string? Region { get; set; }

    public long Count { get; set; }

    public long? Total { get; set; }
}

public class TagCount
{
    public string? Tag { get; set; }

    public long Count { get; set; }
}

public class LedgerSets
{
    public string? Account { get; set; }

    public string? Kind { get; set; }

    public long Count { get; set; }
}

public class LedgerUpperSets
{
    public string? AccountUpper { get; set; }

    public string? Kind { get; set; }

    public long Count { get; set; }
}

public class Ledger
{
    public string Id { get; set; } = string.Empty;

    public string? Account { get; set; }

    public DateOnly Day { get; set; }

    public string? Kind { get; set; }

    public decimal Amount { get; set; }

    public int Qty { get; set; }

    public bool Ok { get; set; }

    public List<string>? Tags { get; set; }

    public string? Note { get; set; }

    [AthenaExpression("upper(\"account\")")]
    public string? AccountUpper { get; set; }
}

public class LedgerMarked
{
    public string? Note { get; set; }

    public long Count { get; set; }

    public bool IsTotal { get; set; }
}

public class LedgerWindow
{
    public string? Account { get; set; }

    public DateOnly Day { get; set; }

    public decimal? Total { get; set; }

    public long Position { get; set; }

    public decimal? Running { get; set; }

    public decimal? Previous { get; set; }

    public double? Moving { get; set; }

    public decimal? All { get; set; }
}

public class LedgerRolledUp
{
    public string? AccountUpper { get; set; }

    public long Count { get; set; }

    public long? Running { get; set; }
}

public class Order
{
    public string Id { get; set; } = string.Empty;

    public string? Day { get; set; }

    public string? Customer { get; set; }

    public decimal Amount { get; set; }

    public int Qty { get; set; }

    public DateTimeOffset Created { get; set; }

    public List<string>? Tags { get; set; }

    public Address? Address { get; set; }

    public List<Line>? Lines { get; set; }

    [AthenaExpression("upper(\"customer\")")]
    public string? CustomerUpper { get; set; }

    [AthenaRequires(nameof(Customer), nameof(Day))]
    public string GetCustomerDay() => $"{Customer}@{Day}";

    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id))]
    public Customer? CustomerInfo { get; set; }

    // SRC-09: the customer is read together with the order.
    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id), Join = true)]
    public Customer? CustomerJoined { get; set; }

    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id), Join = true, UniqueKey = true)]
    public Customer? CustomerJoinedUnique { get; set; }

    // SRC-29: only the customers of the first tier are related.
    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id), Join = true, Predicate = "\"tier\" = 1")]
    public Customer? FirstTierCustomer { get; set; }

    // The key of this table is not unique: acme is there twice.
    [AthenaRelation("memory.default.dup_customers", nameof(Customer), nameof(DupCustomer.Id), Join = true)]
    public DupCustomer? DupJoined { get; set; }

    [AthenaRelation("memory.default.dup_customers", nameof(Customer), nameof(DupCustomer.Id), Join = true, UniqueKey = true)]
    public DupCustomer? DupJoinedUnique { get; set; }
}

public class DupCustomer
{
    public string Id { get; set; } = string.Empty;

    public string? Name { get; set; }
}

public class Customer
{
    public string Id { get; set; } = string.Empty;

    public string? Name { get; set; }

    public int Tier { get; set; }

    [AthenaRelation("memory.default.orders", nameof(Id), nameof(Order.Customer))]
    [UseFiltering]
    [UseSorting]
    public List<Order> Orders { get; set; } = [];

    // MIX-08: the connection of the orders of the customer, ordered by a field of the address.
    [AthenaRelation("memory.default.orders", nameof(Id), nameof(Order.Customer))]
    [UsePaging]
    [UseSorting]
    public Connection<Order> OrderConnection { get; set; } = null!;

    // SRC-29: only the orders above 15 are related.
    [AthenaRelation("memory.default.orders", nameof(Id), nameof(Order.Customer), Predicate = "\"amount\" > 15")]
    public List<Order> BigOrders { get; set; } = [];

    // SRC-03
    [AthenaRelation("memory.default.orders", nameof(Id), nameof(Order.Customer))]
    [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct)]
    [UseSorting]
    public List<Order> PagedOrders { get; set; } = [];

    [AthenaRelation("memory.default.orders", nameof(Id), nameof(Order.Customer), MaxPerParent = 1)]
    [UseAthenaArguments(AthenaArguments.Paging)]
    [UseSorting]
    public List<Order> TopOrder { get; set; } = [];

    // MIX-03: the count and the totals of the orders of the customer, one statement for all customers.
    [AthenaRelationAggregate<Order>("memory.default.orders", nameof(Id), nameof(Order.Customer))]
    public AthenaAggregateRow? OrderStats { get; set; }

    [AthenaRelationAggregate<Order>("memory.default.orders", nameof(Id), nameof(Order.Customer), Predicate = "\"amount\" > 15", Name = "BigOrderStats")]
    public AthenaAggregateRow? BigOrderStats { get; set; }
}

public class Metric
{
    public string Id { get; set; } = string.Empty;

    public double? Score { get; set; }

    public float? Ratio { get; set; }

    public List<double?>? History { get; set; }
}

[AthenaEnum(AthenaEnumStorage.Number)]
public enum TicketPriority
{
    Low = 1,
    Normal = 2,
    High = 3
}

public enum TicketStatus
{
    [System.Runtime.Serialization.EnumMember(Value = "open")]
    Open,

    [System.Runtime.Serialization.EnumMember(Value = "in-progress")]
    InProgress,

    [System.Runtime.Serialization.EnumMember(Value = "done")]
    Done
}

public class Ticket
{
    public string Id { get; set; } = string.Empty;

    public TicketPriority? Priority { get; set; }

    public TicketStatus? Status { get; set; }

    public List<TicketStatus>? Labels { get; set; }
}

public class HiddenClick
{
    public string Id { get; set; } = string.Empty;

    [AthenaPartition(Transform = AthenaPartitionTransform.Day)]
    public DateTime? Ts { get; set; }

    [AthenaPartition(Transform = AthenaPartitionTransform.Bucket)]
    [AthenaColumn("user_id")]
    public long? UserId { get; set; }
}

public class DailyFormatted
{
    public string Id { get; set; } = string.Empty;

    [AthenaPartition(Format = "yyyy/MM/dd")]
    [AthenaColumn("dt")]
    public DateOnly? Date { get; set; }

    [AthenaExpression("substr(\"dt\", 1, 4)")]
    public string? Year { get; set; }
}

public class DailyEuropean
{
    public string Id { get; set; } = string.Empty;

    [AthenaPartition(Format = "dd.MM.yyyy")]
    [AthenaColumn("eu")]
    public DateOnly? Date { get; set; }
}

public class DailySplit
{
    public string Id { get; set; } = string.Empty;

    [AthenaPartition(Year = "year", Month = "month", Day = "day")]
    public DateOnly? Date { get; set; }
}

public class DailySplitText
{
    public string Id { get; set; } = string.Empty;

    [AthenaPartition(Year = "y", Month = "m", Day = "d", TextParts = true)]
    public DateOnly? Date { get; set; }
}

public class LakeEvent
{
    public string Id { get; set; } = string.Empty;

    public string? Kind { get; set; }
}

// The day of an order as a date: a filter on it is written with DATE '...' (API-21).
public class DatedOrder
{
    public string Id { get; set; } = string.Empty;

    [AthenaExpression("CAST(\"created\" AS DATE)")]
    public DateOnly? Date { get; set; }
}

// The timestamp without a zone as a DateTime.
public class PlainOrder
{
    public string Id { get; set; } = string.Empty;

    public DateTime Created { get; set; }
}

public class Place
{
    public string Id { get; set; } = string.Empty;

    [AthenaColumn(FixedLength = true)]
    public string? Code { get; set; }

    [AthenaColumn(FixedLength = true)]
    public List<string>? Codes { get; set; }

    public Origin? Origin { get; set; }
}

public class Origin
{
    [AthenaColumn(FixedLength = true)]
    public string? Country { get; set; }

    public string? City { get; set; }
}

// TYPE-09: the columns are named in snake_case, the fields of its row too.
[AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]
public class PickLine
{
    public string Id { get; set; } = string.Empty;

    public string? UserName { get; set; }

    public int LineNo { get; set; }

    public PickPrice? Price { get; set; }
}

[AthenaColumnNaming(AthenaColumnNaming.SnakeCase)]
public class PickPrice
{
    public decimal UnitPrice { get; set; }

    public string? CurrencyCode { get; set; }
}

// TYPE-08
public record TokenRecord(string Id, [property: AthenaColumn(Uuid = true)] Guid? Uid, Guid? Text);

// TYPE-08
public record TokenRecordStats(long Count);

// TYPE-07
public class Stamp
{
    public string Id { get; set; } = string.Empty;

    // timestamp(3): the wall clock
    public DateTime At { get; set; }

    // timestamp(3) with time zone
    [AthenaColumn("at_zone")]
    public DateTime? AtZone { get; set; }
}

// TYPE-06
public class Token
{
    public string Id { get; set; } = string.Empty;

    [AthenaColumn(Uuid = true)]
    public Guid? Uid { get; set; }

    public Guid? Text { get; set; }
}

public class PlainToken
{
    public string Id { get; set; } = string.Empty;

    [AthenaColumn("uid")]
    public Guid? Uid { get; set; }
}

// TYPE-05: columns that hold another type than their properties.
public class Tick
{
    public string Id { get; set; } = string.Empty;

    // bigint, epoch milliseconds
    [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
    public DateTimeOffset? At { get; set; }

    // varchar, 'Y' or 'N'
    [AthenaConverter(typeof(AthenaYesNoConverter))]
    public bool Active { get; set; }

    // varchar, 'yyyy-MM-dd'
    [AthenaConverter(typeof(AthenaDateTextConverter))]
    public DateOnly? Day { get; set; }
}

public class Shape
{
    public string Id { get; set; } = string.Empty;

    public Point? Point { get; set; }

    public List<Point>? Track { get; set; }

    public Price? Price { get; set; }

    // TYPE-03: a row an expression computes.
    [AthenaExpression("\"price\"")]
    public Price? PriceCopy { get; set; }
}

[AthenaRow(Positional = true)]
public class Point
{
    public double X { get; set; }

    public double Y { get; set; }
}

public class Price
{
    [AthenaColumn("unit_price")]
    public decimal UnitPrice { get; set; }

    public string? Currency { get; set; }
}

public class Reading
{
    public string Id { get; set; } = string.Empty;

    public double? Value { get; set; }

    // Float cannot carry NaN, the text can.
    [AthenaRequires(nameof(Value))]
    public string GetLabel() => Value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null";
}

public class Sale
{
    public string Id { get; set; } = string.Empty;

    [AthenaRelation("customers", nameof(Customer), nameof(IntegrationTests.Customer.Id), Database = "default", Catalog = "memory")]
    public Customer? CustomerInfo { get; set; }

    public string? Customer { get; set; }
}

public class Account
{
    public string Id { get; set; } = string.Empty;

    public AthenaDecimal? Balance { get; set; }

    public List<AthenaDecimal>? History { get; set; }

    public AthenaDecimal? Units { get; set; }
}

public class Basket
{
    public string Id { get; set; } = string.Empty;

    [UseAthenaArrayArguments]
    public List<string>? Items { get; set; }

    [UseAthenaArrayArguments]
    public List<long>? Quantities { get; set; }

    [UseAthenaArrayArguments]
    public List<BasketLine>? Lines { get; set; }
}

public class BasketLine
{
    public string? Sku { get; set; }

    public long Qty { get; set; }
}

public class Calendar
{
    public string Id { get; set; } = string.Empty;

    public DateOnly? Day { get; set; }

    public DateTimeOffset? Seen { get; set; }

    public DateTime? Created { get; set; }

    public List<DateOnly>? Days { get; set; }
}

public class Moment
{
    public string Id { get; set; } = string.Empty;

    public DateOnly? Day { get; set; }

    public DateTimeOffset? Seen { get; set; }

    public DateTime? Created { get; set; }

    public List<DateOnly>? Days { get; set; }
}

public class Envelope
{
    public string Id { get; set; } = string.Empty;

    [AthenaJsonField("userId", "$.user.id")]
    [AthenaJsonField("amount", "$.total", Type = typeof(long))]
    [AthenaJsonField("ratio", "$.stats.ratio", Type = typeof(double))]
    [AthenaJsonField("paid", "$.paid", Type = typeof(bool))]
    [AthenaJsonField("firstTag", "$.tags[0]")]
    [AthenaJsonField("quoted", "$[\"odd key\"]")]
    public string? Payload { get; set; }
}

public class Gadget
{
    public string Id { get; set; } = string.Empty;

    public Dictionary<string, string>? Attributes { get; set; }

    public Dictionary<string, long>? Counters { get; set; }
}

public class Visit
{
    public string Id { get; set; } = string.Empty;

    public DateTimeOffset? Seen { get; set; }

    public List<DateOnly?>? Days { get; set; }

    public Stay? Stay { get; set; }

    public List<TimeOnly>? Times { get; set; }

    public List<byte[]>? Hashes { get; set; }

    public Dictionary<string, Guid>? Badges { get; set; }

    public Slot? Slot { get; set; }

    public List<Slot?>? Slots { get; set; }
}

public class Stay
{
    public DateTime From { get; set; }

    public DateTimeOffset Until { get; set; }
}

public class Slot
{
    public TimeOnly? Opens { get; set; }

    public byte[]? Token { get; set; }

    public string? Note { get; set; }
}

public class Address
{
    public string? City { get; set; }

    public int Zip { get; set; }
}

// MIX-01
public class Route
{
    public string Id { get; set; } = string.Empty;

    public Leg? Leg { get; set; }
}

public class Leg
{
    [AthenaColumn("from_stop")]
    public Address? FromStop { get; set; }

    public double Km { get; set; }
}

public class Line
{
    public string? Sku { get; set; }

    public int Qty { get; set; }
}

public class CityTotals
{
    public string? City { get; set; }

    public long? Zips { get; set; }

    public long Count { get; set; }
}

// MIX-09
public class CustomerGroup
{
    public string? Customer { get; set; }

    public long Count { get; set; }

    public decimal? Total { get; set; }

    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id))]
    public Customer? Account { get; set; }

    [AthenaRelation("memory.default.orders", nameof(Customer), nameof(Order.Customer))]
    [UseAthenaArguments(AthenaArguments.Paging)]
    [UseSorting]
    public List<Order> Orders { get; set; } = [];

    [AthenaRelationAggregate<Order>("memory.default.orders", nameof(Customer), nameof(Order.Customer), Predicate = "\"amount\" > 15", Name = "BigOrderStats")]
    public AthenaAggregateRow? BigOrders { get; set; }
}

public class CustomerStats
{
    public string? Customer { get; set; }

    public long Count { get; set; }

    public decimal? Total { get; set; }

    public double? AvgQty { get; set; }

    public int? MaxQty { get; set; }

    public long Days { get; set; }
}

public class Totals
{
    public long Count { get; set; }

    public decimal? MinAmount { get; set; }
}

public class OrderTag
{
    public string Id { get; set; } = string.Empty;

    public string? Customer { get; set; }

    [AthenaUnnest("tags")]
    public string? Tag { get; set; }
}

public class KeptOrderTag
{
    public string Id { get; set; } = string.Empty;

    [AthenaUnnest("tags", KeepEmpty = true)]
    public string? Tag { get; set; }
}

// One row per line of a basket: the element is a row.
public class BasketRow
{
    public string Id { get; set; } = string.Empty;

    [AthenaUnnest("lines")]
    public BasketLine? Line { get; set; }
}

public class CustomerSpend
{
    public string? Customer { get; set; }

    public decimal Total { get; set; }

    public long Orders { get; set; }
}

public class Shipment
{
    public string Name { get; set; } = string.Empty;

    public string? Region { get; set; }

    public long Number { get; set; }

    [AthenaRelation("memory.default.parcels", "Region,Number", "Region,Number")]
    public List<Parcel> Parcels { get; set; } = [];

    [AthenaRelation("memory.default.depots", "Region,Number", "Region,Number", Join = true)]
    public Depot? Depot { get; set; }
}

public class Parcel
{
    public string Id { get; set; } = string.Empty;

    public string? Region { get; set; }

    public long Number { get; set; }
}

public class Depot
{
    public string Name { get; set; } = string.Empty;

    public string? Region { get; set; }

    public long Number { get; set; }
}

public class PricedOrder
{
    public string Id { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    [AthenaExpression("round(\"amount\" * {factor}, 2)")]
    [AthenaArgument("factor", typeof(decimal), Min = 0, Max = 10)]
    public decimal? AmountTimes { get; set; }

    [AthenaExpression("concat(\"id\", {suffix})")]
    [AthenaArgument("suffix", typeof(string), Default = "-x")]
    public string? Tag { get; set; }
}

public class DirtyRow
{
    public string Id { get; set; } = string.Empty;

    [AthenaColumn(TryCast = true)]
    public int? Qty { get; set; }

    [AthenaColumn(TryCast = true, CastType = "decimal(10, 2)")]
    public decimal? Price { get; set; }

    [AthenaColumn(TryCast = true)]
    public DateOnly? Day { get; set; }
}

// MIX-08
public class NestPin
{
    public string Id { get; set; } = string.Empty;

    public NestLoc? Loc { get; set; }
}

public class NestLoc
{
    public string? City { get; set; }

    public int Zip { get; set; }
}

public class Pin
{
    public string Id { get; set; } = string.Empty;

    public string? Zone { get; set; }

    public int N { get; set; }
}
