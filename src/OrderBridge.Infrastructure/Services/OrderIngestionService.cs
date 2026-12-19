using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderBridge.Core.Domain;
using OrderBridge.Core.Shop;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Infrastructure.Services;

public sealed record IngestResult(Order Order, bool Duplicate);

/// <summary>Stores an inbound order idempotently, together with its outbox message.</summary>
public sealed class OrderIngestionService(OrderBridgeDbContext db, TimeProvider clock, ILogger<OrderIngestionService> logger)
{
    public async Task<IngestResult> IngestAsync(ShopOrder shopOrder, string rawPayload, string? webhookId, string correlationId, CancellationToken ct)
    {
        var existing = await FindExistingAsync(shopOrder.Id, webhookId, ct);
        if (existing is not null)
        {
            logger.LogInformation("Duplicate webhook for shop order {ShopOrderId} ignored", shopOrder.Id);
            return new IngestResult(existing, Duplicate: true);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var order = new Order
        {
            Id = Guid.NewGuid(),
            ShopOrderId = shopOrder.Id,
            WebhookId = string.IsNullOrWhiteSpace(webhookId) ? null : webhookId,
            OrderName = shopOrder.Name ?? $"#{shopOrder.Id}",
            CustomerEmail = shopOrder.Email,
            CountryCode = shopOrder.ShippingAddress?.CountryCode?.ToUpperInvariant() ?? "",
            Currency = shopOrder.Currency?.ToUpperInvariant() ?? "",
            TotalPrice = shopOrder.TotalPrice,
            LineCount = shopOrder.LineItems.Count,
            RawPayload = rawPayload,
            Status = OrderStatus.Received,
            CorrelationId = correlationId,
            ReceivedAt = now,
            UpdatedAt = now,
        };

        db.Orders.Add(order);
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            CorrelationId = correlationId,
            CreatedAt = now,
            AvailableAt = now,
        });

        try
        {
            // Transactional outbox: the order and its outbox row are committed in one
            // SaveChanges call, which EF Core wraps in a single database transaction.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two deliveries of the same webhook raced past the check above; the unique index caught it.
            db.ChangeTracker.Clear();
            var winner = await FindExistingAsync(shopOrder.Id, webhookId, ct);
            if (winner is null) throw;
            return new IngestResult(winner, Duplicate: true);
        }

        logger.LogInformation("Stored shop order {ShopOrderId} as {OrderId}", order.ShopOrderId, order.Id);
        return new IngestResult(order, Duplicate: false);
    }

    private Task<Order?> FindExistingAsync(long shopOrderId, string? webhookId, CancellationToken ct) =>
        db.Orders.AsNoTracking().FirstOrDefaultAsync(
            o => o.ShopOrderId == shopOrderId || (webhookId != null && o.WebhookId == webhookId), ct);
}
