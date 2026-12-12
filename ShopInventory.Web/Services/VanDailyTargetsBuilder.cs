using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// Builds the daily targets email's figures out of the month's truck report (read before VAT), for one day.
/// </summary>
/// <remarks>
/// <para>
/// The day's PCR and CCR are measured as the management report measures any set of truck-days
/// (<see cref="VanManagementReportBuilder.Calls"/>), so a truck's rates here are its daily card's.
/// </para>
/// <para>
/// The target to date is each day's own target added up from the first of the month to the day. The truck
/// report lists a live truck on every working day so far, with that day's target, so a truck that did not go
/// out still owes the day, as it does on the management report. Days after the one carried are left out even
/// when the report has them: an email sent mid-morning must not count the morning's first sales.
/// </para>
/// </remarks>
public static class VanDailyTargetsBuilder
{
    public static VanDailyTargetsReport Build(VanDailyTruckReportResponse truck, DateTime day)
    {
        var date = day.Date;
        var first = new DateTime(date.Year, date.Month, 1);
        var toDay = truck.Days
            .Where(row => row.TradingDate.Date >= first && row.TradingDate.Date <= date)
            .ToList();
        var onDay = toDay.Where(row => row.TradingDate.Date == date).ToList();

        var trucks = truck.Trucks
            .Select(summary =>
            {
                var mine = toDay.Where(row => row.RouteId == summary.RouteId).ToList();
                var today = mine.Where(row => row.TradingDate.Date == date).ToList();
                var closedLate = today.Any(row => row.ReturnedLate);

                return new VanDailyTargetsLine(
                    summary.RouteName,
                    today.Any(row => row.HasActivity),
                    VanManagementReportBuilder.Calls(today),
                    SumOrNull(today.Select(row => row.DailySalesTarget)),
                    today.Sum(row => row.Sales),
                    SumOrNull(mine.Select(row => row.DailySalesTarget)),
                    mine.Sum(row => row.Sales),
                    summary.PeriodTarget,
                    SumOrNull(today.Select(row => row.Kilometres)))
                {
                    RouteId = summary.RouteId,
                    CheckOut = today.Select(row => row.TimeOut).Where(time => time.HasValue).Min(),
                    // As the workbook does: a day closed on a later date has no time back to show.
                    CheckIn = closedLate ? null : today.Select(row => row.TimeIn).Where(time => time.HasValue).Max(),
                    ClosedLate = closedLate,
                    MileageNeedsReview = today.Any(row => row.MileageNeedsReview),
                    RouteCustomers = summary.CustomerCount,
                    CustomersVisited = today.Sum(row => row.ExistingCustomersVisited),
                    NewCustomers = today.Sum(row => row.NewCustomers)
                };
            })
            .OrderByDescending(line => line.Sales)
            .ThenByDescending(line => line.Reported)
            .ThenBy(line => line.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fleet = new VanDailyTargetsLine(
            "All trucks",
            onDay.Any(row => row.HasActivity),
            VanManagementReportBuilder.Calls(onDay),
            SumOrNull(trucks.Select(line => line.DailyTarget)),
            onDay.Sum(row => row.Sales),
            SumOrNull(trucks.Select(line => line.TargetToDate)),
            toDay.Sum(row => row.Sales),
            truck.Total.PeriodTarget,
            SumOrNull(trucks.Select(line => line.Kilometres)))
        {
            // Added up from the trucks, so the All trucks row is the sum of the column above it.
            RouteCustomers = SumOrNull(trucks.Select(line => line.RouteCustomers)),
            CustomersVisited = trucks.Sum(line => line.CustomersVisited),
            NewCustomers = trucks.Sum(line => line.NewCustomers)
        };

        var workingDays = Enumerable.Range(0, (date - first).Days + 1)
            .Select(offset => first.AddDays(offset))
            .Count(candidate => candidate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));

        return new VanDailyTargetsReport(
            date,
            trucks,
            fleet,
            trucks.Count(line => line.Reported),
            workingDays,
            truck.TargetVatRate ?? VanManagementReport.TargetVatRate);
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
            if (value is { } amount)
            {
                total = (total ?? 0) + amount;
            }
        }

        return total;
    }
}
