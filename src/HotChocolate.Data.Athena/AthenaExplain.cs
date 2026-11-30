using System.Security.Claims;

namespace HotChocolate.Data.Athena;

/// <summary>What a request may see of the statements the gateway writes for it (GQL-14).</summary>
public enum AthenaExplainAccess
{
    /// <summary>Nothing: <c>@athena(explain:)</c> and <c>@athena(dryRun:)</c> are refused.</summary>
    None,

    /// <summary>The statements with every value replaced by <c>?</c>, the way logs show them (SEC-06).</summary>
    Statements,

    /// <summary>
    /// The statements as they are sent, with the values of filters, row filters and masks, and the plan of <c>EXPLAIN</c>.
    /// For developers: it shows whatever the server put into the statement.
    /// </summary>
    Plan
}

/// <summary>Who asks for the statements of a request, see <c>AddAthenaExplain</c>.</summary>
/// <param name="Services">The services of the request.</param>
/// <param name="User">The user of the request, <c>null</c> when there is none.</param>
/// <param name="Principal">The principal of the request (<see cref="IAthenaPrincipalProvider"/>).</param>
/// <param name="Operation">The name of the operation, <c>null</c> for an anonymous one or when it is not known.</param>
public sealed record AthenaExplainRequest(IServiceProvider Services, ClaimsPrincipal? User, string? Principal, string? Operation);

internal sealed record AthenaExplainPolicy(Func<AthenaExplainRequest, AthenaExplainAccess> Access);
