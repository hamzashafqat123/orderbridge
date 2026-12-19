using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Security;
using OrderBridge.Core.Shop;
using OrderBridge.Infrastructure.Services;

namespace OrderBridge.Api.Endpoints;

public static class WebhookEndpoints
{
    public const string WebhookIdHeader = "X-Shop-Webhook-Id";
    private const int MaxBodyBytes = 512 * 1024;

    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/orders", ReceiveOrderAsync)
            .WithTags("Webhooks")
            .WithSummary("Receive a Shopify-style orders/create webhook")
            .WithDescription("The raw body must be signed: header X-Shop-Hmac-Sha256 = base64(HMAC-SHA256(secret, body)). " +
                             "Optional X-Shop-Webhook-Id is used for de-duplication together with the order id.")
            .Accepts<ShopOrder>("application/json")
            .Produces<WebhookAcceptedResponse>(StatusCodes.Status202Accepted)
            .Produces<WebhookAcceptedResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem();
    }

    private static async Task<IResult> ReceiveOrderAsync(
        HttpContext http, IOptions<ShopOptions> shop, OrderIngestionService ingestion, CancellationToken ct)
    {
        // The signature covers the exact bytes, so read the raw body before any JSON parsing.
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, ct);
        if (buffer.Length > MaxBodyBytes)
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Payload too large");
        var body = buffer.ToArray();

        var signature = http.Request.Headers[WebhookSignature.HeaderName].FirstOrDefault();
        if (!WebhookSignature.Verify(body, signature, shop.Value.WebhookSecret))
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid webhook signature",
                detail: $"The {WebhookSignature.HeaderName} header is missing or does not match the request body.");

        ShopOrder? order;
        try
        {
            order = JsonSerializer.Deserialize<ShopOrder>(body, ShopJson.Options);
        }
        catch (JsonException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Malformed JSON", detail: ex.Message);
        }

        if (order is null)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Empty order payload");

        var errors = ShopOrderValidator.Validate(order);
        if (errors.Count > 0)
            return Results.ValidationProblem(errors);

        var webhookId = http.Request.Headers[WebhookIdHeader].FirstOrDefault();
        var result = await ingestion.IngestAsync(order, Encoding.UTF8.GetString(body), webhookId, http.GetCorrelationId(), ct);

        var response = new WebhookAcceptedResponse(result.Order.Id, result.Order.ShopOrderId, result.Order.Status, result.Duplicate);
        return result.Duplicate
            ? Results.Ok(response)
            : Results.Accepted($"/api/orders/{result.Order.Id}", response);
    }
}
