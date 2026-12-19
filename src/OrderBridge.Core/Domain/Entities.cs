namespace OrderBridge.Core.Domain;

/// <summary>Lifecycle of an eCommerce order on its way into the ERP.</summary>
public enum OrderStatus
{
    /// <summary>Stored with an outbox message; not yet handed to the queue.</summary>
    Received,
    /// <summary>Published to the queue, waiting for a worker.</summary>
    Queued,
    /// <summary>Created in the ERP; <see cref="Order.ErpDocumentNumber"/> is set.</summary>
    Synced,
    /// <summary>Last attempt failed with a transient error; another attempt is scheduled.</summary>
    Retrying,
    /// <summary>Gave up; an operator has to look at the dead letter and replay it.</summary>
    DeadLettered,
}

public enum SyncAttemptStatus
{
    Succeeded,
    /// <summary>Transient failure (timeout, 5xx, circuit open). Retried.</summary>
    Failed,
    /// <summary>The order could not be mapped (e.g. unknown SKU). Not retried.</summary>
    ValidationFailed,
    /// <summary>The ERP rejected the payload with a 4xx. Not retried.</summary>
    Rejected,
}

public enum DeadLetterReason
{
    ValidationFailed,
    RejectedByErp,
    MaxAttemptsExceeded,
}

public class Order
{
    public Guid Id { get; set; }
    public long ShopOrderId { get; set; }
    public string? WebhookId { get; set; }
    public string OrderName { get; set; } = "";
    public string? CustomerEmail { get; set; }
    public string CountryCode { get; set; } = "";
    public string Currency { get; set; } = "";
    public decimal TotalPrice { get; set; }
    public int LineCount { get; set; }

    /// <summary>The webhook body exactly as received. Mapping happens later, in the worker.</summary>
    public string RawPayload { get; set; } = "";

    /// <summary>The last SAP-style payload that was sent (or attempted).</summary>
    public string? SalesOrderPayload { get; set; }

    public OrderStatus Status { get; set; }

    /// <summary>All attempts ever made, including ones before a replay.</summary>
    public int AttemptCount { get; set; }

    /// <summary>Failed attempts since the last success or replay; drives the dead-letter decision.</summary>
    public int ConsecutiveFailures { get; set; }

    public string? ErpDocumentNumber { get; set; }
    public string? LastError { get; set; }
    public string CorrelationId { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? SyncedAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }

    public List<SyncAttempt> Attempts { get; set; } = new();
}

/// <summary>
/// Transactional outbox row. Written in the same transaction as the order, then picked up
/// by the dispatcher and published to the queue. One row per delivery attempt.
/// </summary>
public class OutboxMessage
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public string CorrelationId { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    /// <summary>Not dispatched before this time; used to schedule retries with backoff.</summary>
    public DateTime AvailableAt { get; set; }

    public DateTime? DispatchedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
}

/// <summary>One row in the sync log: a single attempt to create the sales order in the ERP.</summary>
public class SyncAttempt
{
    public long Id { get; set; }
    public Guid OrderId { get; set; }
    public int AttemptNumber { get; set; }
    public SyncAttemptStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public long DurationMs { get; set; }
    public string? Error { get; set; }
    public string? ErpDocumentNumber { get; set; }
    public string CorrelationId { get; set; } = "";
}

public class DeadLetter
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public DeadLetterReason Reason { get; set; }
    public string Error { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReplayedAt { get; set; }
}
