using System.Text.Json.Serialization;

namespace ShopInventory.DTOs;

public class VanSalesLegacyOrderItemDto
{
    [JsonPropertyName("order_id")]
    public int OrderId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("quantity")]
    public int Quantity { get; set; }

    [JsonPropertyName("price")]
    public double Price { get; set; }

    [JsonPropertyName("price_total")]
    public double PriceTotal { get; set; }

    /// <summary>How many of this line the office has credited back; 0 when none.</summary>
    [JsonPropertyName("credited_quantity")]
    public double CreditedQuantity { get; set; }

    /// <summary>What was credited back on this line, tax included; 0 when nothing.</summary>
    [JsonPropertyName("credited_amount")]
    public double CreditedAmount { get; set; }

    /// <summary>
    /// <see cref="Price"/> in the invoice's <see cref="VanSalesLegacyOrderDto.DocCurrency"/>. Absent, like the
    /// other <c>doc_</c> fields here, when the invoice carries none.
    /// </summary>
    [JsonPropertyName("doc_price")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocPrice { get; set; }

    /// <summary><see cref="PriceTotal"/> in the invoice's own currency.</summary>
    [JsonPropertyName("doc_price_total")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocPriceTotal { get; set; }

    /// <summary>
    /// <see cref="CreditedQuantity"/> as the invoice's own currency gives it. A SAP memo's quantity is worked
    /// out from its money, and only the two figures in the currency both were priced in divide exactly.
    /// </summary>
    [JsonPropertyName("doc_credited_quantity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocCreditedQuantity { get; set; }

    /// <summary><see cref="CreditedAmount"/> in the invoice's own currency.</summary>
    [JsonPropertyName("doc_credited_amount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocCreditedAmount { get; set; }
}