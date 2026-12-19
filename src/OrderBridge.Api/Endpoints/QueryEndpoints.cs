using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderBridge.Core.Domain;
using OrderBridge.Infrastructure.Data;
using OrderBridge.Infrastructure.Services;

namespace OrderBridge.Api.Endpoints;

public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders").WithTags("Orders");

        group.MapGet("/", ListAsync)
            .WithSummary("List orders with their sync status, newest activity first")
            .Produces<PagedResult<OrderSummaryDto>>()
            .ProducesValidationProblem();

        group.MapGet("/{id:guid}", GetAsync)
            .WithSummary("Order detail with the mapped sales order and the full attempt history")
            .Produces<OrderDetailDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListAsync(OrderBridgeDbContext db, OrderStatus? status, int page = 1, int pageSize = 25, CancellationToken ct = default)
    {
        if (page < 1 || pageSize is < 1 or > 200)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["paging"] = ["page must be >= 1 and pageSize between 1 and 200."],
            });

        var query = db.Orders.AsNoTracking();
        if (status is not null) query = query.Where(o => o.Status == status);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(o => o.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(o => new OrderSummaryDto(o.Id, o.ShopOrderId, o.OrderName, o.CountryCode, o.Currency, o.TotalPrice,
                o.LineCount, o.Status, o.AttemptCount, o.ErpDocumentNumber, o.LastError, o.ReceivedAt, o.UpdatedAt, o.NextAttemptAt))
            .ToListAsync(ct);

        return Results.Ok(new PagedResult<OrderSummaryDto>(items, total, page, pageSize));
    }

    private static async Task<IResult> GetAsync(Guid id, OrderBridgeDbContext db, CancellationToken ct)
    {
        var o = await db.Orders.AsNoTracking().Include(x => x.Attempts).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (o is null)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found");

        var summary = new OrderSummaryDto(o.Id, o.ShopOrderId, o.OrderName, o.CountryCode, o.Currency, o.TotalPrice,
            o.LineCount, o.Status, o.AttemptCount, o.ErpDocumentNumber, o.LastError, o.ReceivedAt, o.UpdatedAt, o.NextAttemptAt);
        var attempts = o.Attempts
            .OrderBy(a => a.AttemptNumber)
            .Select(a => new SyncAttemptDto(a.AttemptNumber, a.Status, a.StartedAt, a.DurationMs, a.Error, a.ErpDocumentNumber))
            .ToList();

        return Results.Ok(new OrderDetailDto(
            summary,
            o.CorrelationId,
            o.SyncedAt,
            o.SalesOrderPayload is null ? null : JsonDocument.Parse(o.SalesOrderPayload).RootElement.Clone(),
            JsonDocument.Parse(o.RawPayload).RootElement.Clone(),
            attempts));
    }
}

public static class DeadLetterEndpoints
{
    public static void MapDeadLetterEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/dead-letters").WithTags("Dead letters");

        group.MapGet("/", ListAsync)
            .WithSummary("Orders that gave up syncing. Replayed entries are hidden unless includeReplayed=true")
            .Produces<IReadOnlyList<DeadLetterDto>>();

        group.MapPost("/{id:guid}/replay", ReplayAsync)
            .WithSummary("Re-queue a dead-lettered order with a fresh retry budget")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ListAsync(OrderBridgeDbContext db, bool includeReplayed = false, CancellationToken ct = default)
    {
        var query = db.DeadLetters.AsNoTracking();
        if (!includeReplayed) query = query.Where(d => d.ReplayedAt == null);

        var items = await query
            .Join(db.Orders, d => d.OrderId, o => o.Id, (d, o) => new { d, o.OrderName })
            .OrderByDescending(x => x.d.CreatedAt)
            .Take(200)
            .Select(x => new DeadLetterDto(x.d.Id, x.d.OrderId, x.OrderName, x.d.Reason, x.d.Error, x.d.Attempts, x.d.CreatedAt, x.d.ReplayedAt))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    private static async Task<IResult> ReplayAsync(Guid id, DeadLetterService service, CancellationToken ct) =>
        await service.ReplayAsync(id, ct) switch
        {
            ReplayResult.Replayed => Results.Accepted(value: new { deadLetterId = id, status = "Requeued" }),
            ReplayResult.AlreadyReplayed => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Dead letter was already replayed"),
            _ => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Dead letter not found"),
        };
}

public static class MetricsEndpoints
{
    public static void MapMetricsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/metrics", GetAsync)
            .WithTags("Metrics")
            .WithSummary("Synced / pending / failed counts and average ERP latency")
            .Produces<MetricsDto>();
    }

    private static async Task<IResult> GetAsync(OrderBridgeDbContext db, CancellationToken ct)
    {
        var counts = await db.Orders.GroupBy(o => o.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var byStatus = Enum.GetValues<OrderStatus>().ToDictionary(
            s => s.ToString(), s => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0);

        var totalAttempts = await db.SyncAttempts.CountAsync(ct);
        var succeeded = await db.SyncAttempts.CountAsync(a => a.Status == SyncAttemptStatus.Succeeded, ct);
        var avgLatency = await db.SyncAttempts
            .Where(a => a.Status == SyncAttemptStatus.Succeeded)
            .Select(a => (double?)a.DurationMs)
            .AverageAsync(ct);
        var openDeadLetters = await db.DeadLetters.CountAsync(d => d.ReplayedAt == null, ct);

        int Get(OrderStatus s) => byStatus[s.ToString()];
        return Results.Ok(new MetricsDto(
            TotalOrders: byStatus.Values.Sum(),
            ByStatus: byStatus,
            Synced: Get(OrderStatus.Synced),
            Pending: Get(OrderStatus.Received) + Get(OrderStatus.Queued) + Get(OrderStatus.Retrying),
            Failed: Get(OrderStatus.DeadLettered),
            OpenDeadLetters: openDeadLetters,
            TotalAttempts: totalAttempts,
            AttemptSuccessRate: totalAttempts == 0 ? null : Math.Round((double)succeeded / totalAttempts, 3),
            AvgErpLatencyMs: avgLatency is null ? null : Math.Round(avgLatency.Value, 1)));
    }
}
