using System.Text.Json.Serialization;

namespace ShopInventory.DTOs;

public class VanSalesLegacyOrderDto
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("customer_id")]
    public int CustomerId { get; set; }

    [JsonPropertyName("ref")]
    public string Reference { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// The currency of the amounts here. On an invoice always US dollars, whatever currency it was raised in:
    /// the handset shows, adds up and prints every amount as dollars. <see cref="DocCurrency"/> is the one it
    /// was raised in.
    /// </summary>
    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("item")]
    public int Item { get; set; }

    [JsonPropertyName("units")]
    public int Units { get; set; }

    /// <summary>The document total before tax.</summary>
    [JsonPropertyName("price")]
    public double Price { get; set; }

    /// <summary>
    /// The document total the customer is billed — tax included, as the server worked it out.
    /// </summary>
    /// <remarks>
    /// Only the net used to be sent, so the handset added the tax back itself, at a rate it guesses
    /// when it has no fiscal lease. Two things went wrong with that and only one of them is a cent.
    ///
    /// <para>The cent: <c>SalesOrderLineEntity.LineTotal</c> is <c>decimal(18,2)</c> where
    /// <c>UnitPrice</c> is <c>decimal(18,4)</c>, so a line of 1 × 0.5455 is stored as 0.55. Taxing
    /// that rounded net crosses a rounding midpoint the true net does not —
    /// <c>Round(0.55 × 15.5%) = 0.09</c> against <c>Round(0.5455 × 15.5%) = 0.08</c> — and SO3442 came
    /// out a cent over on the handset's own list.</para>
    ///
    /// <para>The larger one: the rate. A handset with no lease falls back to a fixed percentage, so a
    /// line carrying any other rate is restated at the wrong one. The server holds the real figure
    /// either way, and this is it, so the handset no longer has to derive what is already known.</para>
    ///
    /// <para>Null rather than zero when a caller cannot supply it, because a handset must be able to
    /// tell "the server did not say" from "this order is worth nothing" — the old derivation is what
    /// it falls back to, and a zero here would silently price every order at nothing.</para>
    /// </remarks>
    [JsonPropertyName("gross")]
    public double? Gross { get; set; }

    [JsonPropertyName("doc_date")]
    public string DocDate { get; set; } = string.Empty;

    [JsonPropertyName("due_date")]
    public string DueDate { get; set; } = string.Empty;

    [JsonPropertyName("invoice")]
    public string Invoice { get; set; } = string.Empty;

    [JsonPropertyName("doc_num")]
    public string DocNum { get; set; } = string.Empty;

    [JsonPropertyName("doc_entry")]
    public string DocEntry { get; set; } = string.Empty;

    [JsonPropertyName("purchase_orders")]
    public string PurchaseOrders { get; set; } = string.Empty;

    [JsonPropertyName("fiscalized")]
    public int Fiscalized { get; set; }

    [JsonPropertyName("verification")]
    public string Verification { get; set; } = string.Empty;

    [JsonPropertyName("qrcode")]
    public string QrCode { get; set; } = string.Empty;

    /// <summary>
    /// The fiscal day this invoice was signed in, off the same fiscal record as
    /// <see cref="Verification"/>. Empty for anything not fiscalised.
    /// </summary>
    /// <remarks>
    /// The handset prints it under the QR on a reprint. It used to ask <c>GET /vansales/fiscal</c> instead,
    /// which answers with the most recent fiscal transaction on the server, whichever invoice that was,
    /// so a reprint could only ever have carried another document's day.
    /// </remarks>
    [JsonPropertyName("fiscal_day")]
    public string FiscalDay { get; set; } = string.Empty;

    /// <summary>The serial of the fiscal device that signed this invoice.</summary>
    [JsonPropertyName("device_serial")]
    public string DeviceSerial { get; set; } = string.Empty;

    /// <summary>The receipt's global number on that device, or empty.</summary>
    [JsonPropertyName("receipt_global_no")]
    public string ReceiptGlobalNo { get; set; } = string.Empty;

    /// <summary>
    /// The number the office knows this sale by — "INV2327" — when the invoice records a sale that was
    /// fiscalised before it reached SAP. Empty for any other invoice.
    /// </summary>
    /// <remarks>
    /// The handset titles an invoice <c>{type}{id}</c>, and <see cref="Id"/> is the SAP DocEntry, so a
    /// van sale the office lists as INV2327 read "INV2387710" on the phone that sold it. The DocEntry
    /// has to stay in <see cref="Id"/>: the proof-of-delivery upload sends it back as the document to
    /// file against, and a sale id there would collide with a sales order's. So the sale number is
    /// carried beside it, for the handset to show and print in place of the composed title.
    /// </remarks>
    [JsonPropertyName("sale_number")]
    public string SaleNumber { get; set; } = string.Empty;

    /// <summary>
    /// How much of this invoice has been credited back, tax-inclusive like <see cref="Gross"/>; 0 when
    /// nothing has. The handset shows the invoice as credited and nets its sales totals by this.
    /// </summary>
    [JsonPropertyName("credited")]
    public double Credited { get; set; }

    /// <summary>The numbers of the credits behind <see cref="Credited"/>, comma-separated; empty when none.</summary>
    [JsonPropertyName("credit_notes")]
    public string CreditNotes { get; set; } = string.Empty;

    /// <summary>
    /// The currency a foreign invoice was raised in, "ZiG", and the promise that every <c>doc_</c> amount on it
    /// and on its lines is in that currency. Absent on a dollar invoice, on a sales order, and on a foreign
    /// invoice with any amount that could not be stated in its own currency; none of the other <c>doc_</c>
    /// amounts is sent then either, and the dollar ones are all there is.
    /// </summary>
    /// <remarks>
    /// Beside the dollar amounts rather than in place of them. Handsets up to release 2.1.6 show every amount
    /// with a "$" and add all invoices into one takings figure, so they have to go on being sent dollars, and
    /// they ignore a field they do not know.
    /// </remarks>
    [JsonPropertyName("doc_currency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocCurrency { get; set; }

    /// <summary><see cref="Price"/> in <see cref="DocCurrency"/>.</summary>
    [JsonPropertyName("doc_price")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocPrice { get; set; }

    /// <summary><see cref="Gross"/> in <see cref="DocCurrency"/>.</summary>
    [JsonPropertyName("doc_gross")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocGross { get; set; }

    /// <summary><see cref="Credited"/> in <see cref="DocCurrency"/>; 0 when nothing has been.</summary>
    [JsonPropertyName("doc_credited")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DocCredited { get; set; }

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("timestamps")]
    public VanSalesLegacyTimestampsDto Timestamps { get; set; } = new();

    [JsonPropertyName("pod")]
    public VanSalesLegacyPodDto Pod { get; set; } = new();

    [JsonPropertyName("order_items")]
    public List<VanSalesLegacyOrderItemDto> OrderItems { get; set; } = new();

    [JsonPropertyName("FiscalizedText")]
    public string FiscalizedText { get; set; } = string.Empty;

    [JsonPropertyName("FiscalizedTextColor")]
    public string FiscalizedTextColor { get; set; } = string.Empty;
}