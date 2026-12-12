using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesReports.Queries.GetVanDailyTruckReport;

public sealed class GetVanDailyTruckReportHandler(
    ApplicationDbContext db,
    IOptions<TaxSettings> tax,
    ShopInventory.Common.Sales.ISaleInvoiceCostReader? costReader = null,
    ILogger<GetVanDailyTruckReportHandler>? logger = null
) : IRequestHandler<GetVanDailyTruckReportQuery, ErrorOr<VanDailyTruckReportResult>>
{
    /// <summary>
    /// A quarter. The report returns a row per route per working day, so a year of it is a few
    /// thousand rows that nobody reads as days; the performance report is the one for long periods.
    /// </summary>
    public const int MaximumDays = 93;

    public async Task<ErrorOr<VanDailyTruckReportResult>> Handle(
        GetVanDailyTruckReportQuery query,
        CancellationToken cancellationToken)
    {
        var from = query.FromDate.Date;
        var to = query.ToDate.Date;

        if (to < from)
        {
            return Errors.VanTruckDays.InvalidRange;
        }

        if ((to - from).TotalDays >= MaximumDays)
        {
            return Errors.VanTruckDays.RangeTooWide(MaximumDays);
        }

        var today = AuditService.ToCAT(DateTime.UtcNow).Date;
        var lastDay = to < today ? to : today;

        var workingDays = Days(from, to).Where(IsWorkingDay).ToList();
        var workingDaysElapsed = workingDays.Where(day => day <= today).ToList();

        var amounts = new Amounts(query.BeforeVat, tax.Value.VatRate);

        var trucks = await VanTruckDays.LoadAsync(db, tax.Value, from, to, null, null, null, cancellationToken);

        // SAP's booked gross profit on the period's posted sales, for each truck-day's dollars.
        var margin = await VanSalesMargin.LoadAsync(
            trucks.All.Values.SelectMany(truckDay => truckDay.Sales).ToList(), costReader, logger, cancellationToken);

        // Which truck each rep is on and which route each truck runs, as the plans read them.
        var truckRoutes = await VanTruckRoutes.LoadAsync(db, cancellationToken);

        var rows = new Dictionary<(int RouteId, DateTime Day), DayAccumulator>();
        var salesOutsideRoutes = 0m;
        var outsideRoutes = new List<VanSaleFact>();

        DayAccumulator RowFor(int routeId, DateTime day)
        {
            if (!rows.TryGetValue((routeId, day), out var row))
            {
                row = new DayAccumulator();
                rows[(routeId, day)] = row;
            }

            return row;
        }

        foreach (var (key, truckDay) in trucks.All)
        {
            // The day's own record first: it is a snapshot of the route the truck was opened on,
            // and a truck moved to another route last week must not take its history with it.
            var routeId = truckDay.RouteDays.Select(day => day.RouteId).FirstOrDefault(id => id.HasValue)
                          ?? truckRoutes.RouteOf(key.Truck);

            if (routeId is not { } route)
            {
                salesOutsideRoutes += truckDay.Sales.Where(IsDollars).Sum(amounts.Of);
                outsideRoutes.AddRange(truckDay.Sales.Where(IsDollars));
                continue;
            }

            RowFor(route, key.TradingDate).Add(truckDay);
        }

        var newCustomers = await AddNewCustomersAsync(from, to, truckRoutes, trucks, RowFor, cancellationToken);

        var entries = await db.VanTruckDayEntries
            .AsNoTracking()
            .Where(entry => entry.TradingDate >= from && entry.TradingDate <= to)
            .Select(entry => new { entry.RouteId, entry.TradingDate, entry.AreaName, entry.FuelLitres, entry.AccountSales, entry.Notes })
            .ToListAsync(cancellationToken);

        foreach (var entry in entries)
        {
            var row = RowFor(entry.RouteId, entry.TradingDate.Date);
            row.OfficeArea = entry.AreaName;
            row.FuelLitres = entry.FuelLitres;
            row.AccountSales = amounts.Typed(entry.AccountSales);
            row.Notes = entry.Notes;
        }

        // Live routes are listed whether or not they traded: a truck that reported nothing all week
        // is the finding. A retired or deleted one is listed only where it has days in the period.
        var routeIds = rows.Keys.Select(key => key.RouteId).Distinct().ToList();

        var routes = await db.Routes
            .AsNoTracking()
            .Where(route => (route.IsActive && route.DeletedAt == null) || routeIds.Contains(route.Id))
            .Select(route => new RouteFacts(
                route.Id, route.Code, route.Name, route.Territory, route.DailySalesTarget,
                route.IsActive && route.DeletedAt == null))
            .ToListAsync(cancellationToken);

        var plan = await RouteDayPlan.LoadAsync(db, routes.Select(route => route.Id).ToList(), cancellationToken);

        // Each month's own target where the office set one; the route's daily target where it did not.
        var targets = await VanRouteTargets.LoadAsync(db, routes.Select(route => route.Id).ToList(), from, to, cancellationToken);

        var days = new List<VanDailyTruckDayDto>();

        foreach (var route in routes.OrderBy(route => route.Territory).ThenBy(route => route.Name))
        {
            var routeDays = rows.Keys.Where(key => key.RouteId == route.Id).Select(key => key.Day);

            // A live route owes a row for every working day so far. Any route owes one for a day it traded.
            var listed = (route.IsLive ? workingDaysElapsed : [])
                .Concat(routeDays)
                .Where(day => day >= from && day <= lastDay)
                .Distinct()
                .OrderBy(day => day);

            foreach (var day in listed)
            {
                rows.TryGetValue((route.Id, day), out var row);
                days.Add(Build(
                    route, day, row ?? new DayAccumulator(), plan[route.Id], today, margin,
                    amounts.Typed(targets.ForDay(route.Id, route.DailySalesTarget, day)), amounts));
            }
        }

        var accounts = await RouteAccountsAsync(cancellationToken);
        var customerCounts = await CustomerCountsAsync(cancellationToken);

        int? CustomersOn(int routeId) =>
            accounts.TryGetValue(routeId, out var account) ? customerCounts.GetValueOrDefault(account) : null;

        var routeTargets = routes.ToDictionary(route => route.Id, route => TargetsOf(route, targets, workingDays, workingDaysElapsed, amounts));

        var summaries = routes
            .OrderBy(route => route.Territory)
            .ThenBy(route => route.Name)
            .Select(route => Summarise(
                route.Id,
                route.Code,
                route.Name,
                route.Territory,
                routeTargets[route.Id],
                days.Where(day => day.RouteId == route.Id).ToList(),
                workingDays.Count,
                workingDaysElapsed.Count) with
            {
                BusinessPartnerCode = accounts.GetValueOrDefault(route.Id),
                CustomerCount = CustomersOn(route.Id)
            })
            .ToList();

        // The fleet's target is its live trucks' targets added up; a retired truck owes nothing.
        var live = routes.Where(route => route.IsLive).Select(route => routeTargets[route.Id]).ToList();

        var total = Summarise(
            null,
            "ALL",
            "All trucks",
            null,
            new PeriodTargets(
                SumOrNull(live.Select(target => target.Daily)),
                SumOrNull(live.Select(target => target.Period)),
                SumOrNull(live.Select(target => target.ToDate))),
            days,
            workingDays.Count,
            workingDaysElapsed.Count) with
        {
            CustomerCount = SumOrNull(routes.Where(route => route.IsLive).Select(route => CustomersOn(route.Id)))
        };

        return new VanDailyTruckReportResult(
            from,
            to,
            DateTime.UtcNow,
            workingDays.Count,
            workingDaysElapsed.Count,
            summaries,
            days.OrderBy(day => day.TradingDate).ThenBy(day => day.Territory).ThenBy(day => day.RouteName).ToList(),
            total,
            new VanDailyTruckExceptionsDto(
                days.Count(day => day.BelowTarget),
                days.Count(day => day.NotReported),
                days.Count(day => day.MileageNeedsReview),
                days.Count(day => day.DistanceWithoutSales),
                days.Count(day => day.ReturnedLate)),
            salesOutsideRoutes)
        {
            Margin = margin.Status,
            SalesOutsideRoutesByTender = new VanDailyTruckTenders(
                OutsidePaid(VanSalesTender.Cash),
                OutsidePaid(VanSalesTender.Ecocash),
                OutsidePaid(VanSalesTender.Innbucks),
                OutsidePaid(VanSalesTender.Other),
                OutsidePaid(VanSalesTender.Untendered)),
            AmountsBeforeVat = amounts.BeforeVat,
            TargetVatRate = amounts.BeforeVat ? amounts.VatRate : null,
            NewCustomers = NewCustomersOn(newCustomers, routes)
        };

        decimal OutsidePaid(VanSalesTender tender) =>
            outsideRoutes.Where(sale => sale.Tender == tender).Sum(amounts.Of);
    }

    /// <summary>
    /// What a figure is counted in: what the customer paid, or before VAT. A sale is taken back by its own
    /// VAT, so a zero-rated line keeps its value; a figure the office types with VAT, a target or account
    /// sales, has no lines and can only be taken back at the standard rate.
    /// </summary>
    private sealed class Amounts(bool beforeVat, decimal vatRate)
    {
        public bool BeforeVat => beforeVat;

        public decimal VatRate => vatRate;

        public decimal Of(VanSaleFact sale) => beforeVat ? sale.NetAmount : sale.TotalAmount;

        /// <summary>A figure typed with VAT, to the cent, rounded as the targets page rounds it.</summary>
        public decimal? Typed(decimal? withVat) =>
            beforeVat && withVat is { } amount ? decimal.Round(amount / (1 + vatRate), 2) : withVat;
    }

    /// <summary>
    /// Each route's van account: the business partner most of its active reps are assigned to, ties to
    /// the lowest code so the answer does not move between runs.
    /// </summary>
    private async Task<Dictionary<int, string>> RouteAccountsAsync(CancellationToken cancellationToken)
    {
        var reps = await db.Users
            .AsNoTracking()
            .Where(user => user.IsActive
                           && user.RouteId != null
                           && user.AssignedBusinessPartnerCode != null
                           && user.AssignedBusinessPartnerCode != "")
            .Select(user => new { RouteId = user.RouteId!.Value, Account = user.AssignedBusinessPartnerCode! })
            .ToListAsync(cancellationToken);

        return reps
            .GroupBy(rep => rep.RouteId)
            .ToDictionary(
                route => route.Key,
                route => route
                    .GroupBy(rep => rep.Account.Trim().ToUpperInvariant())
                    .OrderByDescending(account => account.Count())
                    .ThenBy(account => account.Key, StringComparer.Ordinal)
                    .First().Key);
    }

    /// <summary>
    /// Active route customers on each van account, keyed as <see cref="RouteAccountsAsync"/> keys the
    /// accounts: trimmed and upper-cased.
    /// </summary>
    private async Task<Dictionary<string, int>> CustomerCountsAsync(CancellationToken cancellationToken)
    {
        var counts = await db.RouteCustomers
            .AsNoTracking()
            .Where(customer => customer.IsActive)
            .GroupBy(customer => customer.AssignedBusinessPartnerCode)
            .Select(group => new { Account = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        return counts
            .Where(row => !string.IsNullOrWhiteSpace(row.Account))
            .GroupBy(row => row.Account.Trim().ToUpperInvariant())
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Count), StringComparer.Ordinal);
    }

    /// <summary>
    /// Route customers first recorded on each day, credited to the truck of the rep who recorded them.
    /// Returns the ones counted, each with the route and day it was counted on, so they can be named.
    /// </summary>
    private async Task<List<NewCustomer>> AddNewCustomersAsync(
        DateTime from,
        DateTime to,
        VanTruckRoutes truckRoutes,
        VanTruckDays trucks,
        Func<int, DateTime, DayAccumulator> rowFor,
        CancellationToken cancellationToken)
    {
        var (windowStartUtc, windowEndUtc) = VanSalesFacts.ToUtcWindow(from, to);

        var created = await db.RouteCustomers
            .AsNoTracking()
            .Where(customer => customer.CreatedByUserId != null
                               && customer.CreatedAt >= windowStartUtc
                               && customer.CreatedAt < windowEndUtc)
            .Select(customer => new
            {
                customer.CreatedByUserId,
                customer.CreatedAt,
                customer.Code,
                customer.Name,
                customer.Surname,
                Username = customer.CreatedByUser == null ? null : customer.CreatedByUser.Username,
                FirstName = customer.CreatedByUser == null ? null : customer.CreatedByUser.FirstName,
                LastName = customer.CreatedByUser == null ? null : customer.CreatedByUser.LastName
            })
            .ToListAsync(cancellationToken);

        var counted = new List<NewCustomer>();

        foreach (var customer in created)
        {
            var day = VanSalesFacts.TradingDayOf(customer.CreatedAt);
            var truck = truckRoutes.TruckOf(customer.CreatedByUserId!.Value);

            var routeId = (trucks.All.TryGetValue(new VanTruckDayKey(truck, day), out var truckDay)
                              ? truckDay.RouteDays.Select(routeDay => routeDay.RouteId).FirstOrDefault(id => id.HasValue)
                              : null)
                          ?? truckRoutes.RouteOf(truck);

            if (routeId is { } route)
            {
                var row = rowFor(route, day);
                row.NewCustomers++;

                // Checked into as well, so also among the day's customers visited.
                if (truckDay is not null && truckDay.CheckedInto.Contains(customer.Code))
                {
                    row.NewCustomersVisited++;
                }

                var fullName = $"{customer.FirstName} {customer.LastName}".Trim();
                counted.Add(new NewCustomer(
                    route,
                    day,
                    customer.Code,
                    string.IsNullOrWhiteSpace(customer.Surname) ? customer.Name : $"{customer.Name} {customer.Surname.Trim()}",
                    fullName.Length > 0 ? fullName : customer.Username,
                    AuditService.ToCAT(customer.CreatedAt)));
            }
        }

        return counted;
    }

    /// <summary>
    /// The customers counted, on the routes the report lists, by day, truck and time. A route the report
    /// does not list has no day row to count them on either.
    /// </summary>
    private static List<VanDailyTruckNewCustomerDto> NewCustomersOn(List<NewCustomer> customers, List<RouteFacts> routes)
    {
        var byId = routes.ToDictionary(route => route.Id);

        return customers
            .Where(customer => byId.ContainsKey(customer.RouteId))
            .Select(customer =>
            {
                var route = byId[customer.RouteId];
                return new VanDailyTruckNewCustomerDto(
                    route.Id, route.Code, route.Name, customer.Day, customer.Code, customer.Name, customer.AddedBy, customer.AddedAt);
            })
            .OrderBy(customer => customer.TradingDate)
            .ThenBy(customer => customer.RouteName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(customer => customer.AddedAt)
            .ToList();
    }

    private sealed record NewCustomer(int RouteId, DateTime Day, string Code, string Name, string? AddedBy, DateTime AddedAt);

    private static VanDailyTruckDayDto Build(
        RouteFacts route,
        DateTime day,
        DayAccumulator row,
        IEnumerable<RouteDayPlan.Stop> stops,
        DateTime today,
        VanSalesMargin margin,
        decimal? dayTarget,
        Amounts amounts)
    {
        var workingDay = IsWorkingDay(day);
        var dollars = row.Sales.Where(IsDollars).ToList();
        var costed = margin.Book.ForInvoices(dollars.Select(sale => sale.SapDocEntry));

        decimal Paid(VanSalesTender tender) =>
            dollars.Where(sale => sale.Tender == tender).Sum(amounts.Of);

        // The reading that covers the most road speaks for the truck: both reps may read the odometer,
        // and adding their readings would double the trip.
        var odometer = row.RouteDays
            .OrderByDescending(routeDay => routeDay.KilometresTravelled ?? -1)
            .ThenByDescending(routeDay => routeDay.StartingMileage.HasValue)
            .FirstOrDefault();

        var dayArea = row.RouteDays.Select(routeDay => routeDay.AreaName).FirstOrDefault(area => !string.IsNullOrWhiteSpace(area));
        var plannedArea = RouteDayPlan.AreaFor(stops, day.DayOfWeek);

        // What the office said wins, then what the day was opened with, then the plan for the weekday.
        // The same order VanDayPlans.AreaOf reads them in, which is what decides the day's round.
        string? area = null;
        string? areaSource = null;

        if (!string.IsNullOrWhiteSpace(row.OfficeArea))
        {
            (area, areaSource) = (row.OfficeArea, "Office");
        }
        else if (dayArea is not null)
        {
            (area, areaSource) = (dayArea, "Day");
        }
        else if (plannedArea is not null)
        {
            (area, areaSource) = (plannedArea, "Plan");
        }

        var returns = row.RouteDays
            .Where(routeDay => routeDay.ReturnedAt.HasValue)
            .Select(routeDay => routeDay.ReturnedAt!.Value)
            .ToList();

        var timeOut = row.RouteDays.Count > 0
            ? AuditService.ToCAT(row.RouteDays.Min(routeDay => routeDay.DepartedAt))
            : (DateTime?)null;
        var timeIn = returns.Count > 0 ? AuditService.ToCAT(returns.Max()) : (DateTime?)null;

        // Money counted has its VAT in it and no figure without it, so a report before VAT leaves it out.
        var declared = amounts.BeforeVat
            ? []
            : row.RouteDays.Select(routeDay => routeDay.DeclaredTotal).Where(amount => amount.HasValue).ToList();
        var otherCurrencies = row.Sales.Where(sale => !IsDollars(sale)).Sum(amounts.Of);

        return new VanDailyTruckDayDto(
            RouteId: route.Id,
            RouteCode: route.Code,
            RouteName: route.Name,
            Territory: route.Territory,
            TradingDate: day,
            IsWorkingDay: workingDay,
            IsComplete: day < today,
            HasDayRecord: row.RouteDays.Count > 0,
            HasActivity: row.RouteDays.Count > 0 || row.Sales.Count > 0 || row.CustomersVisited > 0,
            AreaName: area,
            AreaSource: areaSource,
            TimeOut: timeOut,
            TimeIn: timeIn,
            ReturnedLate: timeIn is { } back && back.Date > day,
            PlannedCustomers: row.Planned,
            PlannedCallsMade: row.PlannedCallsMade,
            PlanBasis: row.PlanBasis,
            CustomersVisited: row.CustomersVisited,
            ProductiveCalls: row.ProductiveCalls,
            CallsMade: row.CallsMade,
            NewCustomers: row.NewCustomers,
            SalesCount: dollars.Count,
            Sales: dollars.Sum(amounts.Of),
            Cash: Paid(VanSalesTender.Cash),
            Ecocash: Paid(VanSalesTender.Ecocash),
            Innbucks: Paid(VanSalesTender.Innbucks),
            OtherTender: Paid(VanSalesTender.Other),
            Untendered: Paid(VanSalesTender.Untendered),
            OtherCurrencySales: otherCurrencies == 0m ? null : otherCurrencies,
            // Which currencies those are, so the page can say what the figure is in rather than show a bare number.
            OtherCurrencyCodes: otherCurrencies == 0m
                ? null
                : string.Join("/", row.Sales
                    .Where(sale => !IsDollars(sale))
                    .Select(sale => VanSaleMoney.CurrencyOf(sale.Currency).ToUpperInvariant())
                    .Distinct()
                    .Order(StringComparer.Ordinal)),
            AccountSales: row.AccountSales,
            DeclaredTotal: declared.Count > 0 ? declared.Sum() : null,
            StartingMileage: odometer?.StartingMileage,
            ClosingMileage: odometer?.ClosingMileage,
            Kilometres: odometer?.KilometresTravelled,
            FuelLitres: row.FuelLitres,
            DailySalesTarget: workingDay ? dayTarget : null,
            Notes: row.Notes)
        {
            GrossProfit = costed?.GrossProfit,
            CostedNetAmount = costed?.Revenue,
            CostedSalesCount = costed?.CostedSales ?? 0,
            NewCustomersVisited = row.NewCustomersVisited
        };
    }

    private static VanDailyTruckSummaryDto Summarise(
        int? routeId,
        string code,
        string name,
        string? territory,
        PeriodTargets target,
        IReadOnlyCollection<VanDailyTruckDayDto> days,
        int workingDays,
        int workingDaysElapsed)
    {
        // The CCR over the days with a round, where any has one; the rest are counted, not added in.
        var planned = days.Where(day => day.PlannedCustomers is > 0).ToList();
        var withPlan = VanPlanBasis.DaysToMeasure(planned, day => day.PlanBasis);
        var withCheckIns = days.Where(day => day.CustomersVisited > 0).ToList();
        var costedDays = days.Where(day => day.GrossProfit is not null).ToList();

        return new VanDailyTruckSummaryDto(
            RouteId: routeId,
            RouteCode: code,
            RouteName: name,
            Territory: territory,
            DailySalesTarget: target.Daily,
            PeriodTarget: target.Period,
            TargetToDate: target.ToDate,
            Sales: days.Sum(day => day.Sales),
            Ecocash: days.Sum(day => day.Ecocash),
            AccountSales: days.Sum(day => day.AccountSales ?? 0m),
            SalesCount: days.Sum(day => day.SalesCount),
            DaysReported: days.Count(day => day.IsWorkingDay && day.HasActivity),
            WorkingDaysElapsed: routeId is null
                ? days.Count(day => day.IsWorkingDay)
                : workingDaysElapsed,
            CustomersVisited: days.Sum(day => day.CustomersVisited),
            ProductiveCalls: days.Sum(day => day.ProductiveCalls),
            NewCustomers: days.Sum(day => day.NewCustomers),
            PlannedCustomers: withPlan.Sum(day => day.PlannedCustomers!.Value),
            CcrCustomersVisited: withPlan.Sum(day => day.PlannedCallsMade),
            PlanBasis: withPlan.Select(day => day.PlanBasis).FirstOrDefault(),
            DaysOnWholeList: planned.Count(day => day.PlanBasis == VanPlanBasis.List),
            PcrProductiveCalls: withCheckIns.Sum(day => day.ProductiveCalls),
            PcrCallsMade: withCheckIns.Sum(day => day.CallsMade),
            Kilometres: days.Sum(day => day.Kilometres ?? 0),
            FuelLitres: days.Sum(day => day.FuelLitres ?? 0m))
        {
            GrossProfit = costedDays.Count == 0 ? null : costedDays.Sum(day => day.GrossProfit!.Value),
            CostedNetAmount = costedDays.Count == 0 ? null : costedDays.Sum(day => day.CostedNetAmount ?? 0m),
            CostedSalesCount = costedDays.Sum(day => day.CostedSalesCount)
        };
    }

    /// <summary>A truck's target over the period, over the working days so far, and per working day.</summary>
    /// <param name="Daily">
    /// Per working day: the route's daily target, or, where a month of the period has a target of its own,
    /// the period's target spread over its working days.
    /// </param>
    private sealed record PeriodTargets(decimal? Daily, decimal? Period, decimal? ToDate);

    private static PeriodTargets TargetsOf(
        RouteFacts route,
        VanRouteTargets targets,
        IReadOnlyCollection<DateTime> workingDays,
        IReadOnlyCollection<DateTime> workingDaysElapsed,
        Amounts amounts)
    {
        var period = targets.ForDays(route.Id, route.DailySalesTarget, workingDays);
        var toDate = targets.ForDays(route.Id, route.DailySalesTarget, workingDaysElapsed);

        var setByMonth = workingDays
            .Select(VanRouteTargets.MonthOf)
            .Distinct()
            .Any(month => targets.MonthTarget(route.Id, month) is not null);

        var daily = setByMonth && period is { } owed && workingDays.Count > 0
            ? decimal.Round(owed / workingDays.Count, 2)
            : route.DailySalesTarget;

        return new PeriodTargets(amounts.Typed(daily), amounts.Typed(period), amounts.Typed(toDate));
    }

    private static decimal? SumOrNull(IEnumerable<decimal?> values)
    {
        decimal? total = null;
        foreach (var value in values)
        {
            if (value is { } amount)
            {
                total = (total ?? 0m) + amount;
            }
        }

        return total;
    }

    private static int? SumOrNull(IEnumerable<int?> values)
    {
        int? total = null;
        foreach (var value in values)
        {
            if (value is { } count)
            {
                total = (total ?? 0) + count;
            }
        }

        return total;
    }

    private static IEnumerable<DateTime> Days(DateTime from, DateTime to)
    {
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            yield return day;
        }
    }

    /// <summary>Monday to Friday. The rounds do not run at the weekend, and a target is not owed for one.</summary>
    public static bool IsWorkingDay(DateTime day) =>
        day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>A sale that names no currency is a dollar sale: it is what every van document defaults to.</summary>
    private static bool IsDollars(VanSaleFact sale) =>
        string.IsNullOrWhiteSpace(sale.Currency) || string.Equals(sale.Currency.Trim(), "USD", StringComparison.OrdinalIgnoreCase);

    private sealed record RouteFacts(
        int Id,
        string Code,
        string Name,
        string? Territory,
        decimal? DailySalesTarget,
        bool IsLive);

    /// <summary>One route's day, gathered from the truck-days that ran it and the office's entry.</summary>
    private sealed class DayAccumulator
    {
        public List<VanSaleFact> Sales { get; } = [];

        public List<VanRouteDayEntity> RouteDays { get; } = [];

        public int CustomersVisited { get; private set; }

        public int ProductiveCalls { get; private set; }

        public int CallsMade { get; private set; }

        public int? Planned { get; private set; }

        public int PlannedCallsMade { get; private set; }

        /// <summary>The round where any truck on the route had one that day; the list only where none did.</summary>
        public string? PlanBasis { get; private set; }

        public int NewCustomers { get; set; }

        /// <summary>Of <see cref="NewCustomers"/>, those the truck also checked into that day.</summary>
        public int NewCustomersVisited { get; set; }

        public string? OfficeArea { get; set; }

        public decimal? FuelLitres { get; set; }

        public decimal? AccountSales { get; set; }

        public string? Notes { get; set; }

        public void Add(VanTruckDays.TruckDay truckDay)
        {
            Sales.AddRange(truckDay.Sales);
            RouteDays.AddRange(truckDay.RouteDays);
            CustomersVisited += truckDay.CheckedInto.Count;
            ProductiveCalls += truckDay.ProductiveCalls;
            CallsMade += truckDay.CallsMade;

            if (truckDay.Planned is { } planned)
            {
                Planned = (Planned ?? 0) + planned;
                PlannedCallsMade += truckDay.PlannedCallsMade;
                PlanBasis = PlanBasis == VanPlanBasis.Round ? PlanBasis : truckDay.PlanBasis;
            }
        }
    }
}
