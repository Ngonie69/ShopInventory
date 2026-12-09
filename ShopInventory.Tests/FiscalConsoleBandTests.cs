using ShopInventory.Web.Components;
using ShopInventory.Web.Services;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// The fiscalisation console's band: the platform's own devices, and what they report.
/// </summary>
/// <remarks>
/// After the cut-over on 2026-09-30 the band still named the old REVMax device above every tab, which read
/// as though it were still the live path. Since REVMax was removed (2026-12-08) the band only ever shows
/// the platform; these pin what it says about the platform's devices, and that a device list it could not
/// read is never drawn as no devices.
/// </remarks>
public sealed class FiscalConsoleBandTests
{
    private static readonly DateTime Now = new(2026, 9, 30, 14, 0, 0, DateTimeKind.Local);

    [Fact]
    public void The_band_names_the_platform_devices()
    {
        var band = FiscalConsoleBand.Build(
            PlatformFleet(),
            devicesPending: false,
            Days(),
            Now);

        Assert.Equal(
            new[] { "Receipts this fiscal day", "Devices answering", "Fiscal days", "Last receipt" },
            band.Facts.Select(fact => fact.Label));

        Assert.NotNull(band.Device);
        Assert.Equal("Platform devices 46668, 46669, 46670", band.Device!.Name);
        Assert.True(band.Device.LinksToDevices);
    }

    [Fact]
    public void The_figures_are_the_platform_devices_own()
    {
        var band = FiscalConsoleBand.Build(
            PlatformFleet(),
            devicesPending: false,
            Days(),
            Now);

        // The counters of the open days only: 46670's day is closed, and its counter belongs to a day
        // that is over.
        var receipts = Fact(band, "Receipts this fiscal day");
        Assert.Equal("17", receipts.Value);
        Assert.Equal("across 2 open days", receipts.Note);

        var answering = Fact(band, "Devices answering");
        Assert.Equal("3 of 3", answering.Value);
        Assert.Equal("3 Online", answering.Note);

        // The latest receipt on any device, in the device's own clock and not converted.
        var last = Fact(band, "Last receipt");
        Assert.Equal("13:42", last.Value);
        Assert.Equal($"today, {Now:dd MMM} · device 46669", last.Note);

        Assert.Equal("2 of 3 days open", band.Device!.Status);
        Assert.Equal("warn", band.Device.Family);
    }

    [Fact]
    public void Every_platform_day_open_is_good()
    {
        var fleet = PlatformFleet();
        fleet[2].FiscalDayStatus = "FiscalDayOpened";

        var band = FiscalConsoleBand.Build(fleet, false, Days(), Now);

        Assert.Equal("3 days open", band.Device!.Status);
        Assert.Equal("good", band.Device.Family);
    }

    [Fact]
    public void A_broken_chain_outranks_everything_on_the_device_line()
    {
        var fleet = PlatformFleet();
        fleet[1].ChainBroken = true;
        fleet[2].Reachable = false;

        var band = FiscalConsoleBand.Build(fleet, false, Days(), Now);

        Assert.Equal("Chain broken", band.Device!.Status);
        Assert.Equal("bad", band.Device.Family);
    }

    [Fact]
    public void A_silent_device_is_counted_not_dropped()
    {
        var fleet = PlatformFleet();
        fleet[0].Reachable = false;

        var band = FiscalConsoleBand.Build(fleet, false, Days(), Now);

        Assert.Equal("2 of 3", Fact(band, "Devices answering").Value);
        Assert.Equal("1 not answering", band.Device!.Status);
        Assert.Equal("warn", band.Device.Family);
    }

    [Fact]
    public void An_unread_device_list_is_not_reported_as_no_devices()
    {
        var failed = FiscalConsoleBand.Build(null, devicesPending: false, Days(), Now);

        Assert.Equal("device list not read", Fact(failed, "Devices answering").Note);
        Assert.Null(failed.Device);

        var reading = FiscalConsoleBand.Build(null, devicesPending: true, Days(), Now);

        Assert.Equal("reading the platform…", Fact(reading, "Devices answering").Note);
    }

    [Fact]
    public void A_list_read_earlier_stays_on_the_band_while_a_refresh_runs()
    {
        var band = FiscalConsoleBand.Build(PlatformFleet(), devicesPending: true, Days(), Now);

        Assert.Equal("3 of 3", Fact(band, "Devices answering").Value);
    }

    [Fact]
    public void The_fiscal_day_figure_counts_the_days_not_submitted()
    {
        var band = FiscalConsoleBand.Build(PlatformFleet(), false, Days(), Now);

        Assert.Equal(
            new FiscalBandFact("Fiscal days", 6.ToString("N0"), "2 not submitted"),
            Fact(band, "Fiscal days"));
    }

    [Fact]
    public void No_tracked_day_is_not_read_as_every_day_submitted()
    {
        // The table holds only handset-signed days. With every device Online it stays empty, and "0 · all
        // submitted" read as a clean bill for days this system never saw.
        var band = FiscalConsoleBand.Build(
            PlatformFleet(), false,
            new FiscalDayStateListResponse { TotalCount = 0, OutstandingCount = 0 }, Now);

        Assert.Equal("none signed by a handset", Fact(band, "Fiscal days").Note);
    }

    private static FiscalBandFact Fact(FiscalConsoleBandView band, string label) =>
        Assert.Single(band.Facts, fact => fact.Label == label);

    /// <summary>The three platform devices, all Online; 46670's day is closed.</summary>
    private static List<FiscalConsoleDeviceResponse> PlatformFleet() =>
    [
        new()
        {
            DeviceId = 46668,
            Reachable = true,
            SerialNumber = "PLAT-46668",
            BranchName = "Head Office",
            OperatingMode = "Online",
            FiscalDayNo = 3,
            FiscalDayStatus = "FiscalDayOpened",
            LastReceiptCounter = 12,
            LastReceiptDate = new DateTime(2026, 9, 30, 11, 5, 0)
        },
        new()
        {
            DeviceId = 46669,
            Reachable = true,
            SerialNumber = "PLAT-46669",
            BranchName = "Head Office",
            OperatingMode = "Online",
            FiscalDayNo = 2,
            FiscalDayStatus = "FiscalDayOpened",
            LastReceiptCounter = 5,
            LastReceiptDate = new DateTime(2026, 9, 30, 13, 42, 0)
        },
        new()
        {
            DeviceId = 46670,
            Reachable = true,
            SerialNumber = "PLAT-46670",
            BranchName = "Head Office",
            OperatingMode = "Online",
            FiscalDayNo = 1,
            FiscalDayStatus = "FiscalDayClosed",
            LastReceiptCounter = 40,
            LastReceiptDate = new DateTime(2026, 9, 29, 17, 0, 0)
        }
    ];

    private static FiscalDayStateListResponse Days() => new()
    {
        TotalCount = 6,
        OutstandingCount = 2,
        NeedsAttentionCount = 0
    };
}
