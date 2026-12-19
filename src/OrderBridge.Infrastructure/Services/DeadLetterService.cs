using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderBridge.Core.Domain;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Infrastructure.Services;

public enum ReplayResult { Replayed, NotFound, AlreadyReplayed }

public sealed class DeadLetterService(OrderBridgeDbContext db, TimeProvider clock, ILogger<DeadLetterService> logger)
{
    /// <summary>
    /// Puts a dead-lettered order back on the outbox with a fresh retry budget.
    /// The full attempt history is kept.
    /// </summary>
    public async Task<ReplayResult> ReplayAsync(Guid deadLetterId, CancellationToken ct)
    {
        var deadLetter = await db.DeadLetters.FirstOrDefaultAsync(d => d.Id == deadLetterId, ct);
        if (deadLetter is null) return ReplayResult.NotFound;
        if (deadLetter.ReplayedAt is not null) return ReplayResult.AlreadyReplayed;

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == deadLetter.OrderId, ct);
        if (order is null) return ReplayResult.NotFound;

        var now = clock.GetUtcNow().UtcDateTime;
        deadLetter.ReplayedAt = now;
        order.Status = OrderStatus.Received;
        order.ConsecutiveFailures = 0;
        order.NextAttemptAt = null;
        order.UpdatedAt = now;
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            CorrelationId = order.CorrelationId,
            CreatedAt = now,
            AvailableAt = now,
        });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Dead letter {DeadLetterId} for order {OrderName} replayed", deadLetterId, order.OrderName);
        return ReplayResult.Replayed;
    }
}
