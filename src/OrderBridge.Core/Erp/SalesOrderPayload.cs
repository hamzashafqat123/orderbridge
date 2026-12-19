using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrderBridge.Core.Erp;

/// <summary>
/// SAP-style sales order create request. Field names follow the S/4HANA
/// API_SALES_ORDER_SRV entity (A_SalesOrder / A_SalesOrderItem) so the shape is familiar.
/// </summary>
public sealed class SalesOrderPayload
{
    [JsonPropertyName("SalesOrderType")] public string SalesOrderType { get; set; } = "";
    [JsonPropertyName("SalesOrganization")] public string SalesOrganization { get; set; } = "";
    [JsonPropertyName("DistributionChannel")] public string DistributionChannel { get; set; } = "";
    [JsonPropertyName("OrganizationDivision")] public string OrganizationDivision { get; set; } = "";
    [JsonPropertyName("SoldToParty")] public string SoldToParty { get; set; } = "";
    [JsonPropertyName("PurchaseOrderByCustomer")] public string PurchaseOrderByCustomer { get; set; } = "";
    [JsonPropertyName("CustomerPurchaseOrderDate")] public string CustomerPurchaseOrderDate { get; set; } = "";
    [JsonPropertyName("TransactionCurrency")] public string TransactionCurrency { get; set; } = "";
    [JsonPropertyName("to_Item")] public List<SalesOrderItemPayload> Items { get; set; } = new();
}

public sealed class SalesOrderItemPayload
{
    [JsonPropertyName("SalesOrderItem")] public string SalesOrderItem { get; set; } = "";
    [JsonPropertyName("Material")] public string Material { get; set; } = "";
    [JsonPropertyName("SalesOrderItemText")] public string? SalesOrderItemText { get; set; }
    [JsonPropertyName("RequestedQuantity")] public decimal RequestedQuantity { get; set; }
    [JsonPropertyName("RequestedQuantityUnit")] public string RequestedQuantityUnit { get; set; } = "";
    [JsonPropertyName("NetPriceAmount")] public decimal NetPriceAmount { get; set; }
    [JsonPropertyName("ProductionPlant")] public string ProductionPlant { get; set; } = "";
}

/// <summary>OData v2 style response envelope: <c>{ "d": { "SalesOrder": "0000012345" } }</c>.</summary>
public sealed class SalesOrderCreatedEnvelope
{
    [JsonPropertyName("d")] public SalesOrderCreated? D { get; set; }
}

public sealed class SalesOrderCreated
{
    [JsonPropertyName("SalesOrder")] public string? SalesOrder { get; set; }
}

public static class ErpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
