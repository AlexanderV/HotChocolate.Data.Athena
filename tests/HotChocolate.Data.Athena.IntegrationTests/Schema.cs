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

    [UsePaging]
    [UseSorting]
    public Task<Connection<Order>> GetOrderConnectionBothWays(IResolverContext context, CancellationToken ct)
        => context.AthenaQuery<Order>(Table).ToConnectionAsync(context, o => o.Id, ct);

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

    [UseAthenaArguments(AthenaArguments.Paging | AthenaArguments.Distinct | AthenaArguments.Sample)]
    [UseSorting]
    public IExecutable<Order> GetOrdersWithArguments(IResolverContext context) => context.AthenaQuery<Order>(Table);

    [UseFiltering]
    [UseSorting]
    public IExecutable<Customer> GetCustomers(IResolverContext context)
        => context.AthenaQuery<Customer>("memory.default.customers");

    public IExecutable<Totals> GetTotals(IResolverContext context)
        => context.AthenaAggregate<Order, Totals>(Table, g => g
            .Where(o => o.Day, "2024-01-15")
            .Count(t => t.Count)
            .Min(t => t.MinAmount, o => o.Amount));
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

    [AthenaRelation("memory.default.customers", nameof(Customer), nameof(IntegrationTests.Customer.Id))]
    public Customer? CustomerInfo { get; set; }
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
}

public class Address
{
    public string? City { get; set; }

    public int Zip { get; set; }
}

public class Line
{
    public string? Sku { get; set; }

    public int Qty { get; set; }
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
