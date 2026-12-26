using Amazon.Athena;
using Amazon.Athena.Model;
using Castle.DynamicProxy;

namespace Demo.Api.Trino;

/// <summary>
/// <see cref="IAmazonAthena"/> backed by <see cref="TrinoAthenaEngine"/>. The interface has about a hundred members and the
/// gateway uses a handful, so the client is a dynamic proxy: the calls the gateway makes are answered by the engine and every
/// other call says that it is not available in the demo.
/// </summary>
public sealed class TrinoAthenaClient : IInterceptor
{
    private static readonly ProxyGenerator Generator = new();

    private readonly TrinoAthenaEngine _engine;

    private TrinoAthenaClient(TrinoAthenaEngine engine) => _engine = engine;

    public static IAmazonAthena Create(TrinoAthenaEngine engine)
        => Generator.CreateInterfaceProxyWithoutTarget<IAmazonAthena>(new TrinoAthenaClient(engine));

    public void Intercept(IInvocation invocation)
    {
        var args = invocation.Arguments;
        var cancellationToken = args.Length > 0 && args[^1] is CancellationToken token ? token : default;

        switch (invocation.Method.Name)
        {
            case nameof(IAmazonAthena.StartQueryExecutionAsync):
                invocation.ReturnValue = _engine.StartAsync((StartQueryExecutionRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.GetQueryExecutionAsync):
                invocation.ReturnValue = _engine.GetExecutionAsync((GetQueryExecutionRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.GetQueryResultsAsync):
                invocation.ReturnValue = _engine.GetResultsAsync((GetQueryResultsRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.StopQueryExecutionAsync):
                invocation.ReturnValue = _engine.StopAsync((StopQueryExecutionRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.BatchGetQueryExecutionAsync):
                invocation.ReturnValue = _engine.BatchGetAsync((BatchGetQueryExecutionRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.ListQueryExecutionsAsync):
                invocation.ReturnValue = _engine.ListAsync((ListQueryExecutionsRequest)args[0], cancellationToken);
                return;
            case nameof(IAmazonAthena.GetWorkGroupAsync):
                invocation.ReturnValue = _engine.GetWorkGroupAsync((GetWorkGroupRequest)args[0], cancellationToken);
                return;
            case nameof(IDisposable.Dispose):
                return;
        }

        // Properties such as Config and Paginators answer with their default.
        if (invocation.Method.Name.StartsWith("get_", StringComparison.Ordinal))
        {
            return;
        }

        throw new NotSupportedException($"{invocation.Method.Name} is not available in the demo: Trino answers the queries only.");
    }
}
