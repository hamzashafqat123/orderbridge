using System.Text.RegularExpressions;

namespace OrderBridge.Api;

public sealed class ShopOptions
{
    public const string Section = "Shop";

    /// <summary>Shared secret used to sign webhooks. Never committed; set via environment or user secrets.</summary>
    public string WebhookSecret { get; set; } = "";
}

/// <summary>
/// Accepts an incoming X-Correlation-Id (or creates one), echoes it on the response and opens a
/// logging scope so every log line for the request carries it. The id is stored on the order and
/// sent to the ERP, so one id follows an order end to end.
/// </summary>
public sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[HeaderName].FirstOrDefault();
        var id = incoming is not null && SafeId().IsMatch(incoming) ? incoming : Guid.NewGuid().ToString("N");

        context.Items[HeaderName] = id;
        context.Response.Headers[HeaderName] = id;

        using (logger.BeginScope("CorrelationId:{CorrelationId}", id))
        {
            await next(context);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex SafeId();
}

public static class HttpContextExtensions
{
    public static string GetCorrelationId(this HttpContext context) =>
        context.Items[CorrelationIdMiddleware.HeaderName] as string ?? Guid.NewGuid().ToString("N");
}
