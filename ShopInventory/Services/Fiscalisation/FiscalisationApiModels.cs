using System.Text.Json.Serialization;

namespace ShopInventory.Services.Fiscalisation;

// Wire contract for the Fiscalisation platform's /api surface. Copied field-for-field from the
// platform's own FiscalIntegrationEndpoints.ApiModels.cs and Sap/SapServiceLayerDtos.cs, the same way
// its SAP bridge carries a copy. There is no shared contracts package, so nothing checks that the two
// stay in step — that is a human check when the platform's API changes.
//
// The platform registers no JsonStringEnumConverter on its HTTP surface, so these enums travel as
// integers in request and response bodies. The numeric values below are therefore load-bearing.

public enum ReceiptType
{
    FiscalInvoice = 0,
    CreditNote = 1,
    DebitNote = 2
}

public enum MoneyType
{
    Cash = 0,
    Card = 1,
    MobileWallet = 2,
    Coupon = 3,
    Credit = 4,
    BankTransfer = 5,
    Other = 6
}

public enum ReceiptPrintForm
{
    Receipt48 = 0,
    InvoiceA4 = 1
}

public enum SapDocumentType
{
    Invoice = 0,
    CreditNote = 1,
    DebitNote = 2
}

// Not sealed, matching the platform: IngestSignedReceiptApiRequest extends it so the pre-signed path
// describes the receipt in exactly the same terms the ordinary submit path does. That shared shape is
// load-bearing — the platform rebuilds the receipt from these fields with one method for both paths, and
// a signature only verifies if both sides derive the payload identically.
public class SubmitReceiptApiRequest
{
    public int DeviceId { get; set; }
    public string? InvoiceNo { get; set; }
    public ReceiptType ReceiptType { get; set; } = ReceiptType.FiscalInvoice;
    public string? Currency { get; set; } = "USD";
    public DateTime? ReceiptDate { get; set; }
    public bool TaxInclusive { get; set; } = true;
    public MoneyType? PaymentType { get; set; }
    public decimal PaymentAmount { get; set; }

    /// <summary>
    /// The receipt's payments when it was paid in more than one money type — part cash, part mobile
    /// wallet — each net of change; null when it was paid one way.
    /// </summary>
    /// <remarks>
    /// Sent alongside <see cref="PaymentType"/> and <see cref="PaymentAmount"/>, which still say the largest
    /// payment and the receipt's total, so a platform from before this field signs the receipt as it always
    /// did. Left out of the JSON when null, so every receipt paid one way — and every signed receipt a
    /// handset hands over through <see cref="IngestSignedReceiptApiRequest"/> — is sent exactly as before.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReceiptPaymentApiRequest>? Payments { get; set; }

    public List<LineApiRequest> Lines { get; set; } = [];
    public BuyerApiRequest? Buyer { get; set; }
    public CreditDebitNoteApiRequest? CreditDebitNote { get; set; }
    public string? ReceiptNotes { get; set; }
    public ReceiptPrintForm? ReceiptPrintForm { get; set; } = Fiscalisation.ReceiptPrintForm.InvoiceA4;
    public string? Username { get; set; }
    public string? UserNameSurname { get; set; }

    /// <summary>The channel the receipt was raised in; shown on the platform, never sent to FDMS. See <see cref="FiscalReceiptSource"/>.</summary>
    public string? SourceChannel { get; set; }

    /// <summary>The warehouse it was raised at; shown on the platform, never sent to FDMS.</summary>
    public string? SourceLocation { get; set; }
}

/// <summary>
/// A receipt a client signed with the device's own key, for archiving as-is.
///
/// The authority is inverted from <see cref="SubmitReceiptApiRequest"/>: there the platform assigns the
/// sequence and signs, here the client did both while it was out of coverage and the platform verifies and
/// records. Every field below is part of what was signed or of what proves it, so none may be adjusted on
/// the way — the platform re-derives the payload and refuses anything that does not hash to
/// <see cref="DeviceSignatureHash"/>.
/// </summary>
public sealed class IngestSignedReceiptApiRequest : SubmitReceiptApiRequest
{
    /// <summary>The fiscal day the handset opened locally and signed this receipt into.</summary>
    public int FiscalDayNo { get; set; }

    /// <summary>
    /// When that day was opened on the handset. The platform never opened this day itself and has no
    /// other way to learn it, and the offline file's header declares it.
    /// </summary>
    public DateTime FiscalDayOpenedAt { get; set; }

    public int ReceiptCounter { get; set; }

    public int ReceiptGlobalNo { get; set; }

    /// <summary>
    /// The hash this receipt was chained onto, or null for the first receipt of a fiscal day. Sent
    /// explicitly so a divergence is reported as a chain break rather than an unexplained signature
    /// failure.
    /// </summary>
    public string? PreviousReceiptHash { get; set; }

    /// <summary>Base64 SHA-256 of the canonical payload the handset signed.</summary>
    public string? DeviceSignatureHash { get; set; }

    /// <summary>Base64 RSA-PKCS1-SHA256 signature over that same payload.</summary>
    public string? DeviceSignatureValue { get; set; }
}

/// <summary>One money type a receipt was paid in, and how much, net of change.</summary>
public sealed class ReceiptPaymentApiRequest
{
    public MoneyType PaymentType { get; set; }
    public decimal Amount { get; set; }
}

public sealed class LineApiRequest
{
    public string? Name { get; set; }
    public string? HsCode { get; set; }
    public decimal Quantity { get; set; } = 1;

    /// <summary>
    /// Unit price. The platform rejects a credit note whose line prices are not negative, and an
    /// invoice or debit note whose line prices are not positive.
    /// </summary>
    public decimal Price { get; set; }

    public decimal? TaxPercent { get; set; }
    public int TaxId { get; set; }
    public string? TaxCode { get; set; }
}

public sealed class BuyerApiRequest
{
    public string? RegisterName { get; set; }
    public string? TradeName { get; set; }
    public string? Tin { get; set; }
    public string? VatNumber { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Province { get; set; }
    public string? City { get; set; }
    public string? Street { get; set; }
    public string? HouseNo { get; set; }
}

public sealed class CreditDebitNoteApiRequest
{
    public long? ReceiptID { get; set; }
    public int? DeviceID { get; set; }
    public int? FiscalDayNo { get; set; }
    public int? ReceiptGlobalNo { get; set; }
}

public sealed class SubmitReceiptApiResponse
{
    public bool Success { get; set; }
    public int DeviceId { get; set; }
    public int FiscalDayNo { get; set; }
    public string InvoiceNo { get; set; } = string.Empty;
    public DateTime ReceiptDate { get; set; }
    public ReceiptType ReceiptType { get; set; } = ReceiptType.FiscalInvoice;
    public decimal ReceiptTotal { get; set; }
    public long ReceiptId { get; set; }
    public DateTime ServerDate { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public int ReceiptCounter { get; set; }
    public int ReceiptGlobalNo { get; set; }

    /// <summary>
    /// Base64 device signature. This is the input to the QR verification segment — the platform does
    /// not return a ready-made QR code. See <see cref="FiscalReceiptQrComposer"/>.
    /// </summary>
    public string? DeviceSignatureValue { get; set; }

    public string? DeviceSignatureHash { get; set; }
    public string? ServerSignatureHash { get; set; }
    public string? ServerSignatureValue { get; set; }
}

public sealed class SapDocumentReference
{
    public SapDocumentType DocumentType { get; set; } = SapDocumentType.Invoice;
    public int? DocEntry { get; set; }
    public int? DocNum { get; set; }
}

public sealed class SapFiscaliseReceiptApiRequest
{
    public SapDocumentReference? SapDocument { get; set; }

    /// <summary>
    /// Overrides only. The platform reads the document's lines, buyer and totals from SAP itself, so
    /// this must not carry lines.
    /// </summary>
    public SubmitReceiptApiRequest? Receipt { get; set; }
}

/// <summary>
/// A SAP invoice's currency and total, sent with the credit standing question. The platform reads an invoice
/// REVMax filed and nobody registered from ZIMRA only when the receipt there agrees with both: SAP gave out some
/// numbers REVMax had already filed other sales under, so a number alone could answer with a stranger's receipt.
/// </summary>
/// <param name="Currency">The invoice's currency, as SAP spells it.</param>
/// <param name="Total">Its total in that currency: <c>DocTotalFc</c> on a foreign-currency invoice.</param>
public sealed record CreditStandingInvoiceTotal(string Currency, decimal Total)
{
    /// <summary>The pair, or null when either is missing: the platform refuses one without the other, and a total of zero.</summary>
    public static CreditStandingInvoiceTotal? Of(string? currency, decimal total) =>
        string.IsNullOrWhiteSpace(currency) || total <= 0m ? null : new(currency.Trim(), total);
}

/// <summary>
/// The platform's <c>GET /api/receipts/credit-standing</c>: what ZIMRA is known to hold against an invoice's
/// receipt, in the receipt's currency. Mirrors the Fiscalisation repo's <c>CreditStandingApiResponse</c>.
/// </summary>
/// <remarks>
/// <see cref="UnlistedCredit"/>, <see cref="IsRegistered"/> and <see cref="CreditStandingCreditApiModel.Unlisted"/>
/// came with the platform reading ZIMRA's own credited total. A platform without that leaves them out, and they
/// read as 0 and false.
/// </remarks>
public sealed class CreditStandingApiResponse
{
    /// <summary>Console (the platform filed it), Legacy (an invoice REVMax filed), NotFound, or Ambiguous.</summary>
    public string Origin { get; set; } = string.Empty;
    public string InvoiceNo { get; set; } = string.Empty;
    public int DeviceId { get; set; }
    public int ReceiptGlobalNo { get; set; }
    public string? Currency { get; set; }
    public decimal OriginalTotal { get; set; }

    /// <summary>The preflight's RCPT035 figure: credit notes the platform filed, and REVMax's own for a legacy original.</summary>
    public decimal TotalCredited { get; set; }

    /// <summary>
    /// The part of <see cref="TotalCredited"/> ZIMRA shows and the platform has no document for. A SAP credit memo
    /// not among <see cref="Credits"/> may be in it: count the larger of the two, never both.
    /// </summary>
    public decimal UnlistedCredit { get; set; }
    public decimal Remaining { get; set; }

    /// <summary>
    /// False for a REVMax invoice read from ZIMRA just now, which the platform's register does not hold; false too
    /// from a platform that does not send it.
    /// </summary>
    public bool IsRegistered { get; set; }
    public List<CreditStandingCreditApiModel> Credits { get; set; } = [];

    /// <summary>Why nothing was found, for NotFound and Ambiguous; for Legacy, what the figure may be missing.</summary>
    public string? Detail { get; set; }
}

public sealed class CreditStandingCreditApiModel
{
    /// <summary>The credit's number as filed with ZIMRA: a SAP DocNum, <c>3180-62075</c> from REVMax, <c>CN-797356</c>.</summary>
    public string DocumentNo { get; set; } = string.Empty;

    /// <summary>The SAP DocNum the credit was filed under, or null when its number is not one.</summary>
    public int? SapDocNum { get; set; }
    public decimal Amount { get; set; }
    public bool FiledByRevMax { get; set; }

    /// <summary>True for the one entry that is <see cref="CreditStandingApiResponse.UnlistedCredit"/>, not a document.</summary>
    public bool Unlisted { get; set; }
}

public sealed class CheckFiscalisedReceiptApiResponse
{
    public bool IsFiscalised { get; set; }
    public string Source { get; set; } = string.Empty;
    public string Guidance { get; set; } = string.Empty;
    public List<FiscalisedReceiptRecordDto> Matches { get; set; } = [];
}

public sealed class FiscalisedReceiptRecordDto
{
    public int DeviceId { get; set; }
    public int FiscalDayNo { get; set; }
    public string ReceiptType { get; set; } = string.Empty;
    public string ReceiptCurrency { get; set; } = string.Empty;
    public int ReceiptCounter { get; set; }
    public int ReceiptGlobalNo { get; set; }
    public string InvoiceNo { get; set; } = string.Empty;
    public DateTime ReceiptDate { get; set; }
    public decimal ReceiptTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal AmountExcludingTax { get; set; }
    public long ReceiptId { get; set; }
    public DateTime ServerDate { get; set; }
    public string OperationId { get; set; } = string.Empty;
    public DateTime ArchivedAt { get; set; }
    public string? DeviceSignatureHash { get; set; }
    public string? DeviceSignatureValue { get; set; }
    public string? ServerSignatureHash { get; set; }
    public string? ServerSignatureValue { get; set; }
}

/// <summary>
/// The platform's verdict on a receipt it has not been asked to fiscalise.
/// </summary>
/// <remarks>
/// A failed preflight is still HTTP 200 with <see cref="Valid"/> false. That is the point of the
/// endpoint: a 4xx would be indistinguishable from the request itself being wrong, and the whole reason
/// to ask is to find out which.
/// </remarks>
public sealed class PreflightReceiptApiResponse
{
    public int DeviceId { get; set; }

    public bool Valid { get; set; }

    /// <summary>
    /// Every rule the receipt breaks, in the platform's own wording — each names the FDMS code it
    /// prevents, so they can be read alongside local findings without translation.
    /// </summary>
    public List<string> Failures { get; set; } = [];
}

public sealed class KnownDevicesApiResponse
{
    public List<int> DeviceIds { get; set; } = [];
}

public sealed class FiscalConfigApiResponse
{
    public string OperationID { get; set; } = string.Empty;
    public string TaxPayerName { get; set; } = string.Empty;
    public string TaxPayerTIN { get; set; } = string.Empty;
    public string? VatNumber { get; set; }
    public string DeviceSerialNo { get; set; } = string.Empty;
    public string DeviceBranchName { get; set; } = string.Empty;
    public string DeviceOperatingMode { get; set; } = string.Empty;
    public int TaxPayerDayMaxHrs { get; set; }
    public int TaxpayerDayEndNotificationHrs { get; set; }
    public List<FiscalTaxDto> ApplicableTaxes { get; set; } = [];
    public DateTime CertificateValidTill { get; set; }

    /// <summary>
    /// Base URL for ZIMRA receipt verification. The first segment of every QR payload.
    /// </summary>
    public string QrUrl { get; set; } = string.Empty;
}

public sealed class FiscalTaxDto
{
    public int TaxID { get; set; }
    public decimal? TaxPercent { get; set; }
    public string TaxName { get; set; } = string.Empty;
    public DateTime TaxValidFrom { get; set; }
    public DateTime? TaxValidTill { get; set; }
}

/// <summary>
/// The platform's <c>api/fiscal-status</c> reply.
/// </summary>
/// <remarks>
/// The platform passes FDMS getStatus through: the day number is <c>lastFiscalDayNo</c>, and both it and
/// <c>lastReceiptGlobalNo</c> are null on a device that has never opened a day or signed a receipt. Typing
/// either as a plain int fails the whole read on exactly the devices that are newest.
/// </remarks>
public sealed class FiscalStatusApiResponse
{
    public int DeviceId { get; set; }

    [JsonPropertyName("lastFiscalDayNo")]
    public int? FiscalDayNo { get; set; }

    public string FiscalDayStatus { get; set; } = string.Empty;
    public DateTime? FiscalDayOpened { get; set; }
    public DateTime? LastReceiptDate { get; set; }
    public int? LastReceiptGlobalNo { get; set; }
    public int LastReceiptCounter { get; set; }
}

public sealed class ErrorApiResponse
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    /// <summary>
    /// The refusal in one plain sentence for the person at the document: what is wrong and what to do, with no
    /// codes or field names. <see cref="Detail"/> keeps the full reason. Absent from platform builds before
    /// 2026-10 and from answers the platform did not compose (a 401, a route it does not serve).
    /// </summary>
    [JsonPropertyName("userMessage")]
    public string? UserMessage { get; set; }

    [JsonPropertyName("traceId")]
    public string? TraceId { get; set; }
}
