using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesReports.Queries;

/// <summary>
/// Which of the two tables a van sale came out of.
///
/// There is no single table holding them all, and the difference is not cosmetic: an offline sale
/// carries its own tender and fiscal detail, while an online one carries neither because the money
/// side of it lives on the SAP invoice.
/// </summary>
public enum VanSaleSource
{
    /// <summary>Signed on the handset and uploaded as a batch, landing in <c>DesktopSales</c>.</summary>
    OfflineBatch = 0,

    /// <summary>
    /// Posted straight to SAP while the handset had signal. No <c>DesktopSale</c> is written, so the
    /// confirmed <c>StockReservation</c> is the only local record of it.
    /// </summary>
    OnlineInvoice = 1
}

/// <summary>
/// Which column of the departure sheet a tender belongs in.
///
/// Deliberately matched on the brand the handset sends rather than on a fiscal money type, because
/// ZIMRA has no notion of Ecocash or Innbucks — both are <c>MobileWallet</c> on the receipt, and
/// telling them apart is exactly what the cash split is for.
/// </summary>
public enum VanSalesTender
{
    Cash,
    Ecocash,
    Innbucks,

    /// <summary>
    /// A tender the sheet has no column for — a card swipe, chiefly. Real money, but it settles at the
    /// terminal rather than being counted into the pouch, so it is never part of what a rep declares
    /// at the end of the round.
    /// </summary>
    Other,

    /// <summary>
    /// A sale that names no tender at all. Handsets built before the payment picker send nothing, and
    /// those are reported as unallocated rather than assumed to be cash.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="Other"/> because the two are different unknowns, and the departure
    /// sheet's cash variance turns on the difference. A swipe is money the rep certainly did not
    /// count; an untendered sale is money they may well have counted as cash and written on the
    /// declaration. Only the second one can widen the gap between what was declared and what the
    /// sheet is able to account for.
    /// </remarks>
    Untendered
}

/// <summary>
/// A rep's trading day — the grain every van sales report shares.
///
/// The date is always a bare CAT day, never an instant, because that is what the business means by
/// "a day out" and what the handset states when it opens one.
/// </summary>
public readonly record struct VanSalesDayKey(Guid UserId, DateTime TradingDate);

/// <summary>
/// Identifies a shop across the whole estate.
///
/// The account is part of the key, and has to be: a route customer's code is unique only
/// <em>within</em> the van's business partner — the database says so with a unique index on
/// <c>(AssignedBusinessPartnerCode, Code)</c> and on nothing narrower. Grouping on the bare code
/// silently merges two different shops in two different territories into one row, and the merged
/// figure looks entirely plausible.
/// </summary>
public readonly record struct VanSalesOutletKey(string VanAccountCode, string OutletCode);

/// <summary>
/// One van sale, normalised across both tables it can land in, at document grain.
///
/// <c>RouteCustomerCode</c> is the shop. It is nullable and often is null on older history: the
/// account on the document is the van's own, so a sale without this cannot be attributed to a shop at
/// all and must be reported as unattributed rather than folded into one.
///
/// <c>VanAccountCode</c> is the SAP business partner the van bills as — the document's own
/// <c>CardCode</c>. Never the buyer; it is the same on every sale a given van makes. It is carried
/// because it is half of the shop's key, per <see cref="VanSalesOutletKey"/>.
///
/// <c>RouteCustomerId</c> is the shop's row id where the record still exists, which is the exact
/// identity. Null on sales whose customer record was never resolved; the code and name snapshots
/// survive either way.
///
/// <c>TotalAmount</c> is what the customer paid, VAT included, on both routes. An offline sale is
/// stored that way; an online one is stored before tax and is grossed up by <see cref="VanSaleMoney"/>
/// as it is read. See <see cref="AmountIncludesVat"/> for the one case that cannot be.
/// </summary>
public sealed record VanSaleFact(
    Guid UserId,
    DateTime TradingDate,
    VanSaleSource Source,
    string ExternalReferenceId,
    string VanAccountCode,
    int? RouteCustomerId,
    string? RouteCustomerCode,
    string? RouteCustomerName,
    string? PaymentMethod,
    decimal TotalAmount,
    string? Currency,
    string? WarehouseCode)
{
    /// <summary>Which column of the cash split this sale's takings belong in.</summary>
    public VanSalesTender Tender => VanSalesFacts.ClassifyTender(PaymentMethod);

    public VanSalesDayKey Key => new(UserId, TradingDate);

    /// <summary>The shop this sale is attributable to, or null when none was recorded.</summary>
    public VanSalesOutletKey? Outlet => RouteCustomerCode is null
        ? null
        : new VanSalesOutletKey(VanAccountCode, RouteCustomerCode);

    /// <summary>
    /// When the sale was made, on the CAT wall clock: the signed receipt's time on an offline sale, the
    /// moment the invoice was requested on an online one.
    /// </summary>
    public DateTime? SoldAtCat { get; init; }

    /// <summary>
    /// The VAT inside <c>TotalAmount</c>: the receipt's own figure where the sale has a signed receipt,
    /// otherwise worked out from the lines. Null only where <see cref="AmountIncludesVat"/> is false,
    /// and then it means not known, not zero.
    /// </summary>
    public decimal? VatAmount { get; init; }

    /// <summary>
    /// False for an online sale with neither a signed receipt nor any lines to tax, which is counted
    /// at its net figure because there is nothing to gross it up from.
    /// </summary>
    public bool AmountIncludesVat { get; init; } = true;

    /// <summary>
    /// <c>TotalAmount</c> before VAT: less the sale's own <see cref="VatAmount"/>, so a zero-rated or
    /// exempt line keeps its whole value. An online sale with nothing to gross it up from is already net.
    /// </summary>
    public decimal NetAmount => AmountIncludesVat ? TotalAmount - (VatAmount ?? 0m) : TotalAmount;

    /// <summary>The wallet or card reference the handset recorded. Only the offline path carries one.</summary>
    public string? PaymentReference { get; init; }

    /// <summary>
    /// The SAP invoice the sale was posted as: the reservation's on an online sale, the desktop sale's on
    /// an offline one. Null until it is posted. What a sale's booked cost is matched on.
    /// </summary>
    public int? SapDocEntry { get; init; }
}

/// <summary>
/// One line of one van sale, normalised across both tables.
///
/// Two quantities, because the two tables do not agree on what they store and collapsing them would
/// silently add cases to eaches:
///
/// - <see cref="Quantity"/> is what was sold, in <see cref="UoMCode"/> — the unit the rep priced in.
///   This is the one to report and the one that pairs with <see cref="UnitPrice"/>.
/// - <see cref="InventoryQuantity"/> is the same line converted to the inventory unit, which only the
///   online path records. It is null on every offline sale, so stock reconciliation must handle its
///   absence rather than treat null as zero.
///
/// Never sum <see cref="Quantity"/> across items. Mixed units of measure make that total meaningless;
/// count items, or convert through the volume factors first.
///
/// <c>UnitPrice</c> and <c>LineTotal</c> include VAT on both routes, so a line is the same kind of
/// money as the sale it belongs to. <see cref="NetLineTotal"/> is the same line before tax.
/// </summary>
public sealed record VanSaleLineFact(
    Guid UserId,
    DateTime TradingDate,
    VanSaleSource Source,
    string ExternalReferenceId,
    string VanAccountCode,
    int? RouteCustomerId,
    string? RouteCustomerCode,
    string? RouteCustomerName,
    int LineNum,
    string ItemCode,
    string? ItemDescription,
    decimal Quantity,
    decimal? InventoryQuantity,
    string? UoMCode,
    decimal UnitPrice,
    decimal LineTotal,
    decimal DiscountPercent,
    string? WarehouseCode,
    string? Currency,
    string? PaymentMethod)
{
    public VanSalesDayKey Key => new(UserId, TradingDate);

    /// <summary>
    /// The line before tax: as stored on an online sale, and with the receipt's own rate taken out of
    /// an offline one. Equal to <c>LineTotal</c> on an offline line that recorded no rate.
    /// </summary>
    public decimal NetLineTotal { get; init; }

    /// <summary>The shop this line's sale is attributable to, or null when none was recorded.</summary>
    public VanSalesOutletKey? Outlet => RouteCustomerCode is null
        ? null
        : new VanSalesOutletKey(VanAccountCode, RouteCustomerCode);
}

/// <summary>
/// What slice of van sales history to read. Dates are bare CAT trading days, inclusive at both ends.
/// </summary>
/// <param name="FromDate">First trading day to include.</param>
/// <param name="ToDate">Last trading day to include.</param>
/// <param name="UserId">One rep, or every rep when null.</param>
public sealed record VanSalesFactFilter(DateTime FromDate, DateTime ToDate, Guid? UserId = null)
{
    public DateTime From => FromDate.Date;

    public DateTime To => ToDate.Date;

    /// <summary>
    /// When set, the sales filed under these references whenever they were made, in place of the
    /// period. How a report follows an order to the sale it became: an order taken on the last day
    /// of a period is often invoiced on the first day of the next.
    /// </summary>
    public IReadOnlyCollection<string>? References { get; init; }

    /// <summary>The sales filed under <paramref name="references"/>, whatever day they were made.</summary>
    public static VanSalesFactFilter ForReferences(IReadOnlyCollection<string> references) =>
        new(DateTime.MinValue, DateTime.MaxValue) { References = references };
}

/// <summary>
/// The primitives every van sales report shares: the clock conversion, the rep attribution and the
/// tender classification.
///
/// These live in one place because each of them has a wrong answer that produces no error. A day
/// window applied to the wrong clock files every evening sale a day early; an unparsed
/// <c>CreatedBy</c> silently drops a rep's whole day; and a tender that falls through to cash makes a
/// declaration variance disappear. Solving any of them twice invites the two answers to disagree.
/// </summary>
public static class VanSalesFacts
{
    /// <summary>
    /// The widest period any van sales report will answer for.
    ///
    /// Not a performance guard — these reads are all local. It stops a mistyped year turning one page
    /// load into a decade of history.
    /// </summary>
    public const int MaximumDays = 400;

    /// <summary>
    /// The half-open UTC interval a CAT day range covers, for the tables that store instants.
    ///
    /// Half-open on purpose: CAT is UTC+2, so the last moment of a trading day is 21:59:59.999… UTC,
    /// and an inclusive upper bound would need a sentinel precision that the two databases do not
    /// agree on. Compare with <c>&gt;= FromUtc</c> and <c>&lt; ToUtcExclusive</c>.
    /// </summary>
    public static (DateTime FromUtc, DateTime ToUtcExclusive) ToUtcWindow(DateTime fromCat, DateTime toCat) =>
        (AuditService.FromCAT(fromCat.Date), AuditService.FromCAT(toCat.Date.AddDays(1)));

    /// <summary>
    /// The CAT trading day a UTC instant falls in.
    ///
    /// A sale made at 22:30 CAT is 20:30 UTC on the same date, but one made at 00:30 CAT is 22:30 UTC
    /// on the date before — which is why this exists rather than reading <c>.Date</c> off the instant.
    /// </summary>
    public static DateTime TradingDayOf(DateTime utcInstant) => AuditService.ToCAT(utcInstant).Date;

    /// <summary>
    /// Resolves the rep who made a sale.
    ///
    /// <c>CreatedBy</c> holds the user's id as a string on both sale tables. Anything else is a sale
    /// from another system that slipped past the source filter; it is skipped rather than guessed at,
    /// because a sale credited to the wrong rep is worse than one credited to none.
    /// </summary>
    public static bool TryResolveRep(string? createdBy, out Guid userId)
    {
        if (string.IsNullOrWhiteSpace(createdBy))
        {
            userId = Guid.Empty;
            return false;
        }

        return Guid.TryParse(createdBy, out userId);
    }

    /// <summary>
    /// Which column of the cash split a tender belongs in. See <see cref="VanSalesTender"/> for why
    /// this matches on brand names rather than on a fiscal money type.
    /// </summary>
    public static VanSalesTender ClassifyTender(string? paymentMethod)
    {
        if (string.IsNullOrWhiteSpace(paymentMethod))
        {
            return VanSalesTender.Untendered;
        }

        var normalised = paymentMethod.Trim();

        if (normalised.Equals("Cash", StringComparison.OrdinalIgnoreCase))
        {
            return VanSalesTender.Cash;
        }

        if (normalised.Contains("ecocash", StringComparison.OrdinalIgnoreCase))
        {
            return VanSalesTender.Ecocash;
        }

        // "inbucks" as well as "innbucks": both spellings are in the field on handsets that are still
        // uploading, and the one-n build is not going to be recalled.
        return normalised.Contains("innbucks", StringComparison.OrdinalIgnoreCase)
               || normalised.Contains("inbucks", StringComparison.OrdinalIgnoreCase)
            ? VanSalesTender.Innbucks
            : VanSalesTender.Other;
    }
}
