using Microsoft.AspNetCore.Http.Features;
using OpenParrot.Shared.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenParrot.Shared.Configuration;

namespace OpenParrot.Shared.Security;

public static class OpenParrotCapacityMiddleware
{
    /// <summary>Applies the effective request bound before endpoint model binding, including chunked bodies.</summary>
    public static IApplicationBuilder UseOpenParrotRequestCapacity(
        this IApplicationBuilder app,
        OpenParrotCapacityPolicyOptions policy)
    {
        return app.Use(async (context, next) =>
        {
            var authRequest = context.Request.Path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase);
            var pictureUpload = HttpMethods.IsPost(context.Request.Method)
                && context.GetEndpoint()?.Metadata.GetMetadata<WorkspacePictureUploadRequestLimit>() is not null;
            var maximum = authRequest ? policy.AuthBodyBytes : pictureUpload ? WorkspacePictureUploadRequestLimit.Bytes : policy.JsonBodyBytes;
            if (context.Request.ContentLength > maximum)
            {
                await WriteProblem(context, maximum);
                return;
            }

            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = maximum;
            await next(context);
        });
    }

    private static async Task WriteProblem(HttpContext context, long maximum)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = "https://openparrot.ai/problems/request-too-large",
            title = "Request body too large",
            status = StatusCodes.Status413PayloadTooLarge,
            code = "request_body_too_large",
            traceId = context.TraceIdentifier,
            maximumBytes = maximum
        }, cancellationToken: context.RequestAborted);
    }
}
