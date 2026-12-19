using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Domain;
using OrderBridge.Core.Ports;
using OrderBridge.Core.Sync;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Infrastructure.Services;

/// <summary>
/// Polls the outbox table and publishes due messages to the queue.
/// </summary>
public sealed class OutboxDispatcher(
    IServiceScopeFactory scopes,
    IMessageQueue queue,
    IOptions<SyncOptions> options,
    TimeProvider clock,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RecoverAsync(stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(20, options.Value.OutboxPollMilliseconds)));
            do
            {
                try
                {
                    await DispatchDueAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Outbox dispatch failed; will retry on next tick");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// Messages that were dispatched to the in-memory queue but never processed (the process
    /// stopped) are made dispatchable again. Consumers are idempotent, so this is safe.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderBridgeDbContext>();
        var count = await db.OutboxMessages
            .Where(m => m.DispatchedAt != null && m.ProcessedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DispatchedAt, (DateTime?)null), ct);
        if (count > 0) logger.LogInformation("Recovered {Count} in-flight outbox messages", count);
        return count;
    }

    public async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderBridgeDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;

        var batch = await db.OutboxMessages
            .Where(m => m.DispatchedAt == null && m.AvailableAt <= now)
            .OrderBy(m => m.AvailableAt)
            .Take(50)
            .ToListAsync(ct);
        if (batch.Count == 0) return 0;

        var orderIds = batch.Select(m => m.OrderId).Distinct().ToList();
        var orders = await db.Orders
            .Where(o => orderIds.Contains(o.Id) && (o.Status == OrderStatus.Received || o.Status == OrderStatus.Retrying))
            .ToListAsync(ct);

        foreach (var message in batch) message.DispatchedAt = now;
        foreach (var order in orders)
        {
            order.Status = OrderStatus.Queued;
            order.UpdatedAt = now;
        }

        // Commit first, then publish. If we published first, a fast worker could mark the order
        // Synced and this save would overwrite it with Queued.
        await db.SaveChangesAsync(ct);

        foreach (var message in batch)
            await queue.PublishAsync(new SyncMessage(message.Id, message.OrderId, message.CorrelationId), ct);

        return batch.Count;
    }
}

/// <summary>Consumes the queue with a small pool of concurrent consumers.</summary>
public sealed class SyncWorker(
    IServiceScopeFactory scopes,
    IMessageQueue queue,
    IOptions<SyncOptions> options,
    ILogger<SyncWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = Enumerable.Range(0, Math.Max(1, options.Value.Consumers))
            .Select(_ => Task.Run(() => ConsumeAsync(stoppingToken), stoppingToken));
        return Task.WhenAll(consumers);
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in queue.ConsumeAsync(ct))
            {
                // Message-template scope: readable in the console, separate fields in JSON logs.
                using var _ = logger.BeginScope("CorrelationId:{CorrelationId} OrderId:{OrderId}",
                    message.CorrelationId, message.OrderId);

                try
                {
                    using var scope = scopes.CreateScope();
                    var processor = scope.ServiceProvider.GetRequiredService<OrderSyncProcessor>();
                    await processor.ProcessAsync(message, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // The outbox row stays unprocessed and is picked up again after a restart.
                    logger.LogError(ex, "Unhandled error while syncing order {OrderId}", message.OrderId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
