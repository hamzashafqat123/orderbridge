using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrderBridge.Core.Shop;

/// <summary>The subset of a Shopify-style <c>orders/create</c> webhook body that the integration needs.</summary>
public sealed class ShopOrder
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("total_price")] public decimal TotalPrice { get; set; }
    [JsonPropertyName("customer")] public ShopCustomer? Customer { get; set; }
    [JsonPropertyName("shipping_address")] public ShopAddress? ShippingAddress { get; set; }
    [JsonPropertyName("line_items")] public List<ShopLineItem> LineItems { get; set; } = new();
}

public sealed class ShopCustomer
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
}

public sealed class ShopAddress
{
    [JsonPropertyName("city")] public string? City { get; set; }
    [JsonPropertyName("country_code")] public string? CountryCode { get; set; }
}

public sealed class ShopLineItem
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("quantity")] public int Quantity { get; set; }
    [JsonPropertyName("price")] public decimal Price { get; set; }
}

public static class ShopJson
{
    /// <summary>Shopify sends money as strings ("19.99"), so numbers may be read from strings.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };
}

/// <summary>Structural checks on the inbound payload. Business mapping rules live in the mapper.</summary>
public static class ShopOrderValidator
{
    public static Dictionary<string, string[]> Validate(ShopOrder order)
    {
        var errors = new Dictionary<string, string[]>();
        if (order.Id <= 0) errors["id"] = ["Order id must be a positive number."];
        if (order.CreatedAt is null) errors["created_at"] = ["created_at is required."];
        if (string.IsNullOrWhiteSpace(order.Currency) || order.Currency.Length != 3)
            errors["currency"] = ["currency must be a 3-letter ISO code."];
        if (string.IsNullOrWhiteSpace(order.ShippingAddress?.CountryCode))
            errors["shipping_address.country_code"] = ["A shipping country is required."];
        if (order.LineItems.Count == 0)
            errors["line_items"] = ["At least one line item is required."];
        else if (order.LineItems.Any(l => l.Quantity <= 0))
            errors["line_items"] = ["Every line item needs a quantity greater than zero."];
        return errors;
    }
}
