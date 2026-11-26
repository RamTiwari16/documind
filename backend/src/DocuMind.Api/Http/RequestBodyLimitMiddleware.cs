using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;

namespace DocuMind.Api.Http;

/// <summary>
/// Every /api request body is capped (default 64 KB: the largest legitimate JSON body, 500 folder grants, is about 40 KB). So is the
/// internal tool route (it declares 4 KB itself, which wins).
/// An endpoint that really needs more (the M2 upload) declares its own limit with request-size metadata, which wins.
/// Without a cap a client could make the server buffer megabytes of JSON on an anonymous route such as login.
/// </summary>
internal sealed class RequestBodyLimitMiddleware(RequestDelegate next)
{
    public const long DefaultMaxBytes = 64 * 1024;

    public Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            && !context.Request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase))
        {
            return next(context);
        }

        var declared = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>();
        long? limit = declared is null ? DefaultMaxBytes : declared.MaxRequestBodySize;

        if (limit is not { } max)
        {
            return next(context); // the endpoint explicitly removed the limit
        }

        if (context.Request.ContentLength > max)
        {
            return ProblemMapping
                .Problem(StatusCodes.Status413PayloadTooLarge, "Request too large", "Request.TooLarge", "The request body is too large.")
                .ExecuteAsync(context);
        }

        // Also covers chunked bodies with no Content-Length: Kestrel stops reading at the limit.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = max;
        }

        return next(context);
    }
}
