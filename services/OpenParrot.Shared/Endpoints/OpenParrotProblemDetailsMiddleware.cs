using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace OpenParrot.Shared.Endpoints;

public static class OpenParrotProblemDetailsExtensions
{
    public static IApplicationBuilder UseOpenParrotProblemDetails(this IApplicationBuilder app) =>
        app.UseMiddleware<OpenParrotProblemDetailsMiddleware>();
}

internal sealed class OpenParrotProblemDetailsMiddleware(RequestDelegate next, ILogger<OpenParrotProblemDetailsMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            logger.LogWarning("Rejected malformed request {Method} {Path} with status {StatusCode}.",
                context.Request.Method, context.Request.Path, ex.StatusCode);
            context.Response.Clear();
            await WriteAsync(context, ex.StatusCode, "Request rejected", "request_rejected");
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            logger.LogError(ex, "Unhandled request failure for {Method} {Path}.", context.Request.Method, context.Request.Path);
            context.Response.Clear();
            await WriteAsync(context, StatusCodes.Status500InternalServerError, "Internal server error", "internal_error");
        }
    }

    private static async Task WriteAsync(HttpContext context, int status, string title, string code)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = $"https://openparrot.ai/problems/{code.Replace('_', '-')}",
            title,
            status,
            code,
            traceId = context.TraceIdentifier
        });
    }
}
