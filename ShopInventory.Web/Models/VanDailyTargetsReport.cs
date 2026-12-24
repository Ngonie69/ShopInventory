namespace ShopInventory.Web.Models;

/// <summary>
/// The daily report email, as management asked for it: for every truck on one day, when it left the DC, its
/// CCR and PCR, when it got back, its customers (planned, visited and added), its takings against its
/// daily target, its takings from the first of the month against its target over those days, and the
/// kilometres it drove. Built from the same month's truck
/// report as the management report, so a truck's figures here are the ones the management report's daily
/// view and truck cards show for the day.
/// </summary>
/// <remarks>Every amount is US dollars before VAT: the truck report is read with <c>beforeVat=true</c>.</remarks>
/// <param name="Day">The trading day carried.</param>
/// <param name="Trucks">Each truck, best day's sales first; a truck that reported nothing is still listed.</param>
/// <param name="Fleet">All the trucks together.</param>
/// <param name="TrucksReporting">Trucks with any Start Day, call or sale on <paramref name="Day"/>.</param>
/// <param name="WorkingDaysToDay">Monday to Friday days from the first of the month to <paramref name="Day"/>, inclusive.</param>
/// <param name="TargetVatRate">The standard rate the targets were taken back to before VAT at.</param>
public sealed record VanDailyTargetsReport(
    DateTime Day,
    IReadOnlyList<VanDailyTargetsLine> Trucks,
    VanDailyTargetsLine Fleet,
    int TrucksReporting,
    int WorkingDaysToDay,
    decimal TargetVatRate)
{
    /// <summary>The first of the month <see cref="Day"/> is in.</summary>
    public DateTime Month => new(Day.Year, Day.Month, 1);

    /// <summary>
    /// Monday to Friday. A truck owes its daily target, and a report, on these; Saturday is worked but has no
    /// target, so a truck that did not go out on one is not "not reported".
    /// </summary>
    public bool IsWorkingDay => Day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
}

/// <summary>One truck, or the fleet, on the day and over the month to that day.</summary>
/// <param name="Name">The SAP business partner the truck sells on, else its route's name.</param>
/// <param name="Reported">Any Start Day, call or sale on the day.</param>
/// <param name="Calls">The day's calls, which the PCR and CCR are measured on.</param>
/// <param name="DailyTarget">The day's target; null on a Saturday and for a truck with none.</param>
/// <param name="Sales">The day's van sales.</param>
/// <param name="TargetToDate">The daily targets from the first of the month to the day, added up; null with none.</param>
/// <param name="SalesToDate">Van sales from the first of the month to the day.</param>
/// <param name="MonthTarget">The whole month's target, as the management report has it; null with none.</param>
/// <param name="Kilometres">Odometer in less odometer out; null with no pair of readings. The fleet's is every truck's added up.</param>
public sealed record VanDailyTargetsLine(
    string Name,
    bool Reported,
    VanManagementCalls Calls,
    decimal? DailyTarget,
    decimal Sales,
    decimal? TargetToDate,
    decimal SalesToDate,
    decimal? MonthTarget,
    int? Kilometres)
{
    /// <summary>The truck's route, which its day rows carry; null for the fleet.</summary>
    public int? RouteId { get; init; }

    /// <summary>When the truck left the DC: the first Start Day, CAT. Null for the fleet and with none.</summary>
    public DateTime? CheckOut { get; init; }

    /// <summary>When it got back: the last End Day, CAT. Null for the fleet, with none, and when <see cref="ClosedLate"/>.</summary>
    public DateTime? CheckIn { get; init; }

    /// <summary>End Day was tapped on a later date, so there is no time it got back that day.</summary>
    public bool ClosedLate { get; init; }

    /// <summary>One odometer reading without the other, or a closing reading below the opening one.</summary>
    public bool MileageNeedsReview { get; init; }

    /// <summary>
    /// The shops due a visit on the day, which the CCR is measured against: the day's round. Null where no
    /// round is known. The truck report falls back to the whole customer list then, which is the week's
    /// customers or the whole cycle's and not the day's, so management asked for it not to be shown here.
    /// </summary>
    public int? PlannedCustomers => HasRound ? Calls.PlannedCustomers : null;

    /// <summary>
    /// Existing customers checked into on the day: the shops checked into, less the customers added that day,
    /// which <see cref="NewCustomers"/> counts, so the two never overlap. The fleet's is every truck's added
    /// up, so a shop two trucks called on counts twice.
    /// </summary>
    public int CustomersVisited { get; init; }

    /// <summary>Customers a rep on the truck added on the day; for the fleet, every truck's added up.</summary>
    public int NewCustomers { get; init; }

    public double? ProductiveCallRate => Calls.ProductiveCallRate;

    /// <summary>Over <see cref="PlannedCustomers"/>, so null with it: a rate against the whole list is no call completion rate.</summary>
    public double? CallComplianceRate => HasRound ? Calls.CallComplianceRate : null;

    private bool HasRound => Calls is { PlannedCustomers: > 0, OnWholeListOnly: false };

    public double? DailyTargetMet => DailyTarget is > 0 ? (double)(Sales / DailyTarget.Value) : null;

    public double? TargetToDateMet => TargetToDate is > 0 ? (double)(SalesToDate / TargetToDate.Value) : null;

    /// <summary>What is still to sell to be level with the target to date; negative when ahead of it.</summary>
    public decimal? BehindTargetToDate => TargetToDate is { } target ? target - SalesToDate : null;
}
