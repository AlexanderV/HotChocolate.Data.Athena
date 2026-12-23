using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the server fixes for the user of a request (<see cref="IAthenaUserSettingsProvider"/>): the settings of its
/// queries and the budget of its request. What is not set stays what the layers before it made.
/// </summary>
public sealed class AthenaUserSettings
{
    /// <summary>
    /// The settings of the query that is being created. They come after the global ones, those of the entity, of the
    /// field and of the operation, and before what the code of the resolver says (<c>.WithSettings(...)</c>).
    /// </summary>
    public AthenaSettings Query { get; set; } = new();

    /// <summary>
    /// The bytes all the queries of the request may scan together, instead of what the operation or
    /// <see cref="AthenaOptions.MaxScannedBytesPerRequest"/> says. A client may still narrow it with <c>@athena</c>.
    /// </summary>
    public long? MaxScannedBytesPerRequest { get; set; }

    /// <summary>The queries the request may run, instead of what the operation or <see cref="AthenaOptions.MaxQueriesPerRequest"/> says.</summary>
    public int? MaxQueriesPerRequest { get; set; }
}

/// <summary>What the function of <c>AddAthenaUserSettings</c> is told.</summary>
public sealed class AthenaUserSettingsContext
{
    internal AthenaUserSettingsContext(
        string? principal,
        AthenaOptions current,
        Type? entityType,
        string? fieldKey,
        string? operationHash,
        IServiceProvider services)
    {
        Principal = principal;
        Current = current;
        EntityType = entityType;
        FieldKey = fieldKey;
        OperationHash = operationHash;
        Services = services;
    }

    /// <summary>The tenant or user of the request (<see cref="IAthenaPrincipalProvider"/>), <c>null</c> for nobody in particular.</summary>
    public string? Principal { get; }

    /// <summary>
    /// The values the layers before the user made: global, entity, field and operation. A copy that belongs to this call:
    /// change it freely, nothing changes by it. To set a value, return it from the function.
    /// </summary>
    public AthenaOptions Current { get; }

    /// <summary>The entity of the query, <c>null</c> when the function is asked about the budget of the whole request.</summary>
    public Type? EntityType { get; }

    /// <summary>
    /// The GraphQL type and field of the query (<c>Query.orders</c>), <c>null</c> outside of a resolver
    /// (<see cref="IAthenaQueryFactory"/>) and when the function is asked about the budget of the whole request.
    /// </summary>
    public string? FieldKey { get; }

    /// <summary>The hash of the document of the operation (<see cref="AthenaOptions.Operations"/>), when there is one.</summary>
    public string? OperationHash { get; }

    /// <summary>The services of the request.</summary>
    public IServiceProvider Services { get; }
}

/// <summary>
/// Settings that depend on who asks. Registered as a scoped service, see <c>AddAthenaUserSettings</c>.
/// </summary>
public interface IAthenaUserSettingsProvider
{
    /// <summary>
    /// The settings of this user, <c>null</c> for none. It is called for every query a request creates and once for the
    /// budget of the request, so it has to be quick and to answer the same for the same user.
    /// </summary>
    AthenaUserSettings? GetSettings(AthenaUserSettingsContext context);
}

internal sealed class DelegateAthenaUserSettingsProvider(Func<AthenaUserSettingsContext, AthenaUserSettings?> resolve)
    : IAthenaUserSettingsProvider
{
    public AthenaUserSettings? GetSettings(AthenaUserSettingsContext context) => resolve(context);
}

internal static class AthenaUserLayer
{
    /// <summary>The layer of the user for a query, <c>null</c> when nothing asks for one.</summary>
    public static Func<AthenaOptions, AthenaSettings?>? For(IServiceProvider? services, Type? entityType, string? fieldKey, string? operationHash)
    {
        if (services?.GetService<IAthenaUserSettingsProvider>() is not { } provider)
        {
            return null;
        }

        var principal = services.GetService<AthenaRequestScope>()?.Principal;

        return current => Check(
            provider.GetSettings(new AthenaUserSettingsContext(principal, current.Clone(), entityType, fieldKey, operationHash, services)),
            principal,
            current)?.Query;
    }

    /// <summary>The budget the user has for the request, <c>null</c> without a provider.</summary>
    public static AthenaUserSettings? ForRequest(IServiceProvider? services, string? principal, AthenaOptions current, string? operationHash)
        => services?.GetService<IAthenaUserSettingsProvider>() is { } provider
            ? Check(provider.GetSettings(new AthenaUserSettingsContext(principal, current.Clone(), null, null, operationHash, services)), principal, current)
            : null;

    // What the function returns is checked like a layer in the options: a wrong value stops the query, not the host.
    private static AthenaUserSettings? Check(AthenaUserSettings? settings, string? principal, AthenaOptions options)
    {
        if (settings is null)
        {
            return null;
        }

        var failures = AthenaOptionsValidator.Check(settings, options);

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                $"The settings that {nameof(AthenaServiceCollectionExtensions.AddAthenaUserSettings)} gave for the principal \"{principal}\" are not valid: "
                + string.Join(' ', failures));
        }

        return settings;
    }
}
