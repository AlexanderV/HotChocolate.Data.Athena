using System.Reflection;
using Demo.Api.Domain.Model;
using HotChocolate.Data.Athena;

namespace Demo.Api.Security;

/// <summary>
/// The demo has no sign-in: the role comes from the header <c>X-Demo-Role</c>, and the front end sets it. What the roles may do is
/// decided here, on the server, with the policies the library offers: the client cannot widen its own access.
/// </summary>
public static class DemoRoles
{
    public const string Header = "X-Demo-Role";
    public const string FinOps = "finops";
    public const string Analyst = "analyst";
    public const string Engineer = "engineer";
    public const string Guest = "guest";

    public static string Of(IServiceProvider services)
    {
        var value = services.GetService<IHttpContextAccessor>()?.HttpContext?.Request.Headers[Header].ToString();

        return value is Analyst or Engineer or Guest ? value : FinOps;
    }

    public static bool IsRestricted(string role) => role is Engineer or Guest;

    public static IServiceCollection AddDemoPolicies(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();

        // The role is the principal of the gateway: the cache, the queue and the budgets keep the roles apart.
        services.AddAthenaPrincipal(Of);

        // SEC-04: columns the role may not read, filter by, sort by, group by or aggregate.
        services.AddScoped<IAthenaColumnAuthorizer, DemoColumnAuthorizer>();

        // SEC-10: the analyst (not the finops) sees a pseudonym of the SKU instead of the identifier, and can still group by it.
        services.AddAthenaColumnMask<Price, string>(
            p => p.Sku,
            AthenaColumnMask.Sql("to_hex(substr(md5(to_utf8({0})), 1, 6))"),
            when: sp => Of(sp) == Analyst);

        // SEC-03: the engineer and the guest read the on-demand prices and the current generation only, whatever the query asks for.
        services.AddAthenaRowFilter<Price>((filter, sp) =>
        {
            if (IsRestricted(Of(sp)))
            {
                filter.Where(p => p.TermType == "OnDemand");
            }
        });
        services.AddAthenaRowFilter<Offer>((filter, sp) =>
        {
            if (IsRestricted(Of(sp)))
            {
                filter.Where(o => o.CurrentGeneration);
            }
        });
        services.AddAthenaRowFilter<Product>((filter, sp) =>
        {
            if (IsRestricted(Of(sp)))
            {
                filter.Where(p => p.CurrentGeneration == "Yes");
            }
        });

        // TEN-04: limits and budgets of each role.
        services.AddAthenaUserSettings(context => context.Principal switch
        {
            Guest => new AthenaUserSettings
            {
                Query = { DefaultLimit = 10, MaxLimit = 20, MaxOffset = 100 },
                MaxScannedBytesPerRequest = 20L * 1024 * 1024,
                MaxQueriesPerRequest = 3
            },
            _ => null
        });

        // GQL-14: the guest may see the statements (values hidden) but not the plan.
        services.AddAthenaExplain(request => DemoRoles.Of(request.Services) == Guest ? AthenaExplainAccess.Statements : AthenaExplainAccess.Plan);

        return services;
    }
}

public sealed class DemoColumnAuthorizer(IHttpContextAccessor http) : IAthenaColumnAuthorizer
{
    // What the engineer does not see in the price list of Frankfurt: the prices of the reservations (the commitments). The savings
    // are computed columns over them, so they are closed as well (SEC-15).
    private static readonly HashSet<string> Commitments =
    [
        nameof(Offer.Std1yNoUpfront),
        nameof(Offer.Std3yNoUpfront),
        nameof(Offer.Std1yAllUpfront),
        nameof(Offer.Std3yAllUpfront)
    ];

    public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
    {
        var role = DemoRoles.Of(new HttpContextServices(http));

        if (!DemoRoles.IsRestricted(role))
        {
            return true;
        }

        // The savings of the reservations are the result of a select over the whole price table: closed as a whole.
        if (entityType == typeof(TermSaving))
        {
            return false;
        }

        return entityType == typeof(Offer) ? !Commitments.Contains(property.Name) : true;
    }

    private sealed class HttpContextServices(IHttpContextAccessor http) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IHttpContextAccessor) ? http : null;
    }
}
