namespace OpenParrot.Connect.Services.Helpers;

internal static class DeliveryCapacityHelpers
{
    public static IResult Rejected(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "5";
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Outbound delivery capacity exhausted",
            extensions: new Dictionary<string, object?> { ["code"] = "delivery_queue_full" });
    }
}
