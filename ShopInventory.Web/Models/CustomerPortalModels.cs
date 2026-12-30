using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Models;

#region Customer Authentication Models

/// <summary>
/// Customer login request with validation
/// </summary>
public class CustomerLoginRequest
{
    /// <summary>
    /// Customer card code (SAP Business Partner code)
    /// </summary>
    [Required(ErrorMessage = "Customer code is required")]
    [StringLength(50, MinimumLength = 1, ErrorMessage = "Customer code must be between 1 and 50 characters")]
    [RegularExpression(@"^[a-zA-Z0-9\-_]+$", ErrorMessage = "Customer code contains invalid characters")]
    public string CardCode { get; set; } = string.Empty;

    /// <summary>
    /// Customer password
    /// </summary>
    [Required(ErrorMessage = "Password is required")]
    [StringLength(100, MinimumLength = 8, ErrorMessage = "Password must be at least 8 characters")]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Optional email for verification (2FA)
    /// </summary>
    [EmailAddress(ErrorMessage = "Invalid email format")]
    public string? Email { get; set; }
}

/// <summary>
/// Customer login response
/// </summary>
public class CustomerLoginResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public CustomerInfo? Customer { get; set; }
    public bool RequiresTwoFactor { get; set; }
    public string? TwoFactorToken { get; set; }
}

/// <summary>
/// Customer information
/// </summary>
public class CustomerInfo
{
    public string CardCode { get; set; } = string.Empty;
    public string CardName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public decimal Balance { get; set; }
    public string? Currency { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// Account structure: "Single" = one account for all transactions,
    /// "Multi" = separate main (invoicing/payments) and sub (sales orders) accounts
    /// </summary>
    public string AccountStructure { get; set; } = "Single";

    /// <summary>
    /// All linked accounts for multi-account customers
    /// </summary>
    public List<LinkedAccountInfo> LinkedAccounts { get; set; } = new();

    /// <summary>
    /// Payment terms name from SAP (e.g., "7DAYS", "30 DAYS")
    /// </summary>
    public string? PaymentTermsName { get; set; }

    /// <summary>
    /// Total payment terms days (months*30 + days) for aging calculation, or null when unknown.
    /// </summary>
    /// <remarks>
    /// Nullable so that an API still emitting the old <c>null</c> for this field cannot fail the
    /// whole statement read. <c>System.Text.Json</c> throws rather than defaulting when it meets a
    /// <c>null</c> for a non-nullable value type, and because the statement page reports that
    /// failure as "no statement", one absent payment-terms group took the entire page down.
    /// </remarks>
    public int? PaymentTermsDays { get; set; }
}

/// <summary>
/// Customer password change request
/// </summary>
public class CustomerPasswordChangeRequest
{
    [Required(ErrorMessage = "Current password is required")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "New password is required")]
    [StringLength(100, MinimumLength = 8, ErrorMessage = "Password must be at least 8 characters")]
    [RegularExpression(@"^(?=.*[a-z])(?=.*[A-Z])(?=.*\d)(?=.*[@$!%*?&])[A-Za-z\d@$!%*?&]{8,}$",
        ErrorMessage = "Password must contain at least one uppercase letter, one lowercase letter, one number, and one special character")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Confirm password is required")]
    [Compare("NewPassword", ErrorMessage = "Passwords do not match")]
    public string ConfirmPassword { get; set; } = string.Empty;
}

/// <summary>
/// Customer password reset request
/// </summary>
public class CustomerPasswordResetRequest
{
    [Required(ErrorMessage = "Customer code is required")]
    public string CardCode { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email is required")]
    [EmailAddress(ErrorMessage = "Invalid email format")]
    public string Email { get; set; } = string.Empty;
}

/// <summary>
/// Two-factor authentication verification request
/// </summary>
public class CustomerTwoFactorRequest
{
    [Required(ErrorMessage = "Verification code is required")]
    [StringLength(6, MinimumLength = 6, ErrorMessage = "Verification code must be 6 digits")]
    [RegularExpression(@"^\d{6}$", ErrorMessage = "Verification code must be 6 digits")]
    public string Code { get; set; } = string.Empty;

    [Required]
    public string TwoFactorToken { get; set; } = string.Empty;
}

#endregion

#region Customer Statement Models

/// <summary>
/// Customer statement request
/// </summary>
public class CustomerStatementRequest
{
    [Required]
    public DateTime FromDate { get; set; } = IAuditService.ToCAT(DateTime.UtcNow).AddMonths(-3);

    [Required]
    public DateTime ToDate { get; set; } = IAuditService.ToCAT(DateTime.UtcNow);

    public string? Currency { get; set; }
    public bool IncludeClosedInvoices { get; set; } = true;
    public List<string> CardCodes { get; set; } = new();
}

/// <summary>
/// Customer statement response
/// </summary>
public class CustomerStatementResponse
{
    public CustomerInfo Customer { get; set; } = new();
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime GeneratedAt { get; set; } = IAuditService.ToCAT(DateTime.UtcNow);

    public decimal OpeningBalance { get; set; }
    public decimal TotalDebits { get; set; }
    public decimal TotalCredits { get; set; }
    public decimal TotalInvoices { get; set; }
    public decimal TotalPayments { get; set; }
    public decimal TotalCreditNotes { get; set; }
    public decimal ClosingBalance { get; set; }

    public List<StatementLine> Lines { get; set; } = new();

    // Aging summary
    public AgingSummary Aging { get; set; } = new();

    /// <summary>
    /// Mirrors the API's <c>CustomerStatementResponseDto.AgingAvailable</c>. False means SAP could not
    /// answer the aging read, and <see cref="Aging"/> is empty buckets, not the customer's aging.
    /// </summary>
    /// <remarks>
    /// True by default, as on the API, so an API that predates the field — the other slot during a
    /// blue/green deploy — still renders aging as before.
    /// </remarks>
    public bool AgingAvailable { get; set; } = true;
}

/// <summary>
/// Statement line item
/// </summary>
public class StatementLine
{
    public DateTime Date { get; set; }
    public int TransactionNumber { get; set; }
    public string OriginCode { get; set; } = string.Empty;
    public string? OriginNumber { get; set; }
    public string DocumentType { get; set; } = string.Empty;
    public string DocumentNumber { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public string? OffsetAccount { get; set; }
    public string? Description { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal BalanceDue { get; set; }
    public decimal Balance { get; set; }
    public string? Currency { get; set; }
    public string? Status { get; set; }
    public string? CreatedBy { get; set; }
    public int? DaysOverdue { get; set; }
}

/// <summary>
/// Aging summary for statement
/// </summary>
public class AgingSummary
{
    public decimal Current { get; set; }
    public decimal Days1To30 { get; set; }
    public decimal Days31To60 { get; set; }
    public decimal Days61To90 { get; set; }
    public decimal Over90Days { get; set; }
    public decimal Total { get; set; }

    // Dynamic labels based on customer payment terms
    public string Bucket1Label { get; set; } = "1-30 Days";
    public string Bucket2Label { get; set; } = "31-60 Days";
    public string Bucket3Label { get; set; } = "61-90 Days";
    public string Bucket4Label { get; set; } = "Over 90 Days";

    /// <summary>
    /// How many invoices sit in each bucket, in the same order as the amounts above.
    /// </summary>
    /// <remarks>
    /// Only the dashboard fills these: it derives its own aging from invoices it already
    /// holds (see CustomerStatementService.CalculateAgingFromInvoices), so it can count as
    /// it sums. The statement page reads aging from the API, whose DTO has no counts, and
    /// leaves them at zero — which is why the dashboard renders a count line only when the
    /// count is above zero, and nothing else reads them at all.
    /// </remarks>
    public int CurrentCount { get; set; }
    public int Bucket1Count { get; set; }
    public int Bucket2Count { get; set; }
    public int Bucket3Count { get; set; }
    public int Bucket4Count { get; set; }
}

/// <summary>
/// Customer invoice summary
/// </summary>
public class CustomerInvoiceSummary
{
    [JsonPropertyName("docEntry")]
    public int DocEntry { get; set; }

    [JsonPropertyName("docNum")]
    public int DocNum { get; set; }

    /// <summary>
    /// The CardCode of the account this invoice belongs to (useful for multi-account customers)
    /// </summary>
    [JsonPropertyName("cardCode")]
    public string? CardCode { get; set; }

    /// <summary>
    /// The CardName of the account this invoice belongs to
    /// </summary>
    [JsonPropertyName("cardName")]
    public string? CardName { get; set; }

    [JsonPropertyName("docDate")]
    public DateTime DocDate { get; set; }

    [JsonPropertyName("dueDate")]
    public DateTime? DueDate { get; set; }

    [JsonPropertyName("docTotal")]
    public decimal DocTotal { get; set; }

    [JsonPropertyName("paidToDate")]
    public decimal PaidToDate { get; set; }

    [JsonPropertyName("balance")]
    public decimal Balance { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    /// <summary>
    /// The currency <see cref="DocTotal"/>, <see cref="PaidToDate"/> and <see cref="Balance"/> are in. Not
    /// always <see cref="Currency"/>: null means US dollars, which is what SAP states a ZiG invoice in when it
    /// sends no ZiG figure. See <see cref="InvoiceDto.AmountsCurrency"/>.
    /// </summary>
    [JsonPropertyName("amountsCurrency")]
    public string? AmountsCurrency { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("daysOverdue")]
    public int DaysOverdue { get; set; }
}

/// <summary>
/// Customer payment summary
/// </summary>
public class CustomerPaymentSummary
{
    [JsonPropertyName("docEntry")]
    public int DocEntry { get; set; }

    [JsonPropertyName("docNum")]
    public int DocNum { get; set; }

    [JsonPropertyName("docDate")]
    public DateTime DocDate { get; set; }

    [JsonPropertyName("docTotal")]
    public decimal DocTotal { get; set; }

    [JsonPropertyName("paymentMethod")]
    public string PaymentMethod { get; set; } = string.Empty;

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("cardCode")]
    public string? CardCode { get; set; }
}

#endregion

#region Security Models

/// <summary>
/// Customer security audit log
/// </summary>
public class CustomerSecurityAuditLog
{
    public int Id { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? Details { get; set; }
    public bool Success { get; set; }
    public string? FailureReason { get; set; }
}

/// <summary>
/// Customer session info
/// </summary>
public class CustomerSession
{
    public string SessionId { get; set; } = string.Empty;
    public string CardCode { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastActivityAt { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// Rate limit tracking
/// </summary>
public class CustomerRateLimitInfo
{
    public string Identifier { get; set; } = string.Empty; // IP or CardCode
    public int AttemptCount { get; set; }
    public DateTime WindowStart { get; set; }
    public DateTime? LockedUntil { get; set; }
    public bool IsLocked => LockedUntil.HasValue && LockedUntil > DateTime.UtcNow;
}

#endregion

#region Customer Portal Dashboard Models

/// <summary>
/// Customer portal dashboard summary - supports both single and multi-account structures
/// </summary>
public class CustomerDashboardSummary
{
    public CustomerInfo Customer { get; set; } = new();

    /// <summary>In US dollars, ZiG accounts included: SAP keeps every account's balance in dollars.</summary>
    public decimal AccountBalance { get; set; }
    public int OpenInvoicesCount { get; set; }

    /// <summary>What the open invoices come to, a total for each currency. See <see cref="Common.PortalMoney"/>.</summary>
    public List<(string Currency, decimal Total)> TotalOutstanding { get; set; } = [];
    public List<(string Currency, decimal Total)> OverdueAmount { get; set; } = [];
    public int OverdueInvoicesCount { get; set; }
    public DateTime? LastPaymentDate { get; set; }
    public decimal LastPaymentAmount { get; set; }
    public string? LastPaymentCurrency { get; set; }

    /// <summary>
    /// Everything received across the dashboard's window, not just the payments listed
    /// in <see cref="RecentPayments"/> — that list is capped at five.
    /// </summary>
    public List<(string Currency, decimal Total)> PaymentsReceived { get; set; } = [];

    /// <summary>
    /// Days past terms on the oldest open invoice, or 0 when nothing is overdue.
    /// </summary>
    public int OldestOverdueDays { get; set; }

    public List<CustomerInvoiceSummary> RecentInvoices { get; set; } = new();

    /// <summary>
    /// Every invoice behind <see cref="OpenInvoicesCount"/>, in the order
    /// <see cref="RecentInvoices"/> takes its five from. The phone dashboard lists the
    /// overdue ones, and those need not be among the first five.
    /// </summary>
    public List<CustomerInvoiceSummary> OpenInvoices { get; set; } = new();

    public List<CustomerPaymentSummary> RecentPayments { get; set; } = new();

    /// <summary>What is outstanding by age, for each currency in <see cref="TotalOutstanding"/>.</summary>
    public List<CurrencyAging> Aging { get; set; } = new();

    /// <summary>
    /// Per-account breakdown for multi-account customers.
    /// Shows balances and data for each main/sub account separately.
    /// </summary>
    public List<AccountSummary> AccountBreakdown { get; set; } = new();

    /// <summary>
    /// Summary of items purchased, grouped by item code.
    /// Invoiced quantities are reduced by credit note quantities to show net amounts.
    /// </summary>
    public List<ItemCodeSummary> ItemCodeSummary { get; set; } = new();

    /// <summary>The month <see cref="Billed"/> covers, "Dec 2026".</summary>
    public string BilledMonth { get; set; } = string.Empty;

    /// <summary>The month's invoices that are still open, a total for each currency.</summary>
    public List<(string Currency, decimal Total)> Billed { get; set; } = [];
}

/// <summary>What is owed in one currency, by age.</summary>
public sealed record CurrencyAging(string Currency, AgingSummary Owed)
{
    public static CurrencyAging Nothing { get; } = new("USD", new AgingSummary());
}

/// <summary>
/// Summary of a specific item code across all invoices and credit notes for a customer.
/// Shows invoiced quantities/amounts minus credited quantities/amounts.
/// </summary>
public class ItemCodeSummary
{
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public string ItemGroup { get; set; } = "Other";
    public decimal InvoicedQuantity { get; set; }
    public decimal InvoicedAmount { get; set; }
    public decimal CreditedQuantity { get; set; }
    public decimal CreditedAmount { get; set; }
    public decimal NetQuantity => InvoicedQuantity - CreditedQuantity;
    public decimal NetAmount => InvoicedAmount - CreditedAmount;
    public int InvoiceCount { get; set; }
    public int CreditNoteCount { get; set; }
}

/// <summary>
/// Summary for an individual linked account within a multi-account customer
/// </summary>
public class AccountSummary
{
    public string CardCode { get; set; } = string.Empty;
    public string CardName { get; set; } = string.Empty;
    public string AccountType { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public string? Description { get; set; }

    /// <summary>In US dollars, whatever <see cref="Currency"/> says: SAP keeps it that way.</summary>
    public decimal Balance { get; set; }
    public int OpenInvoicesCount { get; set; }
    public List<(string Currency, decimal Total)> TotalOutstanding { get; set; } = [];
    public int OpenSalesOrdersCount { get; set; }
    public List<string> AllowedTransactions { get; set; } = new();
}

#endregion

#region Linked Account Models

/// <summary>
/// Information about a linked account for display in the portal
/// </summary>
public class LinkedAccountInfo
{
    public int Id { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string CardName { get; set; } = string.Empty;

    /// <summary>
    /// "Main" = invoicing and incoming payments, "Sub" = sales orders only
    /// </summary>
    public string AccountType { get; set; } = "Main";

    /// <summary>
    /// Currency for this account (e.g. "ZiG", "USD")
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// For sub accounts, which main account they derive from
    /// </summary>
    public string? ParentCardCode { get; set; }

    /// <summary>
    /// User-friendly description
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// What transactions can be done on this account
    /// </summary>
    public List<string> AllowedTransactions { get; set; } = new();

    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// Request to create/update a linked account (admin use)
/// </summary>
public class LinkedAccountRequest
{
    [Required]
    [StringLength(50)]
    public string CardCode { get; set; } = string.Empty;

    [Required]
    [StringLength(200)]
    public string CardName { get; set; } = string.Empty;

    [Required]
    [RegularExpression("^(Main|Sub)$", ErrorMessage = "AccountType must be 'Main' or 'Sub'")]
    public string AccountType { get; set; } = "Main";

    [StringLength(10)]
    public string? Currency { get; set; }

    /// <summary>
    /// Required for Sub accounts - the parent main account CardCode
    /// </summary>
    [StringLength(50)]
    public string? ParentCardCode { get; set; }

    [StringLength(200)]
    public string? Description { get; set; }

    public bool IsDefault { get; set; } = false;
}

/// <summary>
/// Request to set up a multi-account structure for a customer
/// </summary>
public class SetupMultiAccountRequest
{
    [Required]
    public string PortalCardCode { get; set; } = string.Empty;

    [Required]
    [MinLength(1, ErrorMessage = "At least one account must be provided")]
    public List<LinkedAccountRequest> Accounts { get; set; } = new();
}

/// <summary>
/// Response for linked account operations
/// </summary>
public class LinkedAccountResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string AccountStructure { get; set; } = "Single";
    public List<LinkedAccountInfo> LinkedAccounts { get; set; } = new();
}

#endregion
#region Monthly Spend

/// <summary>
/// Monthly spend data point for chart display
/// </summary>
public class MonthlySpend
{
    public string Month { get; set; } = string.Empty;
    public decimal Invoiced { get; set; }
    public decimal Credited { get; set; }
    public decimal Net => Invoiced - Credited;
}

#endregion

#region Self-Service Registration

public class CustomerRegistrationFormModel
{
    [Required(ErrorMessage = "Customer code is required")]
    [StringLength(50, MinimumLength = 1)]
    public string CardCode { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email is required")]
    [EmailAddress(ErrorMessage = "Enter a valid email address")]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required")]
    [StringLength(100, MinimumLength = 8, ErrorMessage = "Password must be at least 8 characters")]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please confirm your password")]
    [Compare(nameof(Password), ErrorMessage = "Passwords do not match")]
    public string ConfirmPassword { get; set; } = string.Empty;
}

#endregion