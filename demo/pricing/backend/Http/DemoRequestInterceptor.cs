using HotChocolate.AspNetCore;
using HotChocolate.Execution;

namespace Demo.Api.Http;

/// <summary>
/// Hot Chocolate 16 refuses introspection unless the request allows it. The demo is a public playground whose schema is the
/// point, and the frontend builds the schema browser and the autocompletion from introspection, so every request allows it.
/// </summary>
public sealed class DemoRequestInterceptor : DefaultHttpRequestInterceptor
{
    public override ValueTask OnCreateAsync(
        HttpContext context,
        IRequestExecutor requestExecutor,
        OperationRequestBuilder requestBuilder,
        CancellationToken cancellationToken)
    {
        requestBuilder.AllowIntrospection();

        return base.OnCreateAsync(context, requestExecutor, requestBuilder, cancellationToken);
    }
}
