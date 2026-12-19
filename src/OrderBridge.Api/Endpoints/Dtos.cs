using System.Text.Json;
using OrderBridge.Core.Domain;

namespace OrderBridge.Api.Endpoints;

public sealed record WebhookAcceptedResponse(Guid OrderId, long ShopOrderId, OrderStatus Status, bool Duplicate);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public sealed record OrderSummaryDto(
    Guid Id,
    long ShopOrderId,
    string OrderName,
    string CountryCode,
    string Currency,
    decimal TotalPrice,
    int LineCount,
    OrderStatus Status,
    int AttemptCount,
    string? ErpDocumentNumber,
    string? LastError,
    DateTime ReceivedAt,
    DateTime UpdatedAt,
    DateTime? NextAttemptAt);

public sealed record SyncAttemptDto(
    int AttemptNumber,
    SyncAttemptStatus Status,
    DateTime StartedAt,
    long DurationMs,
    string? Error,
    string? ErpDocumentNumber);

public sealed record OrderDetailDto(
    OrderSummaryDto Order,
    string CorrelationId,
    DateTime? SyncedAt,
    JsonElement? SalesOrder,
    JsonElement ShopPayload,
    IReadOnlyList<SyncAttemptDto> Attempts);

public sealed record DeadLetterDto(
    Guid Id,
    Guid OrderId,
    string OrderName,
    DeadLetterReason Reason,
    string Error,
    int Attempts,
    DateTime CreatedAt,
    DateTime? ReplayedAt);

public sealed record MetricsDto(
    int TotalOrders,
    Dictionary<string, int> ByStatus,
    int Synced,
    int Pending,
    int Failed,
    int OpenDeadLetters,
    int TotalAttempts,
    double? AttemptSuccessRate,
    double? AvgErpLatencyMs);

public sealed record MockErpSettings(double FailureRate, int LatencyMs);

public sealed record SimulateResponse(int Created, int WithUnmappedSku);
