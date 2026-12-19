using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Domain;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Ports;
using OrderBridge.Core.Shop;
using OrderBridge.Core.Sync;
using OrderBridge.Infrastructure.Data;
using OrderBridge.Infrastructure.Queue;
using OrderBridge.Infrastructure.Services;

namespace OrderBridge.Tests.Infrastructure;

public sealed class IngestionTests : IDisposable
{
    private readonly SqliteTestDb _db = new();

    private OrderIngestionService Service(OrderBridgeDbContext ctx) =>
        new(ctx, TimeProvider.System, NullLogger<OrderIngestionService>.Instance);

    [Fact]
    public async Task Stores_order_and_outbox_message_together()
    {
        await using var ctx = _db.CreateContext();
        var order = TestData.Order(2001);

        var result = await Service(ctx).IngestAsync(order, TestData.Json(order), "wh-1", "corr-1", default);

        Assert.False(result.Duplicate);
        await using var check = _db.CreateContext();
        var stored = await check.Orders.SingleAsync();
        Assert.Equal(OrderStatus.Received, stored.Status);
        Assert.Equal("corr-1", stored.CorrelationId);
        var outbox = await check.OutboxMessages.SingleAsync();
        Assert.Equal(stored.Id, outbox.OrderId);
        Assert.Null(outbox.DispatchedAt);
    }

    [Fact]
    public async Task Same_order_id_is_ignored_the_second_time()
    {
        var order = TestData.Order(2002);
        await using (var ctx = _db.CreateContext())
            await Service(ctx).IngestAsync(order, TestData.Json(order), "wh-a", "c1", default);

        await using (var ctx = _db.CreateContext())
        {
            var second = await Service(ctx).IngestAsync(order, TestData.Json(order), "wh-b", "c2", default);
            Assert.True(second.Duplicate);
        }

        await using var check = _db.CreateContext();
        Assert.Equal(1, await check.Orders.CountAsync());
        Assert.Equal(1, await check.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task Same_webhook_id_is_ignored_even_with_a_different_order_id()
    {
        await using (var ctx = _db.CreateContext())
            await Service(ctx).IngestAsync(TestData.Order(2003), "{}", "wh-same", "c1", default);

        await using (var ctx = _db.CreateContext())
        {
            var second = await Service(ctx).IngestAsync(TestData.Order(2004), "{}", "wh-same", "c2", default);
            Assert.True(second.Duplicate);
        }
    }

    public void Dispose() => _db.Dispose();
}

public sealed class SyncProcessorTests : IDisposable
{
    private readonly SqliteTestDb _db = new();
    private readonly FakeErpClient _erp = new();
    private readonly SyncOptions _options = new() { MaxAttempts = 3, BaseDelaySeconds = 2 };

    private OrderSyncProcessor Processor(OrderBridgeDbContext ctx, MappingOptions? mapping = null) =>
        new(ctx, new SalesOrderMapper(mapping ?? TestData.Mapping()), _erp, Options.Create(_options),
            TimeProvider.System, NullLogger<OrderSyncProcessor>.Instance);

    private async Task<Guid> IngestAsync(ShopOrder order)
    {
        await using var ctx = _db.CreateContext();
        var result = await new OrderIngestionService(ctx, TimeProvider.System, NullLogger<OrderIngestionService>.Instance)
            .IngestAsync(order, TestData.Json(order), null, "corr-" + order.Id, default);
        return result.Order.Id;
    }

    /// <summary>Takes the oldest unprocessed outbox message (ignoring backoff) and processes it.</summary>
    private async Task<SyncOutcome> ProcessNextAsync(MappingOptions? mapping = null)
    {
        await using var ctx = _db.CreateContext();
        var message = await ctx.OutboxMessages.Where(m => m.ProcessedAt == null).OrderBy(m => m.CreatedAt).FirstAsync();
        return await Processor(ctx, mapping).ProcessAsync(new SyncMessage(message.Id, message.OrderId, message.CorrelationId), default);
    }

    private async Task<Order> LoadAsync(Guid id)
    {
        await using var ctx = _db.CreateContext();
        return await ctx.Orders.Include(o => o.Attempts).SingleAsync(o => o.Id == id);
    }

    [Fact]
    public async Task Success_marks_order_synced_with_document_number_and_logs_attempt()
    {
        var id = await IngestAsync(TestData.Order(3001));

        Assert.Equal(SyncOutcome.Synced, await ProcessNextAsync());

        var order = await LoadAsync(id);
        Assert.Equal(OrderStatus.Synced, order.Status);
        Assert.Matches(@"^\d{10}$", order.ErpDocumentNumber);
        var attempt = Assert.Single(order.Attempts);
        Assert.Equal(SyncAttemptStatus.Succeeded, attempt.Status);
        Assert.Equal(order.ErpDocumentNumber, attempt.ErpDocumentNumber);
        Assert.NotNull(order.SalesOrderPayload);
        Assert.Equal("corr-3001", _erp.Received.Single().CorrelationId);
    }

    [Fact]
    public async Task Transient_failure_schedules_a_retry_with_backoff()
    {
        _erp.Behavior = _ => ErpResult.Transient("HTTP 503");
        var id = await IngestAsync(TestData.Order(3002));

        Assert.Equal(SyncOutcome.Retrying, await ProcessNextAsync());

        var order = await LoadAsync(id);
        Assert.Equal(OrderStatus.Retrying, order.Status);
        Assert.Equal(1, order.ConsecutiveFailures);
        Assert.NotNull(order.NextAttemptAt);
        await using var ctx = _db.CreateContext();
        var retry = await ctx.OutboxMessages.SingleAsync(m => m.ProcessedAt == null);
        Assert.True(retry.AvailableAt > DateTime.UtcNow.AddSeconds(1), "retry should wait for the backoff delay");
    }

    [Fact]
    public async Task Repeated_transient_failures_end_in_the_dead_letter_table()
    {
        _erp.Behavior = _ => ErpResult.Transient("HTTP 503");
        var id = await IngestAsync(TestData.Order(3003));

        Assert.Equal(SyncOutcome.Retrying, await ProcessNextAsync());
        Assert.Equal(SyncOutcome.Retrying, await ProcessNextAsync());
        Assert.Equal(SyncOutcome.DeadLettered, await ProcessNextAsync());

        var order = await LoadAsync(id);
        Assert.Equal(OrderStatus.DeadLettered, order.Status);
        Assert.Equal(3, order.Attempts.Count);
        Assert.All(order.Attempts, a => Assert.Equal(SyncAttemptStatus.Failed, a.Status));
        await using var ctx = _db.CreateContext();
        var deadLetter = await ctx.DeadLetters.SingleAsync();
        Assert.Equal(DeadLetterReason.MaxAttemptsExceeded, deadLetter.Reason);
        Assert.Equal(3, deadLetter.Attempts);
        Assert.False(await ctx.OutboxMessages.AnyAsync(m => m.ProcessedAt == null), "nothing should be left to retry");
    }

    [Fact]
    public async Task Missing_sku_mapping_is_dead_lettered_at_once_without_calling_the_erp()
    {
        var id = await IngestAsync(TestData.Order(3004, "DE", "GIFT-CARD-50"));

        Assert.Equal(SyncOutcome.DeadLettered, await ProcessNextAsync());

        Assert.Equal(0, _erp.Calls);
        var order = await LoadAsync(id);
        Assert.Equal(SyncAttemptStatus.ValidationFailed, Assert.Single(order.Attempts).Status);
        await using var ctx = _db.CreateContext();
        Assert.Equal(DeadLetterReason.ValidationFailed, (await ctx.DeadLetters.SingleAsync()).Reason);
    }

    [Fact]
    public async Task Erp_rejection_is_not_retried()
    {
        _erp.Behavior = _ => ErpResult.Rejected("HTTP 400: sold-to party blocked");
        await IngestAsync(TestData.Order(3005));

        Assert.Equal(SyncOutcome.DeadLettered, await ProcessNextAsync());

        Assert.Equal(1, _erp.Calls);
        await using var ctx = _db.CreateContext();
        Assert.Equal(DeadLetterReason.RejectedByErp, (await ctx.DeadLetters.SingleAsync()).Reason);
    }

    [Fact]
    public async Task Redelivered_message_is_processed_only_once()
    {
        await IngestAsync(TestData.Order(3006));
        Guid messageId;
        await using (var ctx = _db.CreateContext())
            messageId = (await ctx.OutboxMessages.SingleAsync()).Id;

        await ProcessNextAsync();
        await using (var ctx = _db.CreateContext())
        {
            var outbox = await ctx.OutboxMessages.SingleAsync(m => m.Id == messageId);
            var again = await Processor(ctx).ProcessAsync(new SyncMessage(outbox.Id, outbox.OrderId, outbox.CorrelationId), default);
            Assert.Equal(SyncOutcome.Skipped, again);
        }

        Assert.Equal(1, _erp.Calls);
    }

    [Fact]
    public async Task Replay_gives_a_fresh_retry_budget_and_keeps_history()
    {
        _erp.Behavior = _ => ErpResult.Transient("HTTP 503");
        var id = await IngestAsync(TestData.Order(3007));
        for (var i = 0; i < 3; i++) await ProcessNextAsync();

        Guid deadLetterId;
        await using (var ctx = _db.CreateContext())
            deadLetterId = (await ctx.DeadLetters.SingleAsync()).Id;

        await using (var ctx = _db.CreateContext())
        {
            var service = new DeadLetterService(ctx, TimeProvider.System, NullLogger<DeadLetterService>.Instance);
            Assert.Equal(ReplayResult.Replayed, await service.ReplayAsync(deadLetterId, default));
        }

        var replayed = await LoadAsync(id);
        Assert.Equal(OrderStatus.Received, replayed.Status);
        Assert.Equal(0, replayed.ConsecutiveFailures);

        _erp.Behavior = _ => _erp.Succeed();
        Assert.Equal(SyncOutcome.Synced, await ProcessNextAsync());

        var order = await LoadAsync(id);
        Assert.Equal(OrderStatus.Synced, order.Status);
        Assert.Equal(4, order.Attempts.Count);
        Assert.Equal(4, order.Attempts.Max(a => a.AttemptNumber));
    }

    [Fact]
    public async Task Replay_twice_or_of_unknown_id_is_refused()
    {
        await IngestAsync(TestData.Order(3008, "DE", "GIFT-CARD-50"));
        await ProcessNextAsync();

        await using var ctx = _db.CreateContext();
        var service = new DeadLetterService(ctx, TimeProvider.System, NullLogger<DeadLetterService>.Instance);
        var id = (await ctx.DeadLetters.SingleAsync()).Id;

        Assert.Equal(ReplayResult.Replayed, await service.ReplayAsync(id, default));
        Assert.Equal(ReplayResult.AlreadyReplayed, await service.ReplayAsync(id, default));
        Assert.Equal(ReplayResult.NotFound, await service.ReplayAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Fixing_the_mapping_and_replaying_syncs_the_order()
    {
        var id = await IngestAsync(TestData.Order(3009, "DE", "GIFT-CARD-50"));
        await ProcessNextAsync();

        await using (var ctx = _db.CreateContext())
        {
            var service = new DeadLetterService(ctx, TimeProvider.System, NullLogger<DeadLetterService>.Instance);
            await service.ReplayAsync((await ctx.DeadLetters.SingleAsync()).Id, default);
        }

        var fixedMapping = TestData.Mapping();
        fixedMapping.Materials["GIFT-CARD-50"] = new MaterialMapping { Material = "NS-GIFT50", Unit = "EA" };
        Assert.Equal(SyncOutcome.Synced, await ProcessNextAsync(fixedMapping));
        Assert.Equal(OrderStatus.Synced, (await LoadAsync(id)).Status);
    }

    public void Dispose() => _db.Dispose();
}

public sealed class OutboxDispatcherTests : IDisposable
{
    private readonly SqliteTestDb _db = new();
    private readonly InMemoryMessageQueue _queue = new();

    private OutboxDispatcher Dispatcher()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.CreateContext());
        var provider = services.BuildServiceProvider();
        return new OutboxDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), _queue,
            Options.Create(new SyncOptions()), TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
    }

    private async Task<Guid> SeedAsync(DateTime availableAt, DateTime? dispatchedAt = null)
    {
        await using var ctx = _db.CreateContext();
        var order = new Order
        {
            Id = Guid.NewGuid(),
            ShopOrderId = Random.Shared.NextInt64(1, long.MaxValue),
            OrderName = "#1",
            Status = OrderStatus.Received,
            ReceivedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.Orders.Add(order);
        ctx.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            CreatedAt = DateTime.UtcNow,
            AvailableAt = availableAt,
            DispatchedAt = dispatchedAt,
        });
        await ctx.SaveChangesAsync();
        return order.Id;
    }

    [Fact]
    public async Task Publishes_only_due_messages_and_marks_orders_queued()
    {
        var due = await SeedAsync(DateTime.UtcNow.AddSeconds(-1));
        var later = await SeedAsync(DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(1, await Dispatcher().DispatchDueAsync(default));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var e = _queue.ConsumeAsync(cts.Token).GetAsyncEnumerator();
        Assert.True(await e.MoveNextAsync());
        Assert.Equal(due, e.Current.OrderId);

        await using var ctx = _db.CreateContext();
        Assert.Equal(OrderStatus.Queued, (await ctx.Orders.SingleAsync(o => o.Id == due)).Status);
        Assert.Equal(OrderStatus.Received, (await ctx.Orders.SingleAsync(o => o.Id == later)).Status);
    }

    [Fact]
    public async Task Recovery_redispatches_messages_lost_with_the_in_memory_queue()
    {
        await SeedAsync(DateTime.UtcNow.AddSeconds(-10), dispatchedAt: DateTime.UtcNow.AddSeconds(-5));
        var dispatcher = Dispatcher();

        Assert.Equal(0, await dispatcher.DispatchDueAsync(default));
        Assert.Equal(1, await dispatcher.RecoverAsync(default));
        Assert.Equal(1, await dispatcher.DispatchDueAsync(default));
    }

    public void Dispose() => _db.Dispose();
}
