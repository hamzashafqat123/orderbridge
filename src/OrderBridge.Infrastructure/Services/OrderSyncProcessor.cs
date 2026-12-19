using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Domain;
using OrderBridge.Core.Erp;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Ports;
using OrderBridge.Core.Shop;
using OrderBridge.Core.Sync;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Infrastructure.Services;

public enum SyncOutcome { Synced, Retrying, DeadLettered, Skipped }

/// <summary>
/// Handles one queue message: map the order, call the ERP, write the sync log, and decide
/// between success, a scheduled retry, or the dead-letter table.
/// </summary>
public sealed class OrderSyncProcessor(
    OrderBridgeDbContext db,
    ISalesOrderMapper mapper,
    IErpClient erp,
    IOptions<SyncOptions> syncOptions,
    TimeProvider clock,
    ILogger<OrderSyncProcessor> logger)
{
    private readonly SyncOptions _options = syncOptions.Value;

    public async Task<SyncOutcome> ProcessAsync(SyncMessage message, CancellationToken ct)
    {
        var outbox = await db.OutboxMessages.FirstOrDefaultAsync(m => m.Id == message.OutboxMessageId, ct);
        if (outbox?.ProcessedAt is not null)
            return SyncOutcome.Skipped; // At-least-once delivery: this message was already handled.

        var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == message.OrderId, ct);
        if (order is null || order.Status is OrderStatus.Synced or OrderStatus.DeadLettered)
        {
            if (outbox is not null) outbox.ProcessedAt = Now();
            await db.SaveChangesAsync(ct);
            return SyncOutcome.Skipped;
        }

        var attemptNumber = order.AttemptCount + 1;
        var startedAt = Now();
        var timer = Stopwatch.StartNew();

        SalesOrderPayload payload;
        try
        {
            var shopOrder = JsonSerializer.Deserialize<ShopOrder>(order.RawPayload, ShopJson.Options)
                            ?? throw new MappingException(["Stored payload is empty."]);
            payload = mapper.Map(shopOrder);
        }
        catch (Exception ex) when (ex is MappingException or JsonException)
        {
            logger.LogWarning("Order {OrderName} failed mapping: {Error}", order.OrderName, ex.Message);
            RecordAttempt(order, attemptNumber, SyncAttemptStatus.ValidationFailed, startedAt, timer, ex.Message, null);
            MoveToDeadLetter(order, DeadLetterReason.ValidationFailed, ex.Message);
            return await FinishAsync(outbox, SyncOutcome.DeadLettered, ct);
        }

        order.SalesOrderPayload = JsonSerializer.Serialize(payload, ErpJson.Options);

        ErpResult result;
        try
        {
            result = await erp.CreateSalesOrderAsync(payload, order.CorrelationId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            result = ErpResult.Transient($"Unexpected ERP client error: {ex.Message}");
        }

        if (result.Success)
        {
            RecordAttempt(order, attemptNumber, SyncAttemptStatus.Succeeded, startedAt, timer, null, result.DocumentNumber);
            order.Status = OrderStatus.Synced;
            order.ErpDocumentNumber = result.DocumentNumber;
            order.SyncedAt = Now();
            order.ConsecutiveFailures = 0;
            order.LastError = null;
            order.NextAttemptAt = null;
            logger.LogInformation("Order {OrderName} synced as ERP sales order {DocumentNumber} in {DurationMs} ms",
                order.OrderName, result.DocumentNumber, timer.ElapsedMilliseconds);
            return await FinishAsync(outbox, SyncOutcome.Synced, ct);
        }

        var error = result.Error ?? "Unknown ERP error.";
        if (result.IsPermanent)
        {
            RecordAttempt(order, attemptNumber, SyncAttemptStatus.Rejected, startedAt, timer, error, null);
            MoveToDeadLetter(order, DeadLetterReason.RejectedByErp, error);
            return await FinishAsync(outbox, SyncOutcome.DeadLettered, ct);
        }

        RecordAttempt(order, attemptNumber, SyncAttemptStatus.Failed, startedAt, timer, error, null);
        order.ConsecutiveFailures++;

        if (order.ConsecutiveFailures >= _options.MaxAttempts)
        {
            MoveToDeadLetter(order, DeadLetterReason.MaxAttemptsExceeded, error);
            return await FinishAsync(outbox, SyncOutcome.DeadLettered, ct);
        }

        // Schedule the next attempt durably: a new outbox row that becomes visible after the backoff.
        var delay = Backoff.ForAttempt(order.ConsecutiveFailures, _options, Random.Shared.NextDouble());
        var next = Now().Add(delay);
        order.Status = OrderStatus.Retrying;
        order.NextAttemptAt = next;
        order.LastError = error;
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            CorrelationId = order.CorrelationId,
            CreatedAt = Now(),
            AvailableAt = next,
        });
        logger.LogWarning("Order {OrderName} attempt {Attempt} failed, retrying in {DelaySeconds:F1}s. Error: {Error}",
            order.OrderName, attemptNumber, delay.TotalSeconds, error);
        return await FinishAsync(outbox, SyncOutcome.Retrying, ct);
    }

    private void RecordAttempt(Order order, int attemptNumber, SyncAttemptStatus status, DateTime startedAt,
        Stopwatch timer, string? error, string? documentNumber)
    {
        order.AttemptCount = attemptNumber;
        order.UpdatedAt = Now();
        db.SyncAttempts.Add(new SyncAttempt
        {
            OrderId = order.Id,
            AttemptNumber = attemptNumber,
            Status = status,
            StartedAt = startedAt,
            DurationMs = timer.ElapsedMilliseconds,
            Error = error,
            ErpDocumentNumber = documentNumber,
            CorrelationId = order.CorrelationId,
        });
    }

    private void MoveToDeadLetter(Order order, DeadLetterReason reason, string error)
    {
        order.Status = OrderStatus.DeadLettered;
        order.LastError = error;
        order.NextAttemptAt = null;
        db.DeadLetters.Add(new DeadLetter
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Reason = reason,
            Error = error,
            Attempts = order.AttemptCount,
            CreatedAt = Now(),
        });
        logger.LogError("Order {OrderName} dead-lettered ({Reason}): {Error}", order.OrderName, reason, error);
    }

    private async Task<SyncOutcome> FinishAsync(OutboxMessage? outbox, SyncOutcome outcome, CancellationToken ct)
    {
        if (outbox is not null) outbox.ProcessedAt = Now();
        await db.SaveChangesAsync(ct);
        return outcome;
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
