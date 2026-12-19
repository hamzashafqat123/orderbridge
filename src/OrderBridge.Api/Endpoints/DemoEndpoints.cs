using System.Text.Json;
using OrderBridge.Core.Shop;
using OrderBridge.Infrastructure.Demo;
using OrderBridge.Infrastructure.Services;

namespace OrderBridge.Api.Endpoints;

/// <summary>Demo-only helpers (enabled with Demo:Enabled). Not part of the integration contract.</summary>
public static class DemoEndpoints
{
    public static void MapDemoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/demo/simulate", SimulateAsync)
            .WithTags("Demo")
            .WithSummary("Create N random shop orders (about 1 in 10 has an unmapped SKU)")
            .WithDescription("Goes through the same ingestion service as the webhook (outbox, queue, worker); only the HMAC check is skipped " +
                             "because the browser does not hold the shared secret. Use scripts/send-webhook.ps1 to test a signed request.")
            .Produces<SimulateResponse>()
            .ProducesValidationProblem();
    }

    private static async Task<IResult> SimulateAsync(HttpContext http, OrderIngestionService ingestion, TimeProvider clock, int count = 20, CancellationToken ct = default)
    {
        if (count is < 1 or > 100)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["count"] = ["count must be between 1 and 100."] });

        var unmapped = 0;
        for (var i = 0; i < count; i++)
        {
            var withUnmapped = Random.Shared.Next(10) == 0;
            if (withUnmapped) unmapped++;
            var order = DemoData.CreateOrder(Random.Shared, DemoData.NextOrderId(clock, i), clock.GetUtcNow(), withUnmapped);
            var raw = JsonSerializer.Serialize(order, ShopJson.Options);
            await ingestion.IngestAsync(order, raw, Guid.NewGuid().ToString(), $"{http.GetCorrelationId()}-{i}", ct);
        }

        return Results.Ok(new SimulateResponse(count, unmapped));
    }
}
