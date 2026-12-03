using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The return slip printed for a breakage report once SAP has moved it into returns. It travels with
/// the stock, so it has to name the SAP transfer, carry the office's count beside the rep's, and never
/// pass off a line nobody counted as zero. Set <c>BREAKAGE_SLIP_OUT</c> to a folder to keep the HTML
/// for printing with headless Chrome.
/// </summary>
public sealed class MarketBreakageDocumentBuilderTests
{
    private static readonly DateTime PrintedAtCat = new(2026, 10, 6, 9, 30, 0);

    [Fact]
    public void A_transferred_report_names_its_SAP_transfer_and_both_warehouses()
    {
        var html = Build(Transferred(), "transferred");

        Assert.Contains("Report #3", html);
        Assert.Contains("Transferred", html);
        Assert.Contains("VAN002 → RET-01", html);
        Assert.Contains("10457", html);   // SAP DocNum
        Assert.Contains("88213", html);   // SAP DocEntry
        Assert.Contains("Moved to returns", html);
        Assert.Contains("mod-stat-value mod-num\">164<", html);
        Assert.Contains("Received into RET-01 by", html);
    }

    [Fact]
    public void A_short_count_shows_on_its_line_and_in_the_totals()
    {
        var html = Build(Transferred(), "short");

        Assert.Contains("−2 short", html);
        Assert.Contains("Matches", html);
    }

    [Fact]
    public void An_uncounted_line_reads_not_counted_rather_than_zero()
    {
        var report = Transferred();
        report.Status = MarketBreakageStatus.Pending;
        report.SapDocNum = null;
        report.SapDocEntry = null;
        report.TransferredAtUtc = null;
        foreach (var line in report.Lines)
            line.ConfirmedQuantity = null;

        var html = Build(report, "uncounted");

        Assert.Contains("Not counted", html);
        Assert.Contains("Not posted", html);
        Assert.Contains("Units counted", html);
        Assert.DoesNotContain("Moved to returns", html);
    }

    [Fact]
    public void A_transferred_report_is_not_a_draft()
    {
        var html = Build(Transferred(), "not-draft");

        Assert.DoesNotContain("<span>DRAFT</span>", html);
        Assert.DoesNotContain("— Draft", html);
        Assert.Contains("Internal — market breakage return", html);
    }

    [Theory]
    [InlineData(MarketBreakageStatus.Pending)]
    [InlineData(MarketBreakageStatus.TransferFailed)]
    [InlineData(MarketBreakageStatus.Transferring)]
    public void An_undecided_report_prints_stamped_draft(string status)
    {
        var html = Build(Pending(status), $"draft-{status}");

        Assert.Contains("<div class=\"mod-watermark mbd-watermark-draft\" aria-hidden=\"true\"><span>DRAFT</span></div>", html);
        Assert.Contains("Breakage Report #3 — Draft", html);
        Assert.Contains("Draft — not yet confirmed or rejected", html);
    }

    [Fact]
    public void A_rejected_report_is_not_a_draft()
    {
        var report = Pending(MarketBreakageStatus.Rejected);

        var html = Build(report, "rejected");

        Assert.DoesNotContain("<span>DRAFT</span>", html);
    }

    [Fact]
    public void A_draft_carries_the_counts_typed_so_far()
    {
        var html = Build(Pending(MarketBreakageStatus.Pending), "draft-counts", new Dictionary<int, decimal> { [1] = 147 });

        Assert.Contains("−3 short", html);                         // line 1: 147 of 150
        Assert.Contains("mod-stat-value mod-num\">147<", html);    // units counted so far
        Assert.Contains("Not counted", html);                      // line 2 untouched
        Assert.DoesNotContain("−19 short", html);                  // no total difference until every line is counted
    }

    [Fact]
    public void Typed_counts_never_override_a_decided_report()
    {
        var html = Build(Transferred(), "decided-counts", new Dictionary<int, decimal> { [1] = 1 });

        Assert.Contains("mod-stat-value mod-num\">164<", html);
        Assert.DoesNotContain("−149 short", html);
    }

    [Fact]
    public void Text_the_rep_typed_is_escaped()
    {
        var report = Transferred();
        report.Remarks = "<script>alert(1)</script> & two torn";

        var html = Build(report, "escaped");

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; two torn", html);
    }

    [Fact]
    public void A_draft_prints_the_products_the_office_added_with_nothing_reported()
    {
        var added = new MarketBreakageLineDto
        {
            Id = -1, LineNum = 2, ItemCode = "YOG160", ItemDescription = "Banana Scoop 150g",
            Reason = "Damaged", ReportedQuantity = 0, AddedByName = string.Empty
        };

        var html = MarketBreakageDocumentBuilder.Build(
            Pending(MarketBreakageStatus.Pending), PrintedAtCat,
            new Dictionary<int, decimal> { [1] = 150, [2] = 16, [-1] = 4 }, [added]);

        Assert.Contains("YOG160", html);
        Assert.Contains("added by the office", html);
        Assert.Contains("+4 over", html);                          // the whole count: 170 against 166 reported
        Assert.Contains("mod-stat-value mod-num\">170<", html);
    }

    [Fact]
    public void A_decided_report_prints_who_added_a_line_and_ignores_unsent_ones()
    {
        var report = Transferred();
        report.Lines.Add(new MarketBreakageLineDto
        {
            Id = 3, LineNum = 2, ItemCode = "YOG160", ReportedQuantity = 0, ConfirmedQuantity = 4, AddedByName = "Tendai Moyo"
        });
        var unsent = new MarketBreakageLineDto { Id = -1, LineNum = 3, ItemCode = "MILK500", AddedByName = string.Empty };

        var html = MarketBreakageDocumentBuilder.Build(report, PrintedAtCat, null, [unsent]);

        Assert.Contains("added by Tendai Moyo", html);
        Assert.DoesNotContain("MILK500", html);
    }

    private static string Build(MarketBreakageDetailDto report, string name, IReadOnlyDictionary<int, decimal>? draftCounts = null)
    {
        var html = MarketBreakageDocumentBuilder.Build(report, PrintedAtCat, draftCounts);

        if (Environment.GetEnvironmentVariable("BREAKAGE_SLIP_OUT") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"breakage-slip-{name}.html"), html);
        }

        return html;
    }

    private static MarketBreakageDetailDto Pending(string status)
    {
        var report = Transferred();
        report.Status = status;
        report.DecidedByName = null;
        report.DecidedAtUtc = null;
        report.DecisionRemarks = null;
        report.SapDocNum = null;
        report.SapDocEntry = null;
        report.TransferredAtUtc = null;
        foreach (var line in report.Lines)
            line.ConfirmedQuantity = null;
        return report;
    }

    private static MarketBreakageDetailDto Transferred() => new()
    {
        Id = 3,
        Status = MarketBreakageStatus.Transferred,
        ReportedByName = "Learnmore Zogara",
        VanWarehouseCode = "VAN002",
        CardCode = "CS00412",
        CardName = "OK Mart Borrowdale",
        Remarks = "Cooler failed on the Borrowdale run, tubs soft on arrival.",
        CapturedAtUtc = new DateTime(2026, 9, 27, 6, 48, 0, DateTimeKind.Utc),
        DecidedByName = "Tendai Moyo",
        DecidedAtUtc = new DateTime(2026, 10, 6, 7, 12, 0, DateTimeKind.Utc),
        DecisionRemarks = "Two packs were resealable and went back to the van.",
        ReturnsWarehouseCode = "RET-01",
        SapDocEntry = 88213,
        SapDocNum = 10457,
        TransferredAtUtc = new DateTime(2026, 10, 6, 7, 12, 30, DateTimeKind.Utc),
        Lines =
        [
            new() { Id = 1, LineNum = 0, ItemCode = "YOG144", ItemDescription = "6 Pack Vanilla Dairy Scoop Snack", Reason = "Damaged", ReportedQuantity = 150, ConfirmedQuantity = 148 },
            new() { Id = 2, LineNum = 1, ItemCode = "CHS020", ItemDescription = "Gouda Wedge 200g", Reason = "Expired", ReportedQuantity = 16, ConfirmedQuantity = 16 }
        ]
    };
}
