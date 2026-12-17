using Amazon;
using Amazon.Athena;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tool;

/// <summary>Makes the catalog the tool reads the tables from: the one of the library, which asks the API of Athena and scans nothing.</summary>
public static class AthenaCatalogFactory
{
    /// <summary>The catalog of the region, the profile and the workgroup that the request names; the environment gives what it does not name.</summary>
    /// <exception cref="InvalidOperationException">The profile is not found.</exception>
    public static IAthenaTableCatalog Create(AthenaEntitiesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var config = new AmazonAthenaConfig();

        if (request.Region is not null)
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(request.Region);
        }

        AWSCredentials? credentials = null;

        if (request.Profile is not null && !new CredentialProfileStoreChain().TryGetAWSCredentials(request.Profile, out credentials))
        {
            throw new InvalidOperationException($"The profile `{request.Profile}` of the AWS credentials is not found.");
        }

        IAmazonAthena client = credentials is null ? new AmazonAthenaClient(config) : new AmazonAthenaClient(credentials, config);

        return new ServiceCollection()
            .AddSingleton(client)
            .AddAthenaGateway(o =>
            {
                o.Database = request.Database;
                o.Catalog = request.Catalog;
                o.WorkGroup = request.WorkGroup;
            })
            .BuildServiceProvider()
            .GetRequiredService<IAthenaTableCatalog>();
    }
}
