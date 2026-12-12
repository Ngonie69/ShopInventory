namespace ShopInventory.Web.Models;

/// <summary>
/// The daily truck report from <c>GET api/van-sales/truck-report</c>: a row per route per day, and
/// each route's period against its target.
/// </summary>
/// <remarks>
/// Mirrors the API's <c>VanDailyTruckReportResult</c> by hand, nullability included. The rates and
/// flags arrive in the JSON too, but a property with no setter cannot be read back into, so they are
/// derived again here from the same figures and are kept identical to the API's definitions on purpose.
/// </remarks>
public class VanDailyTruckReportResponse
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime GeneratedAtUtc { get; set; }

    /// <summary>Monday-to-Friday days in the period: what a period's target is built on.</summary>
    public int WorkingDays { get; set; }

    /// <summary>Those of them that are not in the future.</summary>
    public int WorkingDaysElapsed { get; set; }

    public List<VanDailyTruckSummary> Trucks { get; set; } = [];
    public List<VanDailyTruckDay> Days { get; set; } = [];
    public VanDailyTruckSummary Total { get; set; } = new();
    public VanDailyTruckExceptions Exceptions { get; set; } = new();

    /// <summary>Van takings by a login assigned to no route. In no row, and stated so the rows are not read as the whole.</summary>
    public decimal SalesOutsideRoutes { get; set; }

    /// <summary>Whether SAP's booked gross profit could be read; null from an older API.</summary>
    public ShopInventory.Web.Features.Reports.Queries.GetManagementSalesReport.ManagementMarginStatus? Margin { get; set; }

    /// <summary>
    /// Every amount is before VAT: asked for with <c>beforeVat=true</c>, as the management report is. False,
    /// and from an API that does not know the option, the money is with VAT.
    /// </summary>
    public bool AmountsBeforeVat { get; set; }

    /// <summary>The standard rate targets and account sales were taken back at when <see cref="AmountsBeforeVat"/>.</summary>
    public decimal? TargetVatRate { get; set; }

    /// <summary>
    /// Each customer the days' <see cref="VanDailyTruckDay.NewCustomers"/> count, on the same truck and day,
    /// by day, truck and time. Empty from an older API.
    /// </summary>
    public List<VanDailyTruckNewCustomer> NewCustomers { get; set; } = [];
}

/// <summary>A customer a rep on a truck added, on the truck and day it is counted on.</summary>
public class VanDailyTruckNewCustomer
{
    public int RouteId { get; set; }
    public string RouteCode { get; set; } = string.Empty;
    public string RouteName { get; set; } = string.Empty;

    /// <summary>The CAT day it was added on.</summary>
    public DateTime TradingDate { get; set; }

    public string Code { get; set; } = string.Empty;

    /// <summary>The customer's name, and a person's surname after it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The rep's full name, else their login; null when the login is gone.</summary>
    public string? AddedBy { get; set; }

    /// <summary>When it was added, CAT.</summary>
    public DateTime AddedAt { get; set; }
}

/// <summary>
/// One truck on one day. Money is US dollars with VAT, or before VAT where the report says
/// <see cref="VanDailyTruckReportResponse.AmountsBeforeVat"/>. A null is "not recorded", never zero.
/// </summary>
public class VanDailyTruckDay
{
    public int RouteId { get; set; }
    public string RouteCode { get; set; } = string.Empty;
    public string RouteName { get; set; } = string.Empty;
    public string? Territory { get; set; }
    public DateTime TradingDate { get; set; }
    public bool IsWorkingDay { get; set; }

    /// <summary>The day is over. Today is not, and is not judged against its target or for not reporting.</summary>
    public bool IsComplete { get; set; }

    public bool HasDayRecord { get; set; }
    public bool HasActivity { get; set; }

    /// <summary>Where the truck worked: the office's entry, else the day's own, else the plan.</summary>
    public string? AreaName { get; set; }

    /// <summary><c>Office</c>, <c>Day</c> or <c>Plan</c>; null with no area.</summary>
    public string? AreaSource { get; set; }

    public DateTime? TimeOut { get; set; }
    public DateTime? TimeIn { get; set; }

    /// <summary>Closed on a later date than it was traded, so <see cref="TimeIn"/> is when End Day was tapped.</summary>
    public bool ReturnedLate { get; set; }

    /// <summary>How many shops the day's calls are measured against. Null with no plan. See <see cref="PlanBasis"/>.</summary>
    public int? PlannedCustomers { get; set; }

    /// <summary>Check-ins that count towards the plan: those at shops on the round, or every one against the whole list.</summary>
    public int PlannedCallsMade { get; set; }

    /// <summary>
    /// <c>Round</c>: the shops the truck is scheduled for on the weekday or has called on before in the
    /// same area. <c>List</c>: no round could be named, so the plan is the whole customer list at Start
    /// Day and the rate reads low. Null with no plan.
    /// </summary>
    public string? PlanBasis { get; set; }

    public bool PlanIsWholeList => string.Equals(PlanBasis, "List", StringComparison.Ordinal);

    /// <summary>Distinct shops either rep checked into, on the round or not.</summary>
    public int CustomersVisited { get; set; }
    public int ProductiveCalls { get; set; }
    public int CallsMade { get; set; }
    public int NewCustomers { get; set; }

    /// <summary>
    /// Of <see cref="NewCustomers"/>, those the truck also checked into that day, so also in
    /// <see cref="CustomersVisited"/>. 0 from an older API.
    /// </summary>
    public int NewCustomersVisited { get; set; }

    /// <summary><see cref="CustomersVisited"/> less the new customers among them: the existing customers visited.</summary>
    public int ExistingCustomersVisited => Math.Max(0, CustomersVisited - NewCustomersVisited);

    public int SalesCount { get; set; }
    public decimal Sales { get; set; }
    public decimal Cash { get; set; }
    public decimal Ecocash { get; set; }
    public decimal Innbucks { get; set; }
    public decimal OtherTender { get; set; }
    public decimal Untendered { get; set; }
    /// <summary>Takings in any currency but US dollars. In none of the dollar figures.</summary>
    public decimal? OtherCurrencySales { get; set; }

    /// <summary>The currencies <see cref="OtherCurrencySales"/> is in, joined with "/".</summary>
    public string? OtherCurrencyCodes { get; set; }

    /// <summary>Sales on account, invoiced in SAP outside the van app and entered by the office. Not part of <see cref="Sales"/>.</summary>
    public decimal? AccountSales { get; set; }

    public decimal? DeclaredTotal { get; set; }
    public int? StartingMileage { get; set; }
    public int? ClosingMileage { get; set; }
    public int? Kilometres { get; set; }
    public decimal? FuelLitres { get; set; }

    /// <summary>The route's target for the day; null off a working day and on a route with none.</summary>
    public decimal? DailySalesTarget { get; set; }

    public string? Notes { get; set; }

    public double? CallComplianceRate =>
        PlannedCustomers is > 0 ? (double)PlannedCallsMade / PlannedCustomers.Value : null;

    public double? ProductiveCallRate =>
        CustomersVisited > 0 && CallsMade > 0 ? (double)ProductiveCalls / CallsMade : null;

    public decimal? AverageOrderValue =>
        ProductiveCalls > 0 ? decimal.Round(Sales / ProductiveCalls, 2) : null;

    public bool BelowTarget => IsComplete && DailySalesTarget is { } target && Sales < target;

    public bool NotReported => IsComplete && IsWorkingDay && !HasActivity;

    /// <summary>A truck still out today has no closing reading yet, and that is not a fault.</summary>
    public bool MileageNeedsReview =>
        (IsComplete && StartingMileage.HasValue != ClosingMileage.HasValue)
        || (StartingMileage is { } start && ClosingMileage is { } close && close < start);

    public bool DistanceWithoutSales => Kilometres is > 0 && Sales == 0m;

    /// <summary>Whether the office has entered anything for the day.</summary>
    public bool HasOfficeEntry =>
        FuelLitres.HasValue || AccountSales.HasValue || AreaSource == "Office" || !string.IsNullOrWhiteSpace(Notes);

    /// <summary>SAP's booked gross profit on the posted dollar sales; null when none is costed or none was read.</summary>
    public decimal? GrossProfit { get; set; }

    /// <summary>The value before VAT <see cref="GrossProfit"/> was measured on.</summary>
    public decimal? CostedNetAmount { get; set; }

    /// <summary>How many of the dollar sales <see cref="GrossProfit"/> was measured on.</summary>
    public int CostedSalesCount { get; set; }

    /// <summary><see cref="GrossProfit"/> as a percentage of <see cref="CostedNetAmount"/>, as the API states it.</summary>
    public decimal? MarginPercent { get; set; }
}

/// <summary>One route over the period, or the fleet (<see cref="RouteId"/> null).</summary>
public class VanDailyTruckSummary
{
    public int? RouteId { get; set; }
    public string RouteCode { get; set; } = string.Empty;
    public string RouteName { get; set; } = string.Empty;
    public string? Territory { get; set; }
    public decimal? DailySalesTarget { get; set; }

    /// <summary>Daily target times the period's working days. Null with no target.</summary>
    public decimal? PeriodTarget { get; set; }

    public decimal? TargetToDate { get; set; }
    public decimal Sales { get; set; }
    public decimal Ecocash { get; set; }
    public decimal AccountSales { get; set; }
    public int SalesCount { get; set; }
    public int DaysReported { get; set; }
    public int WorkingDaysElapsed { get; set; }
    public int CustomersVisited { get; set; }
    public int ProductiveCalls { get; set; }
    public int NewCustomers { get; set; }
    public int PlannedCustomers { get; set; }
    public int CcrCustomersVisited { get; set; }

    /// <summary><c>Round</c> or <c>List</c>, saying which the period's CCR is over. Null with no plan.</summary>
    public string? PlanBasis { get; set; }

    public bool PlanIsWholeList => string.Equals(PlanBasis, "List", StringComparison.Ordinal);

    /// <summary>
    /// Days that had a list and no round. Where the period has round days these are left out of its
    /// CCR, and this is how many.
    /// </summary>
    public int DaysOnWholeList { get; set; }

    public int PcrProductiveCalls { get; set; }
    public int PcrCallsMade { get; set; }
    public int Kilometres { get; set; }
    public decimal FuelLitres { get; set; }

    public decimal? BalanceToTarget => PeriodTarget is { } target ? target - Sales : null;

    /// <summary>The SAP business partner (van account) the truck sells on; null on the fleet line or with none.</summary>
    public string? BusinessPartnerCode { get; set; }

    /// <summary>
    /// Every active customer on the truck's list (its van account's route customers), as they stand when the
    /// report was read. Null with no van account and from an older API; on the fleet line, the live trucks' added up.
    /// </summary>
    public int? CustomerCount { get; set; }

    public double? TargetAchieved =>
        PeriodTarget is > 0 ? (double)(Sales / PeriodTarget.Value) : null;

    public double? CallComplianceRate =>
        PlannedCustomers > 0 ? (double)CcrCustomersVisited / PlannedCustomers : null;

    public double? ProductiveCallRate =>
        PcrCallsMade > 0 ? (double)PcrProductiveCalls / PcrCallsMade : null;

    public decimal? AverageOrderValue =>
        ProductiveCalls > 0 ? decimal.Round(Sales / ProductiveCalls, 2) : null;

    public decimal? SalesPerKilometre =>
        Kilometres > 0 ? decimal.Round(Sales / Kilometres, 2) : null;

    public decimal? KilometresPerLitre =>
        FuelLitres > 0 ? decimal.Round(Kilometres / FuelLitres, 2) : null;

    /// <summary>SAP's booked gross profit on the posted dollar sales; null when none is costed or none was read.</summary>
    public decimal? GrossProfit { get; set; }

    /// <summary>The value before VAT <see cref="GrossProfit"/> was measured on.</summary>
    public decimal? CostedNetAmount { get; set; }

    /// <summary>How many of the dollar sales <see cref="GrossProfit"/> was measured on.</summary>
    public int CostedSalesCount { get; set; }

    /// <summary><see cref="GrossProfit"/> as a percentage of <see cref="CostedNetAmount"/>, as the API states it.</summary>
    public decimal? MarginPercent { get; set; }
}

/// <summary>How many truck-days in the period each check picked out.</summary>
public class VanDailyTruckExceptions
{
    public int BelowTarget { get; set; }
    public int NotReported { get; set; }
    public int MileageNeedsReview { get; set; }
    public int DistanceWithoutSales { get; set; }
    public int ReturnedLate { get; set; }
}

/// <summary>
/// The office's figures for a truck's day, as <c>PUT api/van-sales/truck-days/{routeId}/{date}</c>
/// takes them. A null clears that figure; all four null removes the entry.
/// </summary>
public class VanTruckDayEntryInput
{
    public string? AreaName { get; set; }
    public decimal? FuelLitres { get; set; }
    public decimal? AccountSales { get; set; }
    public string? Notes { get; set; }
}

/// <summary>The entry as it stands after a save. <see cref="HasEntry"/> is false when nothing was left.</summary>
public class VanTruckDayEntry
{
    public int RouteId { get; set; }
    public DateTime TradingDate { get; set; }
    public bool HasEntry { get; set; }
    public string? AreaName { get; set; }
    public decimal? FuelLitres { get; set; }
    public decimal? AccountSales { get; set; }
    public string? Notes { get; set; }
    public string? UpdatedByName { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
