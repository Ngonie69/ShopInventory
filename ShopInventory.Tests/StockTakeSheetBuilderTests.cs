using ShopInventory.Web.Common;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The paper sheet a stock take is counted on, printed from /stock-in-hand. By default it is a blind
/// count, so SAP's figure must not reach the paper unless asked for; a blank box has to read as "not
/// counted", so the sheet asks for a 0; and the counter needs room for what the list misses. Set
/// <c>STOCK_SHEET_OUT</c> to a folder to keep the HTML for printing with headless Chrome.
/// </summary>
public sealed class StockTakeSheetBuilderTests
{
    private static readonly DateTime ReadAtCat = new(2026, 11, 29, 10, 42, 0);
    private static readonly DateTime PrintedAtCat = new(2026, 11, 29, 10, 43, 0);

    private static readonly StockInHandRow[] Rows =
    [
        new("CHE011", "Cheddar Mild 250g", "EA", 120m, 120m, 20m),
        new("BUT025", "Butter Salted 500g", "EA", 48m, 48m, 6m),
        new("CHE012", "Cheddar Mature 250g", "EA", 0m, 0m, 0m),
        new("CHE043", "Mozzarella Bulk", "KG", 12.5m, 12.5m, 0m),
        new("CHE021", "Halloumi 250g", null, -3m, -3m, 0m)
    ];

    [Fact]
    public void A_blind_sheet_lists_every_item_without_SAPs_quantity()
    {
        var html = Build(new StockTakeSheetOptions(), "blind");

        Assert.Contains("Kefalos Shop", html);
        Assert.Contains("Warehouse KEFSHOP", html);
        Assert.Contains("Stock take — KEFSHOP", html);
        Assert.Contains("Blind count", html);
        Assert.Contains("5 items · every item the warehouse carries, by name", html);
        foreach (var row in Rows)
            Assert.Contains($"<td class=\"mod-code\">{row.Code}</td>", html);

        Assert.DoesNotContain(">System<", html);
        Assert.DoesNotContain("Stock as at", html);
        Assert.DoesNotContain(">120<", html);
        Assert.DoesNotContain(">12.5<", html);
    }

    [Fact]
    public void Showing_SAPs_quantity_adds_the_column_and_when_it_was_read()
    {
        var html = Build(new StockTakeSheetOptions(ShowSystemQuantity: true), "system");

        Assert.Contains(">System<", html);
        Assert.Contains("System quantities shown", html);
        Assert.Contains("Stock as at <span class=\"mod-date\">29 Nov 2026 10:42 CAT</span>", html);
        Assert.Contains("<td class=\"mod-r mod-dim\">120</td>", html);
        Assert.Contains("<td class=\"mod-r mod-dim\">12.5</td>", html);
        Assert.Contains("<td class=\"mod-r mod-dim\">−3</td>", html);
        Assert.Contains("not what the System column says", html);
        Assert.DoesNotContain("Blind count", html);
    }

    [Fact]
    public void Items_are_listed_by_name_unless_asked_for_by_code()
    {
        Assert.Equal(
            ["BUT025", "CHE012", "CHE011", "CHE021", "CHE043"],
            StockTakeSheetBuilder.Select(Rows, new StockTakeSheetOptions()).Select(row => row.Code));

        Assert.Equal(
            ["BUT025", "CHE011", "CHE012", "CHE021", "CHE043"],
            StockTakeSheetBuilder.Select(Rows, new StockTakeSheetOptions(OrderByCode: true)).Select(row => row.Code));
    }

    [Fact]
    public void On_hand_only_leaves_out_items_SAP_holds_none_of()
    {
        var selected = StockTakeSheetBuilder.Select(Rows, new StockTakeSheetOptions(OnHandOnly: true));

        Assert.Equal(["BUT025", "CHE011", "CHE043"], selected.Select(row => row.Code));

        var html = Build(new StockTakeSheetOptions(OnHandOnly: true), "on-hand");
        Assert.Contains("3 items · items on hand, by name", html);
        Assert.DoesNotContain("CHE012", html);
        Assert.DoesNotContain("CHE021", html);
    }

    [Fact]
    public void Every_line_gets_an_empty_count_box_and_the_sheet_asks_for_a_zero()
    {
        var html = Build(new StockTakeSheetOptions(), "boxes");

        var boxes = CountOf(html, "<td class=\"sts-count\"><div class=\"sts-box\"></div></td>");
        Assert.Equal(Rows.Length + StockTakeSheetBuilder.SpareRows, boxes);
        Assert.Contains("Write 0 where there is none — a blank box means the line was not counted.", html);
    }

    [Fact]
    public void Spare_rows_carry_on_the_numbering_and_the_sheet_ends_in_two_signatures()
    {
        var html = Build(new StockTakeSheetOptions(), "spare");

        Assert.Contains("Found but not listed", html);
        Assert.Contains($"<td class=\"mod-idx\">{Rows.Length + 1}</td><td></td>", html);
        Assert.Contains($"<td class=\"mod-idx\">{Rows.Length + StockTakeSheetBuilder.SpareRows}</td><td></td>", html);
        Assert.Contains("Counted by", html);
        Assert.Contains("Checked by", html);
    }

    [Fact]
    public void A_missing_unit_reads_as_a_dash()
    {
        var html = Build(new StockTakeSheetOptions(), "no-uom");

        Assert.Contains("<td class=\"mod-unit\"><span class=\"mod-none\">—</span></td>", html);
    }

    [Fact]
    public void An_empty_warehouse_says_so_rather_than_printing_a_bare_table()
    {
        var html = StockTakeSheetBuilder.Build("KEFVAN10", "", [], new StockTakeSheetOptions(), ReadAtCat, PrintedAtCat);

        Assert.Contains("No items to list", html);
        Assert.Contains("<h1 class=\"mod-h1\">KEFVAN10</h1>", html);   // no name falls back to the code
        Assert.Contains("0 items", html);
    }

    [Fact]
    public void Names_from_SAP_are_escaped()
    {
        StockInHandRow[] rows = [new("X<1>", "<script>alert(1)</script> & co", "EA", 1m, 1m, 0m)];

        var html = StockTakeSheetBuilder.Build("KEF&SHOP", "Shop <b>", rows, new StockTakeSheetOptions(), ReadAtCat, PrintedAtCat);

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; co", html);
        Assert.Contains("X&lt;1&gt;", html);
        Assert.Contains("Shop &lt;b&gt;", html);
        Assert.Contains("KEF&amp;SHOP", html);
    }

    private static string Build(StockTakeSheetOptions options, string name)
    {
        var html = StockTakeSheetBuilder.Build("KEFSHOP", "Kefalos Shop", Rows, options, ReadAtCat, PrintedAtCat);

        if (Environment.GetEnvironmentVariable("STOCK_SHEET_OUT") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"stock-sheet-{name}.html"), html);
        }

        return html;
    }

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0; at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
