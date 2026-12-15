using System.Text.Json;
using ShopInventory.Web.Features.SalesTracker;
using Api = ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

namespace ShopInventory.Tests;

/// <summary>
/// The tracker tab's page: the report crossing from the API to the portal's hand-mirrored copy, and what
/// the page draws from it — the bands, the day-by-day chart and the line that sums the month up. The
/// figures are the group's real 9 December 2026 headline.
/// </summary>
public class SalesTrackerViewTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    private static readonly DateTime December = new(2026, 12, 1);
    private static readonly DateTime Wednesday = new(2026, 12, 9);

    // The group's sales on 1–9 December, and its target each day: lower on Sunday the 6th, when the 26-day shops close.
    private static readonly decimal[] Sales = [12480.30m, 11902.15m, 12215.60m, 13640.85m, 14920.40m, 6812.25m, 11488.70m, 12856.37m, 11617.04m];
    private const decimal FullDay = 15963.02m;
    private const decimal Sunday = 9392.24m;

    // ── Crossing the wire ──────────────────────────────────────────────────────────────────

    [Fact]
    public void A_populated_report_crosses_the_wire_intact()
    {
        var mirrored = RoundTrip(ApiReport(withTargets: true));

        Assert.Equal(Wednesday, mirrored.AsOf);
        Assert.False(mirrored.IsFinal);
        Assert.Equal(31, mirrored.DaysInMonth);

        var shop = Assert.Single(mirrored.Shops);
        Assert.Equal("KEFSHOP", shop.Code);
        Assert.Equal(26, shop.TargetDays);
        Assert.Equal(4825.55m, shop.DailyTarget);
        Assert.Equal(51.1m, shop.Day.AchievedPercent);
        Assert.Equal(-8117.27m, shop.MonthToDate.Variance);
        Assert.Equal(5276.51m, shop.RequiredPerTradingDay);

        Assert.Equal(107933.66m, mirrored.GrandTotal.MonthToDate.Actual);
        Assert.Equal(9, mirrored.GrandTotal.Days.Count);
        Assert.False(mirrored.GrandTotal.Days[5].IsTradingDay);

        var centre = mirrored.Productivity[0];
        Assert.Equal(41, centre.VendorsOnDay);
        Assert.Equal(69.42m, centre.AveragePerVendorOnDay);
        Assert.Equal("Vendor One", Assert.Single(centre.Vendors).Name);
        Assert.Equal((44, 380, 6), (centre.InvoicesOnDay, centre.InvoicesToDate, centre.VendorTargetDays));
        Assert.Equal(44, Assert.Single(centre.Days).Invoices);

        Assert.Equal("ICS024", mirrored.ProductLines.Products[0].ItemCode);
        Assert.Equal(118m, mirrored.ProductLines.Total.Cells[0].MonthUnits);
        Assert.Equal(90m, mirrored.ProductLines.ShopsTotal.MonthUnits);
        Assert.Equal(310m, mirrored.ProductLines.MonthUnitsTarget);
        Assert.Equal(90m, Assert.Single(mirrored.ProductLines.Days).CumulativeTarget);
        Assert.Equal("ZWG", Assert.Single(mirrored.OtherCurrencies).Currency);

        Assert.Equal(80m, mirrored.TopProducts.CoveragePercent);
        var ranking = Assert.Single(mirrored.TopProducts.Rankings);
        Assert.Equal("All shops", ranking.Label);
        Assert.Equal(212, ranking.ProductCount);
        var best = Assert.Single(ranking.Products);
        Assert.Equal((1, "CHD-1000", 4210.50m, 31.4m), (best.Rank, best.ItemCode, best.MonthValueExclVat, best.SharePercent));
    }

    /// <summary>Every nullable the API sends as null without targets, read as null rather than breaking the page.</summary>
    [Fact]
    public void A_month_without_targets_reads_its_nulls_as_nulls()
    {
        var mirrored = RoundTrip(ApiReport(withTargets: false));

        Assert.False(mirrored.HasTargets);
        var shop = Assert.Single(mirrored.Shops);
        Assert.Null(shop.TargetInclVat);
        Assert.Null(shop.TargetDays);
        Assert.Null(shop.Day.Target);
        Assert.Null(shop.MonthToDate.AchievedPercent);
        Assert.Null(shop.RequiredPerTradingDay);
        Assert.All(mirrored.GrandTotal.Days, day => Assert.Null(day.CumulativeVariance));
        Assert.Null(mirrored.Productivity[0].RequiredPerVendorOnDay);
    }

    // ── Bands ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(100.0, "str-good")]
    [InlineData(126.4, "str-good")]
    [InlineData(99.9, "str-warn")]
    [InlineData(90.0, "str-warn")]
    [InlineData(89.9, "str-bad")]
    [InlineData(51.1, "str-bad")]
    public void A_percentage_is_banded_as_the_email_bands_it(double percent, string tone) =>
        Assert.Equal(tone, SalesTrackerView.Tone((decimal)percent));

    [Fact]
    public void A_figure_without_a_target_has_no_band_and_a_bar_never_overflows()
    {
        Assert.Null(SalesTrackerView.Tone(null));
        Assert.Null(SalesTrackerView.ToneAgainst(69.42m, null));
        Assert.Equal("str-bad", SalesTrackerView.ToneAgainst(69.42m, 78.05m));
        Assert.Equal("str-warn", SalesTrackerView.ToneAgainst(72.00m, 78.05m));

        Assert.Equal("100%", SalesTrackerView.Width(126.4m));
        Assert.Equal("0%", SalesTrackerView.Width(-3m));
        Assert.Equal("0%", SalesTrackerView.Width(null));
        Assert.Equal("23.37%", SalesTrackerView.Width(23.3727m));
    }

    // ── The chart ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_chart_has_a_column_for_every_day_and_only_the_days_gone_by_carry_figures()
    {
        var chart = SalesTrackerView.Chart(RoundTrip(ApiReport(withTargets: true)));

        Assert.Equal(31, chart.Days.Count);
        Assert.Equal(16000m, chart.Top);
        Assert.Equal("$16k", chart.TopLabel);
        Assert.Equal("$8k", chart.MiddleLabel);

        var ninth = chart.Days[8];
        Assert.True(ninth.IsAsOf);
        Assert.Equal(11617.04m, ninth.Actual);
        Assert.Equal(11617.04m / 16000m * 100m, ninth.BarPercent);

        // The Sunday's target sits lower than a full day's.
        Assert.True(chart.Days[5].TickPercent < chart.Days[4].TickPercent);

        Assert.All(chart.Days.Skip(9), day =>
        {
            Assert.True(day.IsAhead);
            Assert.Null(day.BarPercent);
            Assert.Null(day.TickPercent);
        });
        Assert.Equal(new DateTime(2026, 12, 31), chart.Days[^1].Date);
    }

    [Theory]
    [InlineData(15963.02, 16000)]
    [InlineData(14920.40, 15000)]
    [InlineData(101, 120)]
    [InlineData(2000, 2000)]
    [InlineData(0, 1000)]
    public void The_chart_tops_out_at_a_round_figure_just_above_the_best_day(double peak, double top) =>
        Assert.Equal((decimal)top, SalesTrackerView.NiceCeiling((decimal)peak));

    // ── The month in a line ────────────────────────────────────────────────────────────────

    [Fact]
    public void The_story_says_how_many_days_made_target_and_how_the_shortfall_moved()
    {
        var story = SalesTrackerView.Story(RoundTrip(ApiReport(withTargets: true)));

        Assert.Equal(
            "Under target every day so far. The shortfall to date has grown from $3,482.72 on the 1st to $29,162.74. "
            + "A lower tick is a day some outlets do not trade.",
            story);
    }

    [Fact]
    public void A_month_without_targets_has_no_story()
    {
        Assert.Null(SalesTrackerView.Story(RoundTrip(ApiReport(withTargets: false))));
    }

    [Fact]
    public void The_flavour_names_drop_the_words_they_share()
    {
        var (prefix, names) = SalesTrackerView.ShortNames(["5 Litre Shamiso Vanilla", "5 Litre Shamiso Blueberry"]);

        Assert.Equal("5 Litre Shamiso", prefix);
        Assert.Equal(new[] { "Vanilla", "Blueberry" }, names);

        var (alone, kept) = SalesTrackerView.ShortNames(["Vanilla"]);
        Assert.Equal(string.Empty, alone);
        Assert.Equal(new[] { "Vanilla" }, kept);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private static SalesTrackerReport RoundTrip(Api.SalesTrackerReport report)
    {
        var json = JsonSerializer.Serialize(report, Wire);
        var mirrored = JsonSerializer.Deserialize<SalesTrackerReport>(json, Wire);

        Assert.NotNull(mirrored);
        return mirrored;
    }

    /// <summary>The group's month to 9 December, with Kefalos Factory Shop as its one shop, with or without targets.</summary>
    private static Api.SalesTrackerReport ApiReport(bool withTargets)
    {
        var days = new List<Api.SalesTrackerDay>();
        decimal running = 0m, owed = 0m;
        for (var index = 0; index < Sales.Length; index++)
        {
            var date = December.AddDays(index);
            var target = date.DayOfWeek == DayOfWeek.Sunday ? Sunday : FullDay;
            running += Sales[index];
            owed += target;
            days.Add(new Api.SalesTrackerDay(
                date,
                date.DayOfWeek != DayOfWeek.Sunday,
                withTargets ? target : null,
                Sales[index],
                withTargets ? owed : null,
                running,
                withTargets ? running - owed : null,
                withTargets ? decimal.Round(running / owed * 100m, 1) : null));
        }

        var shop = new Api.SalesTrackerOutlet(
            "shops", "KEFSHOP", "Kefalos Factory Shop", withTargets,
            withTargets ? 58.7m : null, withTargets ? 108627.10m : null, withTargets ? 125464.30m : null, withTargets ? 26 : null,
            withTargets ? 4825.55m : null, 26, 8, 18,
            new Api.SalesTrackerFigures(withTargets ? 4825.55m : null, 2468.20m, withTargets ? -2357.35m : null, withTargets ? 51.1m : null),
            new Api.SalesTrackerFigures(withTargets ? 38604.37m : null, 30487.10m, withTargets ? -8117.27m : null, withTargets ? 79.0m : null),
            withTargets ? 24.3m : null, withTargets ? 94977.20m : null, withTargets ? 5276.51m : null, 99083.08m,
            days);

        var total = shop with
        {
            Business = "total",
            Code = string.Empty,
            Label = "All outlets",
            TradingDaysInMonth = 31,
            TradingDaysElapsed = 9,
            TradingDaysRemaining = 22,
            MonthToDate = new Api.SalesTrackerFigures(withTargets ? days[^1].CumulativeTarget : null, running, withTargets ? days[^1].CumulativeVariance : null, withTargets ? 78.7m : null)
        };

        return new Api.SalesTrackerReport(
            December, Wednesday, 31, false, withTargets,
            [shop], [], shop, total with { Business = "vending" }, total,
            [
                new Api.SalesTrackerVendingProductivity("COR006", "Cortina Graniteside Vending", 74, 41, 2846.40m, 69.42m,
                    withTargets ? 78.05m : null, 352, 9, 39.1m, 22412.80m, 63.67m, withTargets ? 81.84m : null, withTargets ? 89.27m : null,
                    [new Api.SalesTrackerVendor("V001", "Vendor One", 9, 812.40m, 90.27m, 101.00m)],
                    withTargets ? 34.5m : null, 44, 380, 6,
                    [new Api.SalesTrackerVendingDay(Wednesday, 41, 44, 2846.40m, 69.42m, 352, 22412.80m, 63.67m)])
            ],
            new Api.SalesTrackerProductLines(
                "Shamiso new flavours",
                [new Api.SalesTrackerProduct("ICS024", "5 Litre Shamiso Vanilla")],
                [],
                new Api.SalesTrackerProductOutlet("total", string.Empty, "All outlets",
                    [new Api.SalesTrackerProductCell("ICS024", 14m, 118m, 3540.00m)], 14m, 118m, 3540.00m),
                new Api.SalesTrackerProductOutlet("shops", string.Empty, "Total shops",
                    [new Api.SalesTrackerProductCell("ICS024", 10m, 90m, 2700.00m)], 10m, 90m, 2700.00m),
                withTargets ? 310m : null,
                [new Api.SalesTrackerUnitsDay(Wednesday, withTargets ? 10m : null, 10m, withTargets ? 90m : null, 90m)]),
            [new Api.SalesTrackerCurrencyAmount("Kefalos Factory Shop", "ZWG", 1250.00m)],
            new Api.SalesTrackerTopProducts(80m,
            [
                new Api.SalesTrackerProductRanking("shops", string.Empty, "All shops",
                    [new Api.SalesTrackerRankedProduct(1, "CHD-1000", "Mature cheddar 1 kg", 12m, 150.00m, 337m, 4210.50m, 31.4m, 31.4m)],
                    212, 640m, 2137.13m, 9120m, 13409.20m)
            ]),
            new DateTime(2026, 12, 9, 15, 30, 0, DateTimeKind.Utc));
    }
}
