using Microsoft.EntityFrameworkCore;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.VanSalesReports.Queries;

/// <summary>One truck on one trading day: the unit every van call rate is measured on.</summary>
/// <param name="Truck">The van account both reps on the truck sign in as, upper-cased.</param>
/// <param name="TradingDate">The trading day, CAT, with no time of day.</param>
public readonly record struct VanTruckDayKey(string Truck, DateTime TradingDate);

/// <summary>
/// The calls, plans and sales of each truck-day, pooled across the reps who worked it.
/// </summary>
/// <remarks>
/// <para>
/// Each truck carries two reps under one van account, and they take turns at the counter through the
/// day. One may check in at a shop and the other write its invoice. Measured per rep-day, that single
/// call becomes a check-in that bought nothing on one rep and a sale with no call on the other, and a
/// plan both reps snapshotted at Start Day is counted twice. So the CCR and the PCR are measured per
/// truck-day. Check-ins and buyers are each distinct shops across both reps, and the plan is the
/// truck's, read once.
/// </para>
/// <para>
/// The truck is the rep's <c>AssignedBusinessPartnerCode</c>. A rep with none is treated as a truck
/// of one.
/// </para>
/// <para>
/// A row that covers some rep-days is measured over the truck-days those rep-days touch, in full,
/// including the other rep's half. A rep's strike rate is therefore the truck's on the days they
/// worked, and both reps on a truck show the same figure: the work cannot be split between them.
/// </para>
/// </remarks>
public sealed class VanTruckDays
{
    private readonly Func<Guid, string> _truckOf;
    private readonly Dictionary<VanTruckDayKey, TruckDay> _days = [];

    private VanTruckDays(Func<Guid, string> truckOf) => _truckOf = truckOf;

    /// <summary>One truck-day's pooled figures.</summary>
    public sealed class TruckDay
    {
        public HashSet<string> CheckedInto { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<VanSaleFact> Sales { get; } = [];

        /// <summary>The departure records the truck's reps opened, earliest departure first.</summary>
        public List<VanRouteDayEntity> RouteDays { get; } = [];

        /// <summary>
        /// The truck's whole customer list as counted at Start Day: the largest any rep on it
        /// snapshotted, so a count both reps recorded is taken once. Null when no rep opened the day.
        /// </summary>
        public int? RosterAtStart { get; set; }

        /// <summary>
        /// The day's round: the shops the truck was due at in the area it worked. Null when that is
        /// not known. See <see cref="VanDayPlans"/>.
        /// </summary>
        public VanDayPlans.DayPlan? Round { get; set; }

        /// <summary>
        /// The shops a rep added as new customers on this trading day, as <see cref="VanDayPlans.Shop"/>
        /// spells them. They are in neither the CCR nor the PCR on this day: a shop signed up today was
        /// not a call anyone planned, and its first sale is the sign-up, not a call that converted. From
        /// the day after, it is an ordinary customer. Each later round in the area it was first called in
        /// holds it (<see cref="VanDayPlans"/>), and any call on it counts towards the PCR.
        /// </summary>
        /// <remarks>
        /// It stays in <see cref="CheckedInto"/>, so the day's customers visited still sees it; the daily
        /// report takes it out of that column itself, by name.
        /// </remarks>
        public IReadOnlySet<string> AddedToday { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// How many shops the truck's calls are measured against: the day's round where it is known,
        /// otherwise the whole list. <see cref="PlanBasis"/> says which. Null when there is neither.
        /// A shop added today is not on the round, even where the office scheduled it for today's weekday.
        /// </summary>
        public int? Planned => Round is { } round
            ? round.Shops.Count(shop => !AddedToday.Contains(shop))
            : RosterAtStart;

        /// <summary><see cref="VanPlanBasis.Round"/> or <see cref="VanPlanBasis.List"/>; null with no plan at all.</summary>
        public string? PlanBasis =>
            Round is not null ? VanPlanBasis.Round : RosterAtStart.HasValue ? VanPlanBasis.List : null;

        /// <summary>
        /// The calls that count towards the plan: check-ins at shops on the round. Against the whole
        /// list every check-in counts, because which shops the list held was never recorded.
        /// </summary>
        /// <remarks>
        /// A shop outside the round that was checked into is a call, and is in <see cref="CheckedInto"/>
        /// and in the PCR. It is not a planned call completed, so it does not lift the CCR past what
        /// the round allows.
        /// </remarks>
        public int PlannedCallsMade => Round is { } round
            ? CheckedInto.Count(shop => VanDayPlans.Shop(shop) is { } code && round.Shops.Contains(code) && !AddedToday.Contains(code))
            : CheckedInto.Count(shop => !IsAddedToday(shop));

        public bool HasCheckIns => CheckedInto.Count > 0;

        /// <summary>
        /// Distinct shops that bought from either rep, with every unattributed sale on the truck-day
        /// one call between them. Not <see cref="VanSalesMeasures.CountProductiveCalls"/>, which
        /// counts per rep-day and would score a shop both reps sold to as two calls that bought.
        /// A shop added today is not counted (<see cref="AddedToday"/>).
        /// </summary>
        public int ProductiveCalls => BoughtCodes.Count + (HasUnattributedSale ? 1 : 0);

        /// <summary>
        /// Check-ins plus buyers who were not checked into, leaving out shops added today. See
        /// <see cref="VanSalesMeasures.CountCallsMade"/>.
        /// </summary>
        public int CallsMade => VanSalesMeasures.CountCallsMade(
            CheckedInto.Where(shop => !IsAddedToday(shop)), BoughtCodes, HasUnattributedSale);

        private bool IsAddedToday(string? code) =>
            AddedToday.Count > 0 && VanDayPlans.Shop(code) is { } shop && AddedToday.Contains(shop);

        private HashSet<string> BoughtCodes =>
            Sales.Where(sale => sale.RouteCustomerCode is not null && !IsAddedToday(sale.RouteCustomerCode))
                .Select(sale => sale.RouteCustomerCode!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        private bool HasUnattributedSale => Sales.Any(sale => sale.RouteCustomerCode is null);
    }

    /// <summary>
    /// Builds the truck-days from everything a report has loaded. <c>accounts</c> is each rep's
    /// assigned van account; a rep missing from it is a truck of one. <c>added</c> is the shops reps added
    /// as new customers on each trading day; see <see cref="TruckDay.AddedToday"/>.
    /// </summary>
    public static VanTruckDays Build(
        IEnumerable<VanSaleFact> sales,
        IReadOnlyDictionary<VanSalesDayKey, HashSet<string>> visits,
        IEnumerable<VanRouteDayEntity> routeDays,
        IReadOnlyDictionary<Guid, string?> accounts,
        VanDayPlans? plans = null,
        IReadOnlyDictionary<DateTime, HashSet<string>>? added = null)
    {
        var ledger = new VanTruckDays(userId => TruckOf(userId, accounts));

        foreach (var sale in sales)
        {
            ledger.Day(sale.Key).Sales.Add(sale);
        }

        foreach (var (key, shops) in visits)
        {
            ledger.Day(key).CheckedInto.UnionWith(shops);
        }

        foreach (var day in routeDays)
        {
            var truckDay = ledger.Day(new VanSalesDayKey(day.UserId, day.TradingDate.Date));
            truckDay.RosterAtStart = Math.Max(truckDay.RosterAtStart ?? 0, day.PlannedCustomerCount);
            truckDay.RouteDays.Add(day);
        }

        foreach (var (key, day) in ledger._days)
        {
            day.RouteDays.Sort((a, b) => a.DepartedAt.CompareTo(b.DepartedAt));
            day.Round = plans?.PlanFor(key.Truck, key.TradingDate);

            if (added is not null && added.TryGetValue(key.TradingDate.Date, out var shops))
            {
                day.AddedToday = shops;
            }
        }

        return ledger;
    }

    /// <summary>
    /// The shops reps added as new customers, by the trading day they were added on, spelled as
    /// <see cref="VanDayPlans.Shop"/> spells them. The same customers the daily report's New column
    /// counts: those a rep recorded, not ones the office imported.
    /// </summary>
    private static async Task<Dictionary<DateTime, HashSet<string>>> LoadAddedAsync(
        ApplicationDbContext db,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        var (windowStartUtc, windowEndUtc) = VanSalesFacts.ToUtcWindow(from, to);

        var created = await db.RouteCustomers
            .AsNoTracking()
            .Where(customer => customer.CreatedByUserId != null
                               && customer.CreatedAt >= windowStartUtc
                               && customer.CreatedAt < windowEndUtc)
            .Select(customer => new { customer.CreatedAt, customer.Code })
            .ToListAsync(cancellationToken);

        var added = new Dictionary<DateTime, HashSet<string>>();

        foreach (var customer in created)
        {
            if (VanDayPlans.Shop(customer.Code) is not { } shop)
            {
                continue;
            }

            var day = VanSalesFacts.TradingDayOf(customer.CreatedAt);

            if (!added.TryGetValue(day, out var shops))
            {
                added[day] = shops = new HashSet<string>(StringComparer.Ordinal);
            }

            shops.Add(shop);
        }

        return added;
    }

    /// <summary>
    /// Loads the truck-days for a period. Each input a report already holds for the whole fleet can be
    /// passed in and is reused. Pass null for anything the report loaded filtered to a rep or a route:
    /// a filtered load holds one rep's half of a truck, so that input is read again for every rep.
    /// </summary>
    public static async Task<VanTruckDays> LoadAsync(
        ApplicationDbContext db,
        TaxSettings tax,
        DateTime from,
        DateTime to,
        IReadOnlyCollection<VanSaleFact>? fleetSales,
        IReadOnlyDictionary<VanSalesDayKey, HashSet<string>>? fleetVisits,
        IReadOnlyCollection<VanRouteDayEntity>? fleetRouteDays,
        CancellationToken cancellationToken)
    {
        var sales = fleetSales
                    ?? await VanSalesFactReader.LoadSalesAsync(db, tax, new VanSalesFactFilter(from, to), cancellationToken);
        var visits = fleetVisits ?? await LoadVisitsAsync(db, from, to, cancellationToken);
        var routeDays = fleetRouteDays
                        ?? await db.VanRouteDays
                            .AsNoTracking()
                            .Where(day => day.TradingDate >= from && day.TradingDate <= to)
                            .ToListAsync(cancellationToken);

        var userIds = sales.Select(sale => sale.UserId)
            .Concat(visits.Keys.Select(key => key.UserId))
            .Concat(routeDays.Select(day => day.UserId))
            .Distinct()
            .ToList();

        var accounts = userIds.Count == 0
            ? new Dictionary<Guid, string?>()
            : await db.Users
                .AsNoTracking()
                .Where(user => userIds.Contains(user.Id))
                .Select(user => new { user.Id, user.AssignedBusinessPartnerCode })
                .ToDictionaryAsync(user => user.Id, user => user.AssignedBusinessPartnerCode, cancellationToken);

        // The rounds are read for the same period, with the thirteen weeks before it that say what
        // each round holds.
        var plans = await VanDayPlans.LoadAsync(db, from, to, cancellationToken);
        var added = await LoadAddedAsync(db, from, to, cancellationToken);

        return Build(sales, visits, routeDays, accounts, plans, added);
    }

    /// <summary>Every van check-in in the period, as distinct shops per rep per trading day.</summary>
    private static async Task<Dictionary<VanSalesDayKey, HashSet<string>>> LoadVisitsAsync(
        ApplicationDbContext db,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        var (windowStartUtc, windowEndUtc) = VanSalesFacts.ToUtcWindow(from, to);

        var entries = await db.TimesheetEntries
            .AsNoTracking()
            .Where(entry => entry.Channel == TimesheetChannel.VanSales
                            && entry.CheckInTime >= windowStartUtc
                            && entry.CheckInTime < windowEndUtc)
            .Select(entry => new { entry.UserId, entry.CheckInTime, entry.CustomerCode })
            .ToListAsync(cancellationToken);

        return entries
            .GroupBy(entry => new VanSalesDayKey(entry.UserId, VanSalesFacts.TradingDayOf(entry.CheckInTime)))
            .ToDictionary(
                group => group.Key,
                group => group.Select(entry => entry.CustomerCode).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The truck a rep works on: their van account, or the rep alone when they have none.</summary>
    public static string TruckOf(Guid userId, IReadOnlyDictionary<Guid, string?> accounts) =>
        accounts.TryGetValue(userId, out var account) && !string.IsNullOrWhiteSpace(account)
            ? account.Trim().ToUpperInvariant()
            : $"rep:{userId:N}";

    /// <summary>Every truck-day the period holds, for a report whose rows are the trucks themselves.</summary>
    public IReadOnlyDictionary<VanTruckDayKey, TruckDay> All => _days;

    public VanTruckDayKey KeyOf(VanSalesDayKey repDay) => new(_truckOf(repDay.UserId), repDay.TradingDate);

    /// <summary>The truck-day a rep-day belongs to, or null when nothing at all was recorded on it.</summary>
    public TruckDay? Find(VanSalesDayKey repDay) =>
        _days.TryGetValue(KeyOf(repDay), out var day) ? day : null;

    /// <summary>
    /// The departure record a rep-day ran under: the rep's own, or failing that the one the other rep
    /// on the truck opened. A Start Day describes the truck's round, so a rep who sold from the truck
    /// without tapping it was still on that route. Null only when nobody on the truck opened the day.
    /// </summary>
    public VanRouteDayEntity? RouteDayOf(VanSalesDayKey repDay)
    {
        var routeDays = Find(repDay)?.RouteDays;

        return routeDays is null or { Count: 0 }
            ? null
            : routeDays.FirstOrDefault(day => day.UserId == repDay.UserId) ?? routeDays[0];
    }

    /// <summary>
    /// <see cref="RouteDayOf"/> for each rep-day that has one, keyed as the reports key their own
    /// departure records.
    /// </summary>
    public Dictionary<VanSalesDayKey, VanRouteDayEntity> RouteDaysFor(IEnumerable<VanSalesDayKey> repDays) =>
        repDays
            .Distinct()
            .Select(key => (Key: key, Day: RouteDayOf(key)))
            .Where(pair => pair.Day is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Day!);

    /// <summary>
    /// Distance covered, once per truck-day. Two reps on a truck may both read the odometer, and
    /// adding their readings would double the trip, so each truck-day takes its longest reading.
    /// Null when no truck-day read both ends. See <see cref="VanSalesMeasures.SumKilometres"/>.
    /// </summary>
    public int? SumKilometres(IEnumerable<VanSalesDayKey> repDays)
    {
        var distances = TruckDaysOf(repDays)
            .Select(day => day.RouteDays
                .Select(routeDay => VanSalesMeasures.SumKilometres([routeDay]))
                .Max())
            .Where(distance => distance.HasValue)
            .Select(distance => distance!.Value)
            .ToList();

        return distances.Count > 0 ? distances.Sum() : null;
    }

    /// <summary>
    /// Distinct shops checked into, summed over the truck-days the rep-days touch. Null when none of
    /// them has a check-in: calls never recorded are not calls never made.
    /// </summary>
    public int? CountCalls(IEnumerable<VanSalesDayKey> repDays)
    {
        var withCalls = TruckDaysOf(repDays).Where(day => day.HasCheckIns).ToList();
        return withCalls.Count == 0 ? null : withCalls.Sum(day => day.CheckedInto.Count);
    }

    /// <summary>The truck's plan, summed over the truck-days touched. Null when none of them has one.</summary>
    public int? SumPlanned(IEnumerable<VanSalesDayKey> repDays)
    {
        var opened = VanPlanBasis.DaysToMeasure(
            TruckDaysOf(repDays).Where(day => day.Planned.HasValue), day => day.PlanBasis);

        return opened.Count == 0 ? null : opened.Sum(day => day.Planned!.Value);
    }

    /// <summary>
    /// The CCR's two halves over the truck-days with a plan above zero, the only days that state one.
    /// Null when there are none.
    /// </summary>
    public (int Planned, int Calls)? MeasureAgainstPlan(IEnumerable<VanSalesDayKey> repDays)
    {
        // Over the days with a round where any has one; see VanPlanBasis.DaysToMeasure.
        var planned = VanPlanBasis.DaysToMeasure(
            TruckDaysOf(repDays).Where(day => day.Planned is > 0), day => day.PlanBasis);

        return planned.Count == 0
            ? null
            : (planned.Sum(day => day.Planned!.Value), planned.Sum(day => day.PlannedCallsMade));
    }

    /// <summary>
    /// The PCR's two halves over the truck-days that have check-ins. Null when none does. Both halves
    /// come from the same truck-days, so the rate cannot pass 100%.
    /// </summary>
    public VanSalesMeasures.ProductiveCallBasis? MeasureProductiveCalls(IEnumerable<VanSalesDayKey> repDays)
    {
        var measured = TruckDaysOf(repDays).Where(day => day.HasCheckIns).ToList();

        return measured.Count == 0
            ? null
            : new VanSalesMeasures.ProductiveCallBasis(
                measured.Sum(day => day.ProductiveCalls),
                measured.Sum(day => day.CallsMade));
    }

    private IEnumerable<TruckDay> TruckDaysOf(IEnumerable<VanSalesDayKey> repDays) =>
        repDays
            .Select(KeyOf)
            .Distinct()
            .Select(key => _days.TryGetValue(key, out var day) ? day : null)
            .Where(day => day is not null)
            .Select(day => day!);

    private TruckDay Day(VanSalesDayKey repDay)
    {
        var key = KeyOf(repDay);

        if (!_days.TryGetValue(key, out var day))
        {
            day = new TruckDay();
            _days[key] = day;
        }

        return day;
    }
}
