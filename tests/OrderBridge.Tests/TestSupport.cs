using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderBridge.Core.Erp;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Ports;
using OrderBridge.Core.Security;
using OrderBridge.Core.Shop;
using OrderBridge.Infrastructure;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Tests;

/// <summary>ERP stand-in for tests. Behaviour can be swapped at runtime.</summary>
public sealed class FakeErpClient : IErpClient
{
    private int _calls;
    private int _nextDocument = 50_000;

    public FakeErpClient() => Behavior = _ => Succeed();

    public Func<SalesOrderPayload, ErpResult> Behavior { get; set; }
    public int Calls => Volatile.Read(ref _calls);
    public ConcurrentQueue<(SalesOrderPayload Payload, string CorrelationId)> Received { get; } = new();

    public ErpResult Succeed() =>
        ErpResult.Created(Interlocked.Increment(ref _nextDocument).ToString("D10", CultureInfo.InvariantCulture));

    public Task<ErpResult> CreateSalesOrderAsync(SalesOrderPayload payload, string correlationId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Received.Enqueue((payload, correlationId));
        return Task.FromResult(Behavior(payload));
    }
}

/// <summary>In-memory SQLite database that lives as long as this object.</summary>
public sealed class SqliteTestDb : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public SqliteTestDb()
    {
        _connection.Open();
        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    public OrderBridgeDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<OrderBridgeDbContext>().UseSqlite(_connection).Options);

    public void Dispose() => _connection.Dispose();
}

public static class TestData
{
    public static MappingOptions Mapping() => new()
    {
        SalesOrderType = "OR",
        DistributionChannel = "10",
        Division = "00",
        Countries =
        {
            ["DE"] = new SalesAreaMapping { SalesOrg = "1010", Plant = "1010", OneTimeCustomer = "0000900010" },
            ["US"] = new SalesAreaMapping { SalesOrg = "1710", Plant = "1710", OneTimeCustomer = "0000900017" },
        },
        Materials =
        {
            ["TEE-ORG-WHT-M"] = new MaterialMapping { Material = "FG-100231", Unit = "EA" },
            ["SOCKS-3PK"] = new MaterialMapping { Material = "FG-100610", Unit = "PAK" },
        },
        Customers = { ["7001"] = "0000100123" },
    };

    public static ShopOrder Order(long id = 1001, string country = "DE", params string[] skus)
    {
        if (skus.Length == 0) skus = ["TEE-ORG-WHT-M"];
        return new ShopOrder
        {
            Id = id,
            Name = $"#{id}",
            Email = "anna@example.com",
            CreatedAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero),
            Currency = "EUR",
            TotalPrice = 48m * skus.Length,
            Customer = new ShopCustomer { Id = 42, FirstName = "Anna", LastName = "Weber" },
            ShippingAddress = new ShopAddress { City = "Hamburg", CountryCode = country },
            LineItems = skus.Select((sku, i) => new ShopLineItem
            {
                Id = id * 10 + i,
                Sku = sku,
                Title = "Item " + sku,
                Quantity = 2,
                Price = 24m,
            }).ToList(),
        };
    }

    public static string Json(ShopOrder order) => JsonSerializer.Serialize(order, ShopJson.Options);

    public static HttpRequestMessage SignedWebhook(string json, string secret, string? webhookId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/orders")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebhookSignature.HeaderName, WebhookSignature.Compute(Encoding.UTF8.GetBytes(json), secret));
        if (webhookId is not null) request.Headers.Add("X-Shop-Webhook-Id", webhookId);
        return request;
    }

    /// <summary>Polls until the condition holds (background workers are asynchronous).</summary>
    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> probe, Func<T, bool> done, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        T last;
        do
        {
            last = await probe();
            if (done(last)) return last;
            await Task.Delay(50);
        }
        while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Condition not met in {timeoutMs} ms. Last value: {JsonSerializer.Serialize(last)}");
    }
}

/// <summary>Boots the real app against a throwaway SQLite file and a fake ERP client.</summary>
public sealed class OrderBridgeFactory : WebApplicationFactory<Program>
{
    public const string Secret = "test-webhook-secret";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"orderbridge-test-{Guid.NewGuid():N}.db");

    public FakeErpClient Erp { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrderBridge"] = $"Data Source={_dbPath}",
            ["Shop:WebhookSecret"] = Secret,
            ["Demo:Enabled"] = "true",
            ["Demo:Seed"] = "false",
            ["MockErp:LatencyMs"] = "0",
            ["Sync:MaxAttempts"] = "3",
            ["Sync:BaseDelaySeconds"] = "0.05",
            ["Sync:MaxDelaySeconds"] = "0.2",
            ["Sync:OutboxPollMilliseconds"] = "50",
            ["Logging:LogLevel:Default"] = "Warning",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IErpClient>();
            services.AddSingleton<IErpClient>(Erp);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        DependencyInjection.ClearSqlitePools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch (IOException) { }
        }
    }
}
