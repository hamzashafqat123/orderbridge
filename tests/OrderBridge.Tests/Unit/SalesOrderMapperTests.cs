using System.Text.Json;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Shop;
using OrderBridge.Core.Sync;

namespace OrderBridge.Tests.Unit;

public class SalesOrderMapperTests
{
    private readonly SalesOrderMapper _mapper = new(TestData.Mapping());

    [Fact]
    public void Maps_header_from_country_and_config()
    {
        var payload = _mapper.Map(TestData.Order(1001, "DE"));

        Assert.Equal("OR", payload.SalesOrderType);
        Assert.Equal("1010", payload.SalesOrganization);
        Assert.Equal("10", payload.DistributionChannel);
        Assert.Equal("00", payload.OrganizationDivision);
        Assert.Equal("#1001", payload.PurchaseOrderByCustomer);
        Assert.Equal("2026-12-01", payload.CustomerPurchaseOrderDate);
        Assert.Equal("EUR", payload.TransactionCurrency);
    }

    [Fact]
    public void Unknown_customer_uses_the_one_time_customer_of_the_sales_org()
    {
        var payload = _mapper.Map(TestData.Order(1001, "US"));
        Assert.Equal("0000900017", payload.SoldToParty);
        Assert.Equal("1710", payload.SalesOrganization);
    }

    [Fact]
    public void Known_customer_uses_its_own_sold_to_party()
    {
        var order = TestData.Order();
        order.Customer!.Id = 7001;
        Assert.Equal("0000100123", _mapper.Map(order).SoldToParty);
    }

    [Fact]
    public void Maps_items_with_sap_item_numbers_material_unit_and_plant()
    {
        var payload = _mapper.Map(TestData.Order(1001, "DE", "TEE-ORG-WHT-M", "SOCKS-3PK"));

        Assert.Collection(payload.Items,
            first =>
            {
                Assert.Equal("10", first.SalesOrderItem);
                Assert.Equal("FG-100231", first.Material);
                Assert.Equal("EA", first.RequestedQuantityUnit);
                Assert.Equal(2, first.RequestedQuantity);
                Assert.Equal(24m, first.NetPriceAmount);
                Assert.Equal("1010", first.ProductionPlant);
            },
            second =>
            {
                Assert.Equal("20", second.SalesOrderItem);
                Assert.Equal("FG-100610", second.Material);
                Assert.Equal("PAK", second.RequestedQuantityUnit);
            });
    }

    [Fact]
    public void Sku_lookup_ignores_case()
    {
        var payload = _mapper.Map(TestData.Order(1001, "de", "tee-org-wht-m"));
        Assert.Equal("FG-100231", payload.Items.Single().Material);
        Assert.Equal("1010", payload.SalesOrganization);
    }

    [Fact]
    public void Missing_sku_mapping_is_a_validation_error_naming_the_sku()
    {
        var ex = Assert.Throws<MappingException>(() => _mapper.Map(TestData.Order(1001, "DE", "TEE-ORG-WHT-M", "GIFT-CARD-50")));
        Assert.Contains(ex.Errors, e => e.Contains("GIFT-CARD-50"));
    }

    [Fact]
    public void Unknown_country_is_a_validation_error()
    {
        var ex = Assert.Throws<MappingException>(() => _mapper.Map(TestData.Order(1001, "FR")));
        Assert.Contains(ex.Errors, e => e.Contains("'FR'"));
    }

    [Fact]
    public void Reports_all_problems_at_once()
    {
        var ex = Assert.Throws<MappingException>(() => _mapper.Map(TestData.Order(1001, "FR", "NOPE-1", "NOPE-2")));
        Assert.Equal(3, ex.Errors.Count);
    }

    [Fact]
    public void Purchase_order_number_is_cut_to_the_sap_field_length()
    {
        var order = TestData.Order();
        order.Name = new string('X', 50);
        Assert.Equal(35, _mapper.Map(order).PurchaseOrderByCustomer.Length);
    }

    [Fact]
    public void Serialized_payload_uses_sap_field_names()
    {
        var json = JsonSerializer.Serialize(_mapper.Map(TestData.Order()));
        Assert.Contains("\"SalesOrganization\":\"1010\"", json);
        Assert.Contains("\"to_Item\":[", json);
    }
}

public class ShopOrderValidatorTests
{
    [Fact]
    public void Shopify_string_prices_are_parsed()
    {
        const string json = """
            {"id":5001,"name":"#5001","created_at":"2026-12-01T10:00:00Z","currency":"EUR","total_price":"39.98",
             "shipping_address":{"country_code":"DE"},
             "line_items":[{"id":1,"sku":"TEE-ORG-WHT-M","quantity":2,"price":"19.99"}]}
            """;
        var order = JsonSerializer.Deserialize<ShopOrder>(json, ShopJson.Options)!;
        Assert.Equal(19.99m, order.LineItems[0].Price);
        Assert.Empty(ShopOrderValidator.Validate(order));
    }

    [Fact]
    public void Flags_missing_line_items_country_and_currency()
    {
        var errors = ShopOrderValidator.Validate(new ShopOrder { Id = 1, CreatedAt = DateTimeOffset.UtcNow });
        Assert.Contains("line_items", errors.Keys);
        Assert.Contains("shipping_address.country_code", errors.Keys);
        Assert.Contains("currency", errors.Keys);
    }

    [Fact]
    public void Flags_non_positive_quantity()
    {
        var order = TestData.Order();
        order.LineItems[0].Quantity = 0;
        Assert.Contains("line_items", ShopOrderValidator.Validate(order).Keys);
    }
}

public class BackoffTests
{
    private static readonly SyncOptions Options = new() { BaseDelaySeconds = 2, MaxDelaySeconds = 60 };

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(10, 60)] // capped
    public void Grows_exponentially_and_is_capped(int failures, double expectedSeconds)
    {
        Assert.Equal(expectedSeconds, Backoff.ForAttempt(failures, Options, jitter: 0.5).TotalSeconds, precision: 3);
    }

    [Fact]
    public void Jitter_stays_within_twenty_percent()
    {
        Assert.Equal(1.6, Backoff.ForAttempt(1, Options, 0).TotalSeconds, 3);
        Assert.True(Backoff.ForAttempt(1, Options, 0.999).TotalSeconds < 2.4);
    }
}
