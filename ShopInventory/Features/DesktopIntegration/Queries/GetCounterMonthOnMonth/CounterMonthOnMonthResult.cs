namespace ShopInventory.Features.DesktopIntegration.Queries.GetCounterMonthOnMonth;

/// <summary>
/// The raw figures of a month-on-month report: everything is per month, per place and per currency, so
/// the caller can group items its own way (product groups, SAP item groups). Amounts stay in the currency
/// they were sold in, each beside the SAP rate that states it in USD.
/// </summary>
/// <param name="PreviousMonth">First day of the earlier month.</param>
/// <param name="CurrentMonth">First day of the later month.</param>
/// <param name="Places">Each shop or vending point that sold in either month.</param>
/// <param name="Tenders">Takings by month, place, currency and tender.</param>
/// <param name="Items">Sales by month, place, currency and item, net of what was credited back.</param>
/// <param name="Rates">SAP's rate on each day either month has sales in a currency other than USD; empty when none has.</param>
public sealed record CounterMonthOnMonthResult(
    DateTime PreviousMonth,
    DateTime CurrentMonth,
    IReadOnlyList<CounterPlaceRow> Places,
    IReadOnlyList<CounterTenderRow> Tenders,
    IReadOnlyList<CounterItemRow> Items,
    IReadOnlyList<CounterDayRate> Rates);

/// <summary>SAP's rate for a currency on a day it was sold in.</summary>
/// <param name="Currency">The currency, spelt as on the tender and item rows.</param>
/// <param name="Day">The day the sales are reported on.</param>
/// <param name="PerUsd">How many units one US dollar buys; null when SAP has no rate for the day or could not be read.</param>
public sealed record CounterDayRate(string Currency, DateTime Day, decimal? PerUsd);

/// <summary>A shop or vending point that sold in either month.</summary>
/// <param name="Business">shops or vending (<c>SaleBusinesses</c>).</param>
/// <param name="WarehouseCode">The warehouse the place sells from.</param>
/// <param name="ShopName">The place's name: a shop's from the Shops table, when it is a shop on file; a vending
/// point's from its depot's business partner in SAP (KEFBYC → "Cortina Bulawayo Vending").</param>
/// <param name="FirstSaleDate">The first day this place ever sold on a till, so a month before it can be flagged as partial.</param>
/// <param name="PreviousTradingDays">How many distinct days the place sold on in the earlier month.</param>
/// <param name="CurrentTradingDays">How many distinct days the place sold on in the later month.</param>
public sealed record CounterPlaceRow(
    string Business,
    string WarehouseCode,
    string? ShopName,
    DateTime? FirstSaleDate,
    int PreviousTradingDays,
    int CurrentTradingDays);

/// <summary>Takings of one tender, incl. VAT, and what was credited back of those sales.</summary>
/// <param name="Month">First day of the month.</param>
/// <param name="Business">Shops or vending (<c>SaleBusinesses</c>).</param>
/// <param name="WarehouseCode">The warehouse the sales were made from.</param>
/// <param name="Currency">The currency the takings are in; they are never mixed.</param>
/// <param name="Tender">Normalised (<c>TenderTypes.ReportingName</c>): Cash, Swipe, Ecocash, Innbucks, Not recorded, ...</param>
/// <param name="Sales">How many sales were taken in this tender.</param>
/// <param name="Gross">Takings including VAT, before credits.</param>
/// <param name="Vat">The VAT in those takings.</param>
/// <param name="CreditedSales">How many of those sales have been credited back, in whole or part.</param>
/// <param name="CreditedAmount">What those credits gave back, including VAT.</param>
/// <param name="PerUsd">
/// SAP's rate on the days of these sales, as units of <paramref name="Currency"/> to 1 USD: a month whose
/// rate changed has a row for each. Null for USD, which needs none, and for days with no rate.
/// </param>
public sealed record CounterTenderRow(
    DateTime Month,
    string Business,
    string WarehouseCode,
    string Currency,
    string Tender,
    int Sales,
    decimal Gross,
    decimal Vat,
    int CreditedSales,
    decimal CreditedAmount,
    decimal? PerUsd);

/// <summary>
/// One item's sales, before VAT, with what was credited back already taken off. <c>PerUsd</c> is as on
/// <see cref="CounterTenderRow"/>.
/// </summary>
public sealed record CounterItemRow(
    DateTime Month,
    string Business,
    string WarehouseCode,
    string Currency,
    string ItemCode,
    string? ItemName,
    decimal Quantity,
    decimal NetValue,
    decimal CreditedQuantity,
    decimal CreditedNetValue,
    decimal? PerUsd);
