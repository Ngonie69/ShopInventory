namespace ShopInventory.Features.DailySalesWhatsApp.Queries.GetDailySalesWhatsAppReport;

/// <summary>One day's van and shop sales, as the WhatsApp message states them, and the message itself.</summary>
/// <remarks><list type="table">
/// <item><term>VanLines</term><description>Van takings in US dollars, VAT included, per row of the van table — the daily truck report's figures.</description></item>
/// <item><term>VanTotal</term><description>Every line added up, including "Other routes" and "No route", so it is the whole fleet's dollars.</description></item>
/// <item><term>VanTenders</term><description><c>VanTotal</c> by how it was paid: Cash, EcoCash, InnBucks and Card / transfer always, then "Not recorded" when a sale names no tender.</description></item>
/// <item><term>VanOtherCurrencies</term><description>Van takings in any other currency, in none of the dollar figures.</description></item>
/// <item><term>Shop</term><description>The chosen shop's table; null when no shop is chosen.</description></item>
/// <item><term>Counters</term><description>Every shop and vending, each split by how it was paid.</description></item>
/// <item><term>Message</term><description>The WhatsApp text, exactly as it is sent.</description></item>
/// </list></remarks>
public sealed record DailySalesWhatsAppReport(
    DateTime TradingDate,
    List<DailySalesWhatsAppVanLine> VanLines,
    decimal VanTotal,
    List<DailySalesWhatsAppTenderAmount> VanTenders,
    List<DailySalesWhatsAppCurrencyAmount> VanOtherCurrencies,
    DailySalesWhatsAppShop? Shop,
    DailySalesWhatsAppCounters Counters,
    string Message,
    DateTime GeneratedAtUtc);

/// <param name="Label">The row's label, with the day's area when the row asks for it.</param>
/// <param name="Sales">US dollars, VAT included.</param>
/// <param name="Routes">The route codes the line adds up; empty for "No route".</param>
/// <param name="Tenders"><c>Sales</c> by how it was paid, in the order <c>VanTenders</c> lists them; they add up to it.</param>
public sealed record DailySalesWhatsAppVanLine(
    string Label, decimal Sales, List<string> Routes, List<DailySalesWhatsAppTenderAmount> Tenders);

/// <summary>The shop's till sales for the day.</summary>
/// <remarks><list type="table">
/// <item><term>Lines</term><description>Units sold per product row, before any credit note — what the till rang up, in any currency.</description></item>
/// <item><term>Total</term><description>Every dollar sale at the shop that day, VAT included — every item, not only the rows listed.</description></item>
/// <item><term>SalesCount</term><description>The dollar sales <c>Total</c> adds up; a sale in another currency is in none of them.</description></item>
/// <item><term>OtherCurrencies</term><description>The shop's takings in any other currency, in none of the dollar figures.</description></item>
/// </list></remarks>
public sealed record DailySalesWhatsAppShop(
    string WarehouseCode,
    string Heading,
    List<DailySalesWhatsAppProductLine> Lines,
    decimal Total,
    int SalesCount,
    List<DailySalesWhatsAppCurrencyAmount> OtherCurrencies);

public sealed record DailySalesWhatsAppProductLine(string Label, decimal Quantity, List<string> ItemCodes);

public sealed record DailySalesWhatsAppCurrencyAmount(string Currency, decimal Amount);

/// <summary>The day's counter takings — every shop, then vending by business partner, then the two together.</summary>
/// <param name="Shops">One per shop: every active shop, and any other warehouse a shop sale was rung up at.</param>
/// <param name="VendingPartners">One per vending business partner — the depot's SAP account a sale is billed to: every depot with an active vending cashier, and any other account a vending sale was billed to.</param>
/// <param name="Vending">Every vending sale, wherever it was made: the partners added up.</param>
/// <param name="Total">The shops and vending added up.</param>
public sealed record DailySalesWhatsAppCounters(
    List<DailySalesWhatsAppCounter> Shops,
    List<DailySalesWhatsAppCounter> VendingPartners,
    DailySalesWhatsAppCounter Vending,
    DailySalesWhatsAppCounter Total);

/// <summary>One block of the counter section: a shop, a vending business partner, all vending, or the total.</summary>
/// <remarks><list type="table">
/// <item><term>Total</term><description>Every dollar sale, VAT included, before any credit note — what the tills rang up.</description></item>
/// <item><term>Tenders</term><description>That total by how it was paid: Cash, EcoCash, InnBucks and Swipe always, in that order, then any other tender with money on it, such as "Not recorded".</description></item>
/// <item><term>SalesCount</term><description>The dollar sales <c>Total</c> adds up; a sale in another currency is counted in <c>OtherCurrencyTenders</c> instead.</description></item>
/// <item><term>OtherCurrencies</term><description>Takings in any other currency, in none of the dollar figures.</description></item>
/// <item><term>OtherCurrencyTenders</term><description>Each of <c>OtherCurrencies</c> by how it was paid, in the same order, with its own sale count.</description></item>
/// <item><term>BusinessPartnerCode</term><description>A vending partner block's SAP account; null on every other block.</description></item>
/// </list></remarks>
public sealed record DailySalesWhatsAppCounter(
    string Label,
    List<string> WarehouseCodes,
    decimal Total,
    int SalesCount,
    List<DailySalesWhatsAppTenderAmount> Tenders,
    List<DailySalesWhatsAppCurrencyAmount> OtherCurrencies,
    List<DailySalesWhatsAppCurrencyTenders> OtherCurrencyTenders,
    string? BusinessPartnerCode = null);

/// <summary>A block's takings in one currency other than dollars, by tender, as the dollars are split.</summary>
/// <param name="Currency">The currency, as <see cref="DailySalesWhatsAppCurrencyAmount.Currency"/> names it: "ZIG" for ZiG however the till spelt it.</param>
/// <param name="SalesCount">The sales in this currency.</param>
/// <param name="Tenders">Cash, EcoCash, InnBucks and Swipe always, then any other tender with money on it, in this currency; they add up to its amount.</param>
public sealed record DailySalesWhatsAppCurrencyTenders(
    string Currency, int SalesCount, List<DailySalesWhatsAppTenderAmount> Tenders);

/// <param name="Tender">As the message prints it: "Cash", "EcoCash", "InnBucks", "Swipe", or another recorded tender.</param>
/// <param name="Amount">VAT included: US dollars, except in <see cref="DailySalesWhatsAppCurrencyTenders"/>, where it is that currency.</param>
public sealed record DailySalesWhatsAppTenderAmount(string Tender, decimal Amount);
