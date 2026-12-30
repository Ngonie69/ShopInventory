namespace ShopInventory.Web.Models;

public class IncomingPaymentDto
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string? DocDate { get; set; }
    public string? DocDueDate { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
    public string? DocCurrency { get; set; }
    public decimal CashSum { get; set; }
    public decimal CheckSum { get; set; }
    public decimal TransferSum { get; set; }
    public decimal CreditSum { get; set; }
    public decimal DocTotal { get; set; }

    /// <summary>The total in <see cref="DocCurrency"/>, which the API works out for a payment not in US dollars.</summary>
    public decimal? DocTotalInDocumentCurrency { get; set; }
    public string? Remarks { get; set; }
    public string? TransferReference { get; set; }
    public string? TransferDate { get; set; }
    public string? TransferAccount { get; set; }
    public List<PaymentInvoiceDto>? PaymentInvoices { get; set; }
    public List<PaymentCheckDto>? PaymentChecks { get; set; }
    public List<PaymentCreditCardDto>? PaymentCreditCards { get; set; }
}

public class PaymentInvoiceDto
{
    public int LineNum { get; set; }
    public int DocEntry { get; set; }
    public decimal SumApplied { get; set; }
    public decimal SumAppliedFC { get; set; }
    public string? InvoiceType { get; set; }
}

public class PaymentCheckDto
{
    public int LineNum { get; set; }
    public string? DueDate { get; set; }
    public int CheckNumber { get; set; }
    public string? BankCode { get; set; }
    public string? Branch { get; set; }
    public string? AccountNum { get; set; }
    public decimal CheckSum { get; set; }
    public string? Currency { get; set; }
}

public class PaymentCreditCardDto
{
    public int LineNum { get; set; }
    public int CreditCard { get; set; }
    public string? CreditCardNumber { get; set; }
    public string? CardValidUntil { get; set; }
    public string? VoucherNum { get; set; }
    public decimal CreditSum { get; set; }
    public string? CreditCur { get; set; }
}

public class IncomingPaymentListResponse
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Count { get; set; }
    public bool HasMore { get; set; }
    public List<IncomingPaymentDto>? Payments { get; set; }
}

public class IncomingPaymentDateResponse
{
    public string? Date { get; set; }
    public string? FromDate { get; set; }
    public string? ToDate { get; set; }
    public int Count { get; set; }
    public List<IncomingPaymentDto>? Payments { get; set; }
}

/// <summary>
/// Request model for creating an incoming payment
/// </summary>
public class CreateIncomingPaymentRequest
{
    public string? CardCode { get; set; }
    public string? DocDate { get; set; }
    public string? Remarks { get; set; }
    public decimal CashSum { get; set; }
    public string? CashAccount { get; set; }
    public decimal TransferSum { get; set; }
    public string? TransferReference { get; set; }
    public string? TransferDate { get; set; }
    public string? TransferAccount { get; set; }
    public decimal CheckSum { get; set; }
    public decimal CreditSum { get; set; }
    public string? ClientRequestId { get; set; }
    public List<PaymentInvoiceRequest>? PaymentInvoices { get; set; }
    public List<PaymentCheckRequest>? PaymentChecks { get; set; }
    public List<PaymentCreditCardRequest>? PaymentCreditCards { get; set; }
}

public class PaymentInvoiceRequest
{
    public int DocEntry { get; set; }
    public decimal SumApplied { get; set; }
    public string? InvoiceType { get; set; } = "it_Invoice";
}

public class PaymentCheckRequest
{
    public string? DueDate { get; set; }
    public int CheckNumber { get; set; }
    public string? BankCode { get; set; }
    public string? Branch { get; set; }
    public string? AccountNum { get; set; }
    public decimal CheckSum { get; set; }
}

public class PaymentCreditCardRequest
{
    public int CreditCard { get; set; }
    public string? CreditCardNumber { get; set; }
    public string? CardValidUntil { get; set; }
    public string? VoucherNum { get; set; }
    public decimal CreditSum { get; set; }
}

/// <summary>
/// Response after creating an incoming payment
/// </summary>
public class IncomingPaymentCreatedResponse
{
    public string? Message { get; set; }

    /// <summary>Null when <see cref="WasQueued"/>: SAP has not given the payment a number yet.</summary>
    public IncomingPaymentDto? Payment { get; set; }

    /// <summary>SAP could not be reached, so the API kept the payment to post later.</summary>
    public bool WasQueued { get; set; }
    public string? QueueExternalReference { get; set; }
}

/// <summary>Where a queued payment has got to.</summary>
public class IncomingPaymentQueueStatus
{
    public string? Status { get; set; }
    public string? LastError { get; set; }
    public string? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
}

/// <summary>
/// A payment that was created but has no proof of payment attached. It has no <see cref="DocEntry"/> while it
/// waits in the queue under <see cref="QueueReference"/>.
/// </summary>
public sealed record PaymentAwaitingProof(int DocEntry, int DocNum, string? QueueReference, string? Customer, decimal Total)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsInSap => DocEntry > 0;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Name => IsInSap ? $"Payment #{DocNum} for {Customer} ({Total:N2})" : $"The payment for {Customer} ({Total:N2})";
}
