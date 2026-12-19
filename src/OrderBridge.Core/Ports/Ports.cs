using OrderBridge.Core.Erp;

namespace OrderBridge.Core.Ports;

/// <summary>Outcome of one call to the ERP. Transport problems are returned, not thrown.</summary>
public sealed record ErpResult(bool Success, string? DocumentNumber, string? Error, bool IsPermanent)
{
    public static ErpResult Created(string documentNumber) => new(true, documentNumber, null, false);

    /// <summary>Timeout, 5xx, circuit open: worth trying again later.</summary>
    public static ErpResult Transient(string error) => new(false, null, error, false);

    /// <summary>The ERP said no (4xx). Retrying the same payload will not change the answer.</summary>
    public static ErpResult Rejected(string error) => new(false, null, error, true);
}

public interface IErpClient
{
    Task<ErpResult> CreateSalesOrderAsync(SalesOrderPayload payload, string correlationId, CancellationToken cancellationToken);
}

/// <summary>Message handed from the outbox dispatcher to the sync workers.</summary>
public sealed record SyncMessage(Guid OutboxMessageId, Guid OrderId, string CorrelationId);

/// <summary>
/// Transport between dispatcher and workers. The default is an in-process channel; a broker
/// (RabbitMQ, Azure Service Bus) can be plugged in behind the same interface.
/// </summary>
public interface IMessageQueue
{
    ValueTask PublishAsync(SyncMessage message, CancellationToken cancellationToken);
    IAsyncEnumerable<SyncMessage> ConsumeAsync(CancellationToken cancellationToken);
}
