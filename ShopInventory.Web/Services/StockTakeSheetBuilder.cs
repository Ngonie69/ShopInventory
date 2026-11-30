using ShopInventory.Web.Common;
using System.Globalization;
using System.Net;
using System.Text;

namespace ShopInventory.Web.Services;

/// <summary>What goes on a stock take sheet, chosen on /stock-in-hand before it prints.</summary>
/// <param name="OnHandOnly">Leave out items SAP holds none of. Off by default: an item at zero is still
/// worth looking for, since stock nobody booked in is exactly what a count should find.</param>
/// <param name="OrderByCode">List by item code rather than by name.</param>
/// <param name="ShowSystemQuantity">Print SAP's on-hand figure beside each line. Off by default, which
/// makes the sheet a blind count: the counter writes what is on the shelf, not what SAP expects.</param>
public sealed record StockTakeSheetOptions(
    bool OnHandOnly = false,
    bool OrderByCode = false,
    bool ShowSystemQuantity = false);

/// <summary>
/// Builds the paper sheet a stock take is counted on: one warehouse's items with an empty Counted box
/// beside each, a few spare rows for what turns up unlisted, and the counter's and checker's signatures.
/// </summary>
/// <remarks>
/// Drawn in the Mobile Order document's print vocabulary and stylesheet
/// (<see cref="MobileOrderDocumentBuilder.DocumentStyles"/>), as the market breakage slip is, so the
/// printed documents read as one family. The sheet is written on in pen, so its rows are taller than a
/// printed report's, every other row is shaded to keep the eye on one line across the page, and the
/// ground is white rather than the family's tint.
/// <para>
/// A blank Counted box means the line was not counted, so the sheet asks for a 0 where nothing is
/// found — the same rule the count variance report keeps, where a line nobody counted is never zero.
/// </para>
/// </remarks>
public static class StockTakeSheetBuilder
{
    private const string OrganisationName = "Kefalos Cheese (Pvt) Ltd";
    private const string SystemName = "Shop Inventory Management System";

    /// <summary>Blank rows at the end for items found on the shelf that the sheet does not list.</summary>
    public const int SpareRows = 8;

    /// <summary>The rows the sheet lists, in the order it lists them.</summary>
    public static List<StockInHandRow> Select(IEnumerable<StockInHandRow> rows, StockTakeSheetOptions options)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);

        var chosen = options.OnHandOnly ? rows.Where(row => row.Now > 0) : rows;
        return (options.OrderByCode
                ? chosen.OrderBy(row => row.Code, StringComparer.OrdinalIgnoreCase)
                : chosen.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(row => row.Code, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <param name="warehouseCode">The warehouse counted.</param>
    /// <param name="warehouseName">Its name, or the code again when SAP gives none.</param>
    /// <param name="rows">Every item the warehouse carries now; <see cref="Select"/> narrows and orders them.</param>
    /// <param name="options">What the person printing chose.</param>
    /// <param name="stockReadAtCat">When the on-hand figures were read, in CAT.</param>
    /// <param name="printedAtCat">When the sheet is printed, in CAT.</param>
    public static string Build(
        string warehouseCode,
        string warehouseName,
        IEnumerable<StockInHandRow> rows,
        StockTakeSheetOptions options,
        DateTime stockReadAtCat,
        DateTime printedAtCat)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(warehouseCode);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);

        var lines = Select(rows, options);
        var name = string.IsNullOrWhiteSpace(warehouseName) ? warehouseCode : warehouseName.Trim();
        var countType = options.ShowSystemQuantity ? "System quantities shown" : "Blind count";

        var body = new StringBuilder();
        AppendTitleBlock(body, warehouseCode, name, lines.Count, options, countType, stockReadAtCat, printedAtCat);
        AppendSession(body);
        AppendInstructions(body, options);
        AppendLines(body, lines, options);
        AppendSpareRows(body, options, lines.Count);
        AppendSignatures(body);

        var documentTitle = $"Stock take — {warehouseCode}";

        return $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <title>{Html(documentTitle)} — {Html(OrganisationName)}</title>
            <link rel="preconnect" href="https://fonts.googleapis.com">
            <link rel="preconnect" href="https://fonts.gstatic.com" crossorigin>
            <link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600&display=swap" rel="stylesheet">
            <style>{MobileOrderDocumentBuilder.DocumentStyles}{SheetStyles}</style>
            </head>
            <body>
            <table class="mod-frame" role="presentation">
              <thead><tr><th>
                <div class="mod-hdr-space">
                  <div class="mod-runhead">
                    <span class="mod-org">{Html(OrganisationName)}</span>
                    <span>{Html(name)}</span>
                    <span class="mod-doc">{Html(documentTitle)}</span>
                  </div>
                </div>
              </th></tr></thead>
              <tbody><tr><td>
            {body}
              </td></tr></tbody>
              <tfoot><tr><td>
                <div class="mod-ftr-space">
                  <div class="mod-runfoot">
                    <span>{Html(SystemName)} · {Html(countType)}</span>
                    <span class="mod-gen">Printed {Html(FormatCatStamp(printedAtCat))}</span>
                  </div>
                </div>
              </td></tr></tfoot>
            </table>
            </body>
            </html>
            """;
    }

    // ── Sections ────────────────────────────────────────────────────────────────

    private static void AppendTitleBlock(
        StringBuilder body,
        string warehouseCode,
        string warehouseName,
        int lineCount,
        StockTakeSheetOptions options,
        string countType,
        DateTime stockReadAtCat,
        DateTime printedAtCat)
    {
        var scope = options.OnHandOnly ? "items on hand" : "every item the warehouse carries";
        var order = options.OrderByCode ? "by item code" : "by name";

        body.Append("<div class=\"mod-title\">");
        body.Append("<div>");
        body.Append("<div class=\"mod-eyebrow\">Stock take sheet</div>");
        body.Append($"<h1 class=\"mod-h1\">{Html(warehouseName)}</h1>");
        body.Append($"<div class=\"mod-customer\">Warehouse {Html(warehouseCode)}</div>");
        body.Append($"<div class=\"mod-customer-meta\">{Html(Plural(lineCount, "item"))} · {Html(scope)}, {Html(order)}</div>");
        body.Append("</div>");
        body.Append("<div class=\"mod-title-aside\">");
        body.Append($"<span class=\"mod-pill{(options.ShowSystemQuantity ? " mod-pill-quiet" : string.Empty)}\">{Html(countType)}</span>");
        body.Append("<div class=\"mod-dates\">");
        body.Append($"<div>Printed <span class=\"mod-date\">{Html(printedAtCat.ToString("dd MMM yyyy", CultureInfo.InvariantCulture))}</span></div>");
        if (options.ShowSystemQuantity)
            body.Append($"<div>Stock as at <span class=\"mod-date\">{Html(FormatCatStamp(stockReadAtCat))}</span></div>");
        body.Append("</div>");
        body.Append("</div>");
        body.Append("</div>");
    }

    /// <summary>What the counter fills in before starting: when, and which part of the warehouse.</summary>
    private static void AppendSession(StringBuilder body)
    {
        body.Append("<div class=\"sts-session\">");
        foreach (var label in new[] { "Count date", "Started", "Finished", "Area / shelf" })
        {
            body.Append("<div class=\"sts-fill\">");
            body.Append($"<div class=\"sts-fill-label\">{Html(label)}</div>");
            body.Append("<div class=\"sts-fill-line\"></div>");
            body.Append("</div>");
        }
        body.Append("</div>");
    }

    private static void AppendInstructions(StringBuilder body, StockTakeSheetOptions options)
    {
        var lead = options.ShowSystemQuantity
            ? "Count what is on the shelf, not what the System column says."
            : "Count what is on the shelf.";
        var detail = "Write each count in the item's own unit. Write 0 where there is none — a blank box "
                     + "means the line was not counted. Anything found that is not listed goes in the spare "
                     + "rows at the end.";

        body.Append("<div class=\"mod-callout\">");
        body.Append("<span class=\"mod-callout-dot\"></span>");
        body.Append($"<div><span class=\"mod-callout-lead\">{Html(lead)}</span> {Html(detail)}</div>");
        body.Append("</div>");
    }

    private static void AppendLines(StringBuilder body, IReadOnlyList<StockInHandRow> lines, StockTakeSheetOptions options)
    {
        body.Append($"<h2 class=\"mod-h2\">Items <span class=\"mod-h2-tail\">— {Html(Plural(lines.Count, "item"))}</span></h2>");
        AppendTableHead(body, options);

        if (lines.Count == 0)
        {
            var span = options.ShowSystemQuantity ? 7 : 6;
            body.Append($"<tr><td colspan=\"{span}\" class=\"mod-none\">No items to list — SAP holds nothing in this warehouse.</td></tr>");
        }

        var index = 0;
        foreach (var line in lines)
        {
            index++;
            body.Append("<tr>");
            body.Append($"<td class=\"mod-idx\">{index.ToString(CultureInfo.InvariantCulture)}</td>");
            body.Append($"<td class=\"mod-code\">{Html(line.Code)}</td>");
            body.Append($"<td>{Html(line.Name)}</td>");
            body.Append($"<td class=\"mod-unit\">{NotRecorded(line.UoM, "—")}</td>");
            if (options.ShowSystemQuantity)
                body.Append($"<td class=\"mod-r mod-dim\">{Html(SystemQuantity(line.Now, line.UoM))}</td>");
            body.Append("<td class=\"sts-count\"><div class=\"sts-box\"></div></td>");
            body.Append("<td class=\"sts-notes\"></td>");
            body.Append("</tr>");
        }

        body.Append("</tbody></table>");
    }

    /// <summary>Blank lines for stock found on the shelf that the sheet does not list.</summary>
    private static void AppendSpareRows(StringBuilder body, StockTakeSheetOptions options, int listed)
    {
        body.Append("<div class=\"sts-spare\">");
        body.Append("<h2 class=\"mod-h2\">Found but not listed <span class=\"mod-h2-tail\">— write the code if you know it</span></h2>");
        AppendTableHead(body, options);

        for (var spare = 1; spare <= SpareRows; spare++)
        {
            body.Append("<tr class=\"sts-blank\">");
            body.Append($"<td class=\"mod-idx\">{(listed + spare).ToString(CultureInfo.InvariantCulture)}</td>");
            body.Append("<td></td><td></td><td></td>");
            if (options.ShowSystemQuantity)
                body.Append("<td class=\"mod-r mod-none\">—</td>");
            body.Append("<td class=\"sts-count\"><div class=\"sts-box\"></div></td>");
            body.Append("<td class=\"sts-notes\"></td>");
            body.Append("</tr>");
        }

        body.Append("</tbody></table>");
        body.Append("</div>");
    }

    private static void AppendTableHead(StringBuilder body, StockTakeSheetOptions options)
    {
        body.Append("<table class=\"mod-table sts-table\">");
        body.Append("<thead><tr>");
        body.Append("<th class=\"mod-w-idx\">#</th>");
        body.Append("<th class=\"sts-w-item\">Item</th>");
        body.Append("<th>Description</th>");
        body.Append("<th class=\"sts-w-uom\">UoM</th>");
        if (options.ShowSystemQuantity)
            body.Append("<th class=\"sts-w-sys mod-r\">System</th>");
        body.Append("<th class=\"sts-w-count\">Counted</th>");
        body.Append("<th class=\"sts-w-notes\">Notes</th>");
        body.Append("</tr></thead><tbody>");
    }

    private static void AppendSignatures(StringBuilder body)
    {
        body.Append("<div class=\"sts-signs\">");
        AppendSignature(body, "Counted by");
        AppendSignature(body, "Checked by");
        body.Append("</div>");
    }

    private static void AppendSignature(StringBuilder body, string label)
    {
        body.Append("<div class=\"sts-sign\">");
        body.Append($"<div class=\"sts-sign-label\">{Html(label)}</div>");
        body.Append("<div class=\"sts-sign-line\"></div>");
        body.Append("<div class=\"sts-sign-meta\"><span>Name &amp; signature</span><span>Date</span></div>");
        body.Append("</div>");
    }

    // ── Formatting ──────────────────────────────────────────────────────────────

    /// <summary>SAP's on-hand figure, with a true minus sign when SAP holds less than nothing.</summary>
    private static string SystemQuantity(decimal quantity, string? uom) =>
        quantity < 0
            ? "−" + QuantityDisplay.Format(-quantity, uom)
            : QuantityDisplay.Format(quantity, uom);

    private static string Plural(int count, string noun) =>
        $"{count.ToString("N0", CultureInfo.InvariantCulture)} {noun}{(count == 1 ? string.Empty : "s")}";

    private static string FormatCatStamp(DateTime catValue) =>
        $"{catValue.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)} CAT";

    /// <summary>Renders a missing value in the design's faint ink rather than dropping the cell.</summary>
    private static string NotRecorded(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value)
            ? $"<span class=\"mod-none\">{Html(fallback)}</span>"
            : Html(value);

    private static string Html(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    // ── Styles ──────────────────────────────────────────────────────────────────

    /// <summary>Only what the sheet adds to the shared document sheet.</summary>
    private const string SheetStyles = """

        /* Written on in pen and often many pages long, so white rather than the family's tint. */
        :root { --mod-ground: #ffffff; --sts-zebra: #f3f5fe; }

        .sts-table { font-size: 12.5px; }
        .sts-table td { height: 34px; padding-top: 4px; padding-bottom: 4px; vertical-align: middle; }
        .sts-table tbody tr:nth-child(even) td { background: var(--sts-zebra); }
        /* Row numbers keep loose sheets in order, so they print in the mute ink, not the faint. */
        .sts-table .mod-idx { color: var(--mod-mute); }

        .sts-w-item { width: 84px; }
        .sts-w-uom { width: 52px; }
        .sts-w-sys { width: 72px; }
        .sts-w-count { width: 96px; }
        .sts-w-notes { width: 150px; }

        .sts-box {
          height: 24px;
          border: 1px solid var(--mod-line);
          border-radius: 4px;
          background: #ffffff;
        }

        /* The count's own block of blanks above the table. */
        .sts-session {
          display: grid;
          grid-template-columns: repeat(4, 1fr);
          column-gap: 24px;
          margin-top: 26px;
          break-inside: avoid;
        }
        .sts-fill-label,
        .sts-sign-label {
          font-size: 9.5px;
          letter-spacing: 0.13em;
          text-transform: uppercase;
          color: var(--mod-mute);
        }
        .sts-fill-line { height: 30px; border-bottom: 1px solid var(--mod-quiet); }

        .sts-spare { break-inside: avoid; }

        .sts-signs {
          display: grid;
          grid-template-columns: 1fr 1fr;
          column-gap: 48px;
          margin-top: 44px;
          break-inside: avoid;
        }
        .sts-sign-line { height: 44px; border-bottom: 1px solid var(--mod-quiet); }
        .sts-sign-meta {
          display: flex;
          justify-content: space-between;
          margin-top: 6px;
          font-size: 11px;
          color: var(--mod-mute);
        }

        /* Each item table repeats its column heads on every sheet it runs onto. */
        .sts-table thead { display: table-header-group; }
        """;
}
