using System.Globalization;
using OrderBridge.Core.Erp;
using OrderBridge.Core.Shop;

namespace OrderBridge.Core.Mapping;

/// <summary>Configurable mapping tables, bound from the "Mapping" config section.</summary>
public sealed class MappingOptions
{
    public const string Section = "Mapping";

    /// <summary>SAP order type, e.g. OR (standard order).</summary>
    public string SalesOrderType { get; set; } = "OR";
    public string DistributionChannel { get; set; } = "10";
    public string Division { get; set; } = "00";

    /// <summary>Shipping country (ISO-2) to sales area, plant and one-time customer account.</summary>
    public Dictionary<string, SalesAreaMapping> Countries { get; set; } = new();

    /// <summary>Shop SKU to ERP material number and unit of measure.</summary>
    public Dictionary<string, MaterialMapping> Materials { get; set; } = new();

    /// <summary>Optional: known shop customer id to ERP sold-to party. Others use the country's one-time customer.</summary>
    public Dictionary<string, string> Customers { get; set; } = new();
}

public sealed class SalesAreaMapping
{
    public string SalesOrg { get; set; } = "";
    public string Plant { get; set; } = "";
    public string OneTimeCustomer { get; set; } = "";
}

public sealed class MaterialMapping
{
    public string Material { get; set; } = "";
    public string Unit { get; set; } = "EA";
}

/// <summary>
/// Raised when an order cannot be turned into a valid sales order. This is a data problem,
/// so retrying will not help: the worker dead-letters the order straight away.
/// </summary>
public sealed class MappingException(IReadOnlyList<string> errors) : Exception(string.Join(" ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

public interface ISalesOrderMapper
{
    SalesOrderPayload Map(ShopOrder order);
}

public sealed class SalesOrderMapper(MappingOptions options) : ISalesOrderMapper
{
    // SAP field lengths: BSTKD (customer PO) is 35 characters, item short text is 40.
    private const int PurchaseOrderMaxLength = 35;
    private const int ItemTextMaxLength = 40;

    public SalesOrderPayload Map(ShopOrder order)
    {
        var errors = new List<string>();

        var country = order.ShippingAddress?.CountryCode?.Trim();
        SalesAreaMapping? area = null;
        if (string.IsNullOrEmpty(country))
            errors.Add("Order has no shipping country.");
        else if ((area = Find(options.Countries, country)) is null)
            errors.Add($"No sales organization is mapped for country '{country}'.");

        if (order.CreatedAt is null)
            errors.Add("Order has no created_at date.");
        if (order.LineItems.Count == 0)
            errors.Add("Order has no line items.");

        var items = new List<SalesOrderItemPayload>();
        var itemNumber = 10; // SAP convention: items 10, 20, 30...
        foreach (var line in order.LineItems)
        {
            if (string.IsNullOrWhiteSpace(line.Sku))
            {
                errors.Add($"Line item {line.Id} has no SKU.");
                continue;
            }

            var material = Find(options.Materials, line.Sku.Trim());
            if (material is null)
            {
                errors.Add($"No material is mapped for SKU '{line.Sku}'.");
                continue;
            }

            if (line.Quantity <= 0)
                errors.Add($"SKU '{line.Sku}' has quantity {line.Quantity}.");

            items.Add(new SalesOrderItemPayload
            {
                SalesOrderItem = itemNumber.ToString(CultureInfo.InvariantCulture),
                Material = material.Material,
                SalesOrderItemText = Truncate(line.Title, ItemTextMaxLength),
                RequestedQuantity = line.Quantity,
                RequestedQuantityUnit = material.Unit,
                NetPriceAmount = line.Price,
                ProductionPlant = area?.Plant ?? "",
            });
            itemNumber += 10;
        }

        if (errors.Count > 0)
            throw new MappingException(errors);

        var soldTo = order.Customer is { } customer
                     && options.Customers.TryGetValue(customer.Id.ToString(CultureInfo.InvariantCulture), out var known)
            ? known
            : area!.OneTimeCustomer;

        return new SalesOrderPayload
        {
            SalesOrderType = options.SalesOrderType,
            SalesOrganization = area!.SalesOrg,
            DistributionChannel = options.DistributionChannel,
            OrganizationDivision = options.Division,
            SoldToParty = soldTo,
            PurchaseOrderByCustomer = Truncate(order.Name ?? order.Id.ToString(CultureInfo.InvariantCulture), PurchaseOrderMaxLength)!,
            CustomerPurchaseOrderDate = order.CreatedAt!.Value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TransactionCurrency = order.Currency?.ToUpperInvariant() ?? "",
            Items = items,
        };
    }

    // Config binding does not preserve dictionary comparers, so look up case-insensitively here.
    private static T? Find<T>(Dictionary<string, T> table, string key) where T : class
    {
        if (table.TryGetValue(key, out var exact)) return exact;
        foreach (var (k, v) in table)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
