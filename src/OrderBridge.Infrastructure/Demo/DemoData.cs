using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderBridge.Core.Domain;
using OrderBridge.Core.Erp;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Shop;
using OrderBridge.Infrastructure.Data;

namespace OrderBridge.Infrastructure.Demo;

/// <summary>Generates realistic shop orders that match the default mapping tables in appsettings.json.</summary>
public static class DemoData
{
    private static readonly (string Sku, string Title, decimal Price)[] Catalogue =
    [
        ("TEE-ORG-WHT-M", "Organic cotton tee, white, M", 24.00m),
        ("TEE-ORG-BLK-L", "Organic cotton tee, black, L", 24.00m),
        ("HOODIE-NAVY-M", "Heavyweight hoodie, navy, M", 69.00m),
        ("CAP-WOOL-GRY", "Wool cap, grey", 29.00m),
        ("MUG-CERAMIC-350", "Ceramic mug 350 ml", 14.50m),
        ("TOTE-CANVAS", "Canvas tote bag", 19.00m),
        ("SOCKS-3PK", "Merino socks, 3-pack", 21.00m),
    ];

    /// <summary>Gift cards are typically not stock materials in the ERP, so this SKU is deliberately unmapped.</summary>
    public const string UnmappedSku = "GIFT-CARD-50";

    private static readonly (string Country, string Currency, string City)[] Destinations =
    [
        ("DE", "EUR", "Hamburg"), ("DE", "EUR", "Munich"), ("US", "USD", "Austin"),
        ("US", "USD", "Chicago"), ("GB", "GBP", "Leeds"), ("PK", "PKR", "Lahore"),
    ];

    private static readonly string[] FirstNames = ["Anna", "Jonas", "Maya", "Omar", "Lena", "Sara", "Ali", "Tom"];
    private static readonly string[] LastNames = ["Weber", "Khan", "Smith", "Fischer", "Rossi", "Malik", "Brown"];

    public static ShopOrder CreateOrder(Random rng, long id, DateTimeOffset createdAt, bool includeUnmappedSku = false)
    {
        var destination = Destinations[rng.Next(Destinations.Length)];
        var lines = new List<ShopLineItem>();
        var lineCount = rng.Next(1, 4);
        foreach (var product in Catalogue.OrderBy(_ => rng.Next()).Take(lineCount))
        {
            lines.Add(new ShopLineItem
            {
                Id = id * 10 + lines.Count + 1,
                Sku = product.Sku,
                Title = product.Title,
                Quantity = rng.Next(1, 4),
                Price = product.Price,
            });
        }

        if (includeUnmappedSku)
            lines.Add(new ShopLineItem { Id = id * 10 + 9, Sku = UnmappedSku, Title = "Gift card 50", Quantity = 1, Price = 50m });

        var first = FirstNames[rng.Next(FirstNames.Length)];
        var last = LastNames[rng.Next(LastNames.Length)];
        // A few orders come from a known B2B customer that has its own sold-to party.
        var customerId = rng.Next(5) == 0 ? 7001L : 9_000_000 + rng.Next(100_000);

        return new ShopOrder
        {
            Id = id,
            Name = "#" + (id % 100_000).ToString(CultureInfo.InvariantCulture),
            Email = $"{first}.{last}@example.com".ToLowerInvariant(),
            CreatedAt = createdAt,
            Currency = destination.Currency,
            TotalPrice = lines.Sum(l => l.Price * l.Quantity),
            Customer = new ShopCustomer { Id = customerId, FirstName = first, LastName = last },
            ShippingAddress = new ShopAddress { City = destination.City, CountryCode = destination.Country },
            LineItems = lines,
        };
    }

    /// <summary>Unique, increasing order ids for simulated orders.</summary>
    public static long NextOrderId(TimeProvider clock, int offset) =>
        clock.GetUtcNow().ToUnixTimeMilliseconds() * 100 + offset;
}

/// <summary>Seeds a few hours of history so the dashboard is not empty on first start.</summary>
public static class DemoSeeder
{
    public static async Task<int> SeedAsync(OrderBridgeDbContext db, ISalesOrderMapper mapper, TimeProvider clock, CancellationToken ct = default)
    {
        if (await db.Orders.AnyAsync(ct)) return 0;

        var rng = new Random(42);
        var now = clock.GetUtcNow();
        var documentNumber = 12_300;
        const int count = 14;

        for (var i = 0; i < count; i++)
        {
            var createdAt = now.AddMinutes(-(count - i) * 23);
            var scenario = i switch { 4 => "unmapped", 9 => "outage", 2 or 7 or 11 => "flaky", _ => "ok" };
            var shop = DemoData.CreateOrder(rng, 5_100_000_000 + i, createdAt, includeUnmappedSku: scenario == "unmapped");
            var receivedAt = createdAt.UtcDateTime.AddSeconds(2);
            var correlationId = Guid.NewGuid().ToString("N");

            var order = new Order
            {
                Id = Guid.NewGuid(),
                ShopOrderId = shop.Id,
                WebhookId = Guid.NewGuid().ToString(),
                OrderName = shop.Name!,
                CustomerEmail = shop.Email,
                CountryCode = shop.ShippingAddress!.CountryCode!,
                Currency = shop.Currency!,
                TotalPrice = shop.TotalPrice,
                LineCount = shop.LineItems.Count,
                RawPayload = JsonSerializer.Serialize(shop, ShopJson.Options),
                CorrelationId = correlationId,
                ReceivedAt = receivedAt,
            };

            var at = receivedAt.AddSeconds(1);
            void AddAttempt(SyncAttemptStatus status, string? error, string? doc)
            {
                order.AttemptCount++;
                order.Attempts.Add(new SyncAttempt
                {
                    AttemptNumber = order.AttemptCount,
                    Status = status,
                    StartedAt = at,
                    DurationMs = rng.Next(80, 420),
                    Error = error,
                    ErpDocumentNumber = doc,
                    CorrelationId = correlationId,
                });
                at = at.AddSeconds(Math.Pow(2, order.AttemptCount));
            }

            if (scenario == "unmapped")
            {
                var error = "";
                try { mapper.Map(shop); }
                catch (MappingException ex) { error = ex.Message; }
                AddAttempt(SyncAttemptStatus.ValidationFailed, error, null);
                DeadLetter(db, order, DeadLetterReason.ValidationFailed, error, at);
            }
            else if (scenario == "outage")
            {
                const string error = "ERP returned HTTP 503 after retries: simulated outage";
                order.SalesOrderPayload = JsonSerializer.Serialize(mapper.Map(shop), ErpJson.Options);
                for (var a = 0; a < 4; a++) AddAttempt(SyncAttemptStatus.Failed, error, null);
                order.ConsecutiveFailures = 4;
                DeadLetter(db, order, DeadLetterReason.MaxAttemptsExceeded, error, at);
            }
            else
            {
                order.SalesOrderPayload = JsonSerializer.Serialize(mapper.Map(shop), ErpJson.Options);
                if (scenario == "flaky") AddAttempt(SyncAttemptStatus.Failed, "ERP call timed out.", null);
                var doc = (documentNumber++).ToString("D10", CultureInfo.InvariantCulture);
                AddAttempt(SyncAttemptStatus.Succeeded, null, doc);
                order.Status = OrderStatus.Synced;
                order.ErpDocumentNumber = doc;
                order.SyncedAt = at;
            }

            order.UpdatedAt = at;
            db.Orders.Add(order);
        }

        await db.SaveChangesAsync(ct);
        return count;
    }

    private static void DeadLetter(OrderBridgeDbContext db, Order order, DeadLetterReason reason, string error, DateTime at)
    {
        order.Status = OrderStatus.DeadLettered;
        order.LastError = error;
        db.DeadLetters.Add(new DeadLetter
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Reason = reason,
            Error = error,
            Attempts = order.AttemptCount,
            CreatedAt = at,
        });
    }
}
