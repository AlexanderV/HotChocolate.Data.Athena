using System.Text.Json;
using HotChocolate.Language;
using Microsoft.Net.Http.Headers;

namespace Demo.Api.Http;

/// <summary>
/// The HTTP <c>QUERY</c> method for the GraphQL endpoint (the IETF draft "The HTTP QUERY Method"): a safe and idempotent request that
/// carries its content in the body, so a long query does not have to squeeze into a URL like with <c>GET</c> and a proxy or a cache
/// may know that nothing is changed, unlike with <c>POST</c>.
/// </summary>
/// <remarks>
/// The body is the same JSON as for <c>POST</c>. Because the method is safe, only queries pass: a document with a mutation or a
/// subscription is refused with 405 and <c>Allow: POST</c>, the way GraphQL over HTTP treats <c>GET</c>. After the check the request
/// goes to Hot Chocolate as a <c>POST</c>. The middleware has to run before routing, because the route is chosen by the method.
/// </remarks>
public sealed class QueryMethodMiddleware
{
    public const string Method = "QUERY";

    // The content of a request is read twice (here and by Hot Chocolate), so it is buffered up to this size.
    private const int MaxBodyBytes = 1 << 20;

    private readonly RequestDelegate _next;
    private readonly PathString _path;

    public QueryMethodMiddleware(RequestDelegate next, PathString path)
    {
        _next = next;
        _path = path;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.Equals(_path, StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // Tells a client that the resource understands QUERY and with what content (a field of the same draft).
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Accept-Query"] = "\"application/json\"";
            return Task.CompletedTask;
        });

        if (!string.Equals(context.Request.Method, Method, StringComparison.Ordinal))
        {
            await _next(context);
            return;
        }

        if (!IsJson(context.Request.ContentType))
        {
            await RefuseAsync(context, StatusCodes.Status415UnsupportedMediaType, "HTTP_QUERY_MEDIA_TYPE",
                "A QUERY request carries its content as application/json.");
            return;
        }

        var problem = await FindProblemAsync(context);

        if (problem is not null)
        {
            await RefuseAsync(context, problem.Value.Status, problem.Value.Code, problem.Value.Message,
                problem.Value.Status == StatusCodes.Status405MethodNotAllowed ? "POST" : null);
            return;
        }

        // Hot Chocolate reads the body again from the start and handles the request like a POST.
        context.Request.Body.Position = 0;
        context.Request.Method = HttpMethods.Post;

        await _next(context);
    }

    private static bool IsJson(string? contentType)
        => MediaTypeHeaderValue.TryParse(contentType, out var type)
            && type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the request (a single one or a batch) and finds out whether every operation of it is a query.</summary>
    private static async Task<(int Status, string Code, string Message)?> FindProblemAsync(HttpContext context)
    {
        context.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxBodyBytes);

        JsonDocument json;

        try
        {
            json = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return (StatusCodes.Status400BadRequest, "HTTP_QUERY_BAD_JSON", "The content of a QUERY request is not valid JSON.");
        }
        catch (IOException)
        {
            return (StatusCodes.Status413PayloadTooLarge, "HTTP_QUERY_TOO_LARGE", $"A QUERY request may not be larger than {MaxBodyBytes} bytes.");
        }

        using (json)
        {
            var requests = json.RootElement.ValueKind == JsonValueKind.Array
                ? json.RootElement.EnumerateArray().ToArray()
                : [json.RootElement];

            foreach (var request in requests)
            {
                if (request.ValueKind != JsonValueKind.Object
                    || !request.TryGetProperty("query", out var query)
                    || query.ValueKind != JsonValueKind.String)
                {
                    // A persisted operation is known only by its id, so there is nothing to check here.
                    return (StatusCodes.Status400BadRequest, "HTTP_QUERY_NEEDS_TEXT", "A QUERY request carries the text of the query in the field `query`.");
                }

                DocumentNode document;

                try
                {
                    document = Utf8GraphQLParser.Parse(query.GetString()!);
                }
                catch (SyntaxException)
                {
                    // Hot Chocolate answers a text that does not parse with a proper GraphQL error.
                    continue;
                }

                if (document.Definitions.OfType<OperationDefinitionNode>().Any(o => o.Operation != OperationType.Query))
                {
                    return (StatusCodes.Status405MethodNotAllowed, "HTTP_QUERY_SAFE_ONLY",
                        "QUERY is a safe method: it runs queries only. Send a mutation or a subscription with POST.");
                }
            }
        }

        return null;
    }

    private static async Task RefuseAsync(HttpContext context, int status, string code, string message, string? allow = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";

        if (allow is not null)
        {
            context.Response.Headers.Allow = allow;
        }

        await context.Response.WriteAsJsonAsync(new { errors = new[] { new { message, extensions = new { code } } } });
    }
}
