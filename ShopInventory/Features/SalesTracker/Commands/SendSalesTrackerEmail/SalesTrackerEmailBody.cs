using System.Globalization;
using System.Net;
using System.Text;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// The sales tracker email: the group against target, each shop and vending centre on the day and the
/// month to date, vendor productivity, the new Shamiso flavours, and every day of the month so far.
/// </summary>
/// <remarks>
/// Tables and inline styles only, as the other management emails, so mail clients render it alike. Every
/// value from data is HTML-encoded. The full figures — variances per day, every vendor — are in the
/// attached workbook.
/// </remarks>
internal static class SalesTrackerEmailBody
{
    private const string Ink = "#0f1a22";
    private const string Muted = "#44525c";
    private const string Faint = "#7a8790";
    private const string Rule = "#dde4e8";
    private const string Tile = "#f3f6f8";
    private const string Accent = "#1d5f8a";
    private const string Up = "#1e7a3c";
    private const string Down = "#c03131";
    private const string Amber = "#b26f00";
    private const string Closed = "#f6f6f4";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Build(SalesTrackerReport tracker, string title, DateTime generatedAtCat)
    {
        var html = new StringBuilder();
        var monthName = D(tracker.Month, "MMMM yyyy");
        html.Append($"<div style=\"font-family:Segoe UI,Helvetica,Arial,sans-serif;color:{Ink};max-width:880px;margin:0 auto;\">");
        html.Append($"<p style=\"font-size:11px;letter-spacing:1px;color:{Accent};margin:0 0 4px;\"><b>SALES TRACKER · SHOPS AND VENDING</b></p>");
        html.Append($"<h1 style=\"font-size:24px;margin:0 0 4px;\">{E(title)}</h1>");
        html.Append($"<p style=\"font-size:14px;color:{Muted};margin:0 0 16px;\">"
            + (tracker.IsFinal
                ? $"{E(monthName)} · final, all {tracker.DaysInMonth} days"
                : $"{D(tracker.AsOf, "dddd d MMMM yyyy")}"
                  // A day still trading is its sales so far, as the 17:30 email is.
                  + (tracker.AsOf.Date == generatedAtCat.Date ? $", to {D(generatedAtCat, "HH:mm")}" : string.Empty)
                  + $" · day {tracker.AsOf.Day} of {tracker.DaysInMonth}")
            + $" · against {E(monthName)}'s targets, VAT included</p>");

        if (!tracker.HasTargets)
        {
            html.Append($"<p style=\"font-size:14px;border-left:3px solid {Amber};padding:4px 10px;\">No targets are set for {E(monthName)}, so the sales below stand alone. "
                + "Set them under Reports → Sales Tracker.</p>");
        }

        Headline(html, tracker);

        Section(html, "Shops");
        OutletTable(html, tracker, tracker.Shops, tracker.ShopsTotal);

        Section(html, "Vending");
        OutletTable(html, tracker, tracker.Vending, tracker.VendingTotal);

        Section(html, "Consolidated");
        OutletTable(html, tracker, [tracker.ShopsTotal, tracker.VendingTotal], tracker.GrandTotal);

        Productivity(html, tracker);
        ProductLines(html, tracker);
        DayByDay(html, tracker);
        OtherCurrencies(html, tracker);

        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:24px 0 4px;line-height:1.5;\">Sales are what the shop and vending tills rang up, in US dollars with VAT, "
            + "before any credit note — the same figures as the daily sales report; van sales are not included. "
            + "A day's target is the month's target spread over the days the outlet trades: every day for an outlet on the month's full count, "
            + "and Monday to Saturday without Christmas Day and New Year's Day for one on fewer days (26 in December). "
            + "<b>Needed per day</b> is what is still to sell over the trading days left. "
            + "The attached workbook has every outlet's day, each vending centre's vendor productivity day by day, every vendor's days sold "
            + "against target, the Shamiso flavours against their units target, and the products that sell 80% of the units at every outlet.</p>");
        html.Append($"<p style=\"font-size:11px;color:#84919a;margin:0;\">Generated {D(generatedAtCat, "d MMM yyyy, HH:mm")} CAT.</p>");
        html.Append("</div>");

        return html.ToString();
    }

    // ── Headline ───────────────────────────────────────────────────────────────────────────

    private static void Headline(StringBuilder html, SalesTrackerReport tracker)
    {
        var total = tracker.GrandTotal;
        html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"4\" width=\"100%\" style=\"margin:0 0 8px;\"><tr>");

        if (tracker.IsFinal)
        {
            TileCell(html, $"{D(tracker.Month, "MMMM")} sales", Money(total.MonthToDate.Actual),
                total.TargetInclVat is { } target ? $"against {Money(target)} target" : "no target set");
            TileCell(html, "Achieved", PercentText(total.MonthAchievedPercent),
                total.MonthToDate.Variance is { } variance ? $"{SignedMoney(variance)} on target" : "—", total.MonthAchievedPercent);
            TileCell(html, "Shops · vending", $"{PercentText(tracker.ShopsTotal.MonthAchievedPercent)} · {PercentText(tracker.VendingTotal.MonthAchievedPercent)}",
                $"{Money(tracker.ShopsTotal.MonthToDate.Actual)} · {Money(tracker.VendingTotal.MonthToDate.Actual)}");
        }
        else
        {
            TileCell(html, D(tracker.AsOf, "ddd d MMM"), Money(total.Day.Actual),
                total.Day.Target is { } dayTarget ? $"{PercentText(total.Day.AchievedPercent)} of {Money(dayTarget)} target" : "no target set",
                total.Day.AchievedPercent);
            TileCell(html, "Month to date", Money(total.MonthToDate.Actual),
                total.MonthToDate.Target is { } mtdTarget ? $"{PercentText(total.MonthToDate.AchievedPercent)} of {Money(mtdTarget)} to date" : "no target set",
                total.MonthToDate.AchievedPercent);
            TileCell(html, $"Of {D(tracker.Month, "MMMM")}'s target", PercentText(total.MonthAchievedPercent),
                total.RemainingTarget is { } left
                    ? $"{Money(left)} to go{(total.RequiredPerTradingDay is { } needed ? $" · {Money(needed)} a day" : string.Empty)}"
                    : "no target set");
        }

        html.Append("</tr></table>");
    }

    private static void TileCell(StringBuilder html, string label, string value, string detail, decimal? percent = null)
    {
        html.Append($"<td style=\"background:{Tile};padding:12px;vertical-align:top;width:33%;\">");
        html.Append($"<div style=\"font-size:10px;letter-spacing:1px;color:{Faint};\">{E(label.ToUpperInvariant())}</div>");
        html.Append($"<div style=\"font-size:22px;font-weight:bold;margin:2px 0;{(percent is null ? string.Empty : $"color:{Tone(percent)};")}\">{E(value)}</div>");
        html.Append($"<div style=\"font-size:12px;color:{Muted};\">{E(detail)}</div>");
        html.Append("</td>");
    }

    // ── Outlets ────────────────────────────────────────────────────────────────────────────

    private static void OutletTable(StringBuilder html, SalesTrackerReport tracker, List<SalesTrackerOutlet> outlets, SalesTrackerOutlet total)
    {
        if (outlets.Count == 0)
        {
            html.Append($"<p style=\"font-size:13px;color:{Muted};\">No outlet has a target or sold this month.</p>");
            return;
        }

        html.Append(TableOpen());
        if (tracker.IsFinal)
        {
            html.Append(HeaderRow("OUTLET", "SHARE", "TARGET", "SALES", "VARIANCE", "ACHIEVED", "DAILY TARGET", "PER TRADING DAY"));
            foreach (var outlet in outlets)
            {
                FinalRow(html, outlet, false);
            }

            FinalRow(html, total, true);
        }
        else
        {
            html.Append(HeaderRow("OUTLET", "DAILY TARGET", D(tracker.AsOf, "d MMM").ToUpperInvariant(), "%", "MTD TARGET", "MTD SALES", "VARIANCE", "MTD %", "OF MONTH", "NEEDED / DAY"));
            foreach (var outlet in outlets)
            {
                DailyRow(html, outlet, false);
            }

            DailyRow(html, total, true);
        }

        html.Append("</table>");
    }

    private static void DailyRow(StringBuilder html, SalesTrackerOutlet outlet, bool isTotal)
    {
        html.Append(RowOpen(isTotal));
        html.Append($"<td>{Label(outlet, isTotal)}</td>");
        html.Append(Right(MoneyOrDash(outlet.DailyTarget), Faint));
        html.Append(Right(Money(outlet.Day.Actual)));
        html.Append(Right(PercentHtml(outlet.Day.AchievedPercent, outlet.HasTarget && outlet.Day.Target == 0m ? "closed" : "—")));
        html.Append(Right(MoneyOrDash(outlet.MonthToDate.Target), Faint));
        html.Append(Right(Money(outlet.MonthToDate.Actual)));
        html.Append(Right(VarianceHtml(outlet.MonthToDate.Variance)));
        html.Append(Right(PercentHtml(outlet.MonthToDate.AchievedPercent)));
        html.Append(Right(PercentText(outlet.MonthAchievedPercent)));
        html.Append(Right(outlet.RequiredPerTradingDay is { } needed ? Money(needed) : outlet.HasTarget && outlet.RemainingTarget == 0m ? $"<span style=\"color:{Up};\">made</span>" : "—"));
        html.Append("</tr>");
    }

    private static void FinalRow(StringBuilder html, SalesTrackerOutlet outlet, bool isTotal)
    {
        var perDay = outlet.TradingDaysElapsed > 0 ? outlet.MonthToDate.Actual / outlet.TradingDaysElapsed : (decimal?)null;
        html.Append(RowOpen(isTotal));
        html.Append($"<td>{Label(outlet, isTotal)}</td>");
        html.Append(Right(outlet.ContributionPercent is { } share ? $"{share.ToString("0.##", Invariant)}%" : "—", Faint));
        html.Append(Right(MoneyOrDash(outlet.TargetInclVat), Faint));
        html.Append(Right(Money(outlet.MonthToDate.Actual)));
        html.Append(Right(VarianceHtml(outlet.MonthToDate.Variance)));
        html.Append(Right(PercentHtml(outlet.MonthAchievedPercent)));
        html.Append(Right(MoneyOrDash(outlet.DailyTarget), Faint));
        html.Append(Right(MoneyOrDash(perDay)));
        html.Append("</tr>");
    }

    private static string Label(SalesTrackerOutlet outlet, bool isTotal) =>
        isTotal || outlet.Code.Length == 0
            ? E(outlet.Label)
            : $"{E(outlet.Label)}<div style=\"font-size:11px;color:{Faint};font-weight:normal;\">{E(outlet.Code)}"
              + (outlet.HasTarget ? $" · {outlet.TargetDays} days" : " · no target") + "</div>";

    // ── Vending productivity ───────────────────────────────────────────────────────────────

    private static void Productivity(StringBuilder html, SalesTrackerReport tracker)
    {
        if (tracker.Productivity.Count == 0)
        {
            return;
        }

        Section(html, "Vendor productivity");
        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:0 0 8px;\">What each vendor who sold made on average, against what each needs to sell "
            + "for the centre to make its target. A vendor-day is one vendor selling on one day; invoices is the number of invoices done.</p>");
        html.Append(TableOpen());
        html.Append(HeaderRow(
            "CENTRE", "VENDORS ON FILE",
            tracker.IsFinal ? "VENDORS LAST DAY" : $"VENDORS {D(tracker.AsOf, "d MMM").ToUpperInvariant()}",
            "AVERAGE EACH", "NEEDED EACH",
            "VENDORS / DAY", "AVERAGE VENDOR-DAY", "TARGET VENDOR-DAY", tracker.IsFinal ? "" : "NEEDED FROM HERE"));

        foreach (var row in tracker.Productivity)
        {
            var isTotal = row.Code.Length == 0;
            html.Append(RowOpen(isTotal));
            html.Append($"<td>{E(row.Label)}</td>");
            html.Append(Right(row.ActiveVendors.ToString("N0", Invariant), Faint));
            html.Append(Right(row.VendorsOnDay.ToString("N0", Invariant)));
            html.Append(Right(MoneyOrDash(row.AveragePerVendorOnDay)));
            html.Append(Right(MoneyOrDash(row.RequiredPerVendorOnDay), Faint));
            html.Append(Right(row.AverageVendorsPerDay is { } vendors ? vendors.ToString("0.#", Invariant) : "—"));
            html.Append(Right(AgainstHtml(row.AveragePerVendorDay, row.TargetPerVendorDay)));
            html.Append(Right(MoneyOrDash(row.TargetPerVendorDay), Faint));
            html.Append(Right(tracker.IsFinal ? string.Empty : MoneyOrDash(row.RequiredPerVendorDay)));
            html.Append("</tr>");
        }

        html.Append("</table>");

        var best = tracker.Productivity
            .Where(row => row.Code.Length > 0)
            .SelectMany(row => row.Vendors.Where(vendor => vendor.DaysTraded >= 3).Select(vendor => (Centre: row.Label, Vendor: vendor)))
            .OrderByDescending(pair => pair.Vendor.AveragePerDay)
            .Take(5)
            .ToList();
        if (best.Count > 0)
        {
            html.Append($"<p style=\"font-size:12px;color:{Muted};margin:0 0 4px;\"><b>Best average day this month</b> (vendors who sold on three days or more):</p>");
            html.Append(TableOpen());
            html.Append(HeaderRow("VENDOR", "CENTRE", "DAYS", "MONTH", "AVERAGE DAY"));
            foreach (var (centre, vendor) in best)
            {
                html.Append($"<tr style=\"border-top:1px solid {Rule};\">");
                html.Append($"<td>{E(vendor.Name)}<span style=\"color:{Faint};\"> · {E(vendor.Code)}</span></td>");
                html.Append(Right(E(centre), Faint));
                html.Append(Right(vendor.DaysTraded.ToString("N0", Invariant)));
                html.Append(Right(Money(vendor.MonthToDate)));
                html.Append(Right(Money(vendor.AveragePerDay)));
                html.Append("</tr>");
            }

            html.Append("</table>");
        }
    }

    // ── The new Shamiso flavours ───────────────────────────────────────────────────────────

    private static void ProductLines(StringBuilder html, SalesTrackerReport tracker)
    {
        var lines = tracker.ProductLines;
        if (lines.Products.Count == 0)
        {
            return;
        }

        var (prefix, names) = ShortNames(lines.Products.Select(product => product.Name).ToList());
        Section(html, lines.Name);
        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:0 0 8px;\">Units sold{(prefix.Length > 0 ? $" of {E(prefix)}" : string.Empty)}, "
            + (tracker.IsFinal ? "over the month" : $"on {D(tracker.AsOf, "d MMM")} / over the month so far")
            + ", at every shop and vending centre. Value is dollar sales before VAT.</p>");

        html.Append(TableOpen());
        html.Append(HeaderRow("OUTLET", [.. names.Select(name => name.ToUpperInvariant()), "ALL UNITS", "VALUE"]));
        foreach (var outlet in lines.Outlets.Append(lines.Total))
        {
            var isTotal = outlet.Code.Length == 0;
            html.Append(RowOpen(isTotal));
            html.Append($"<td>{E(outlet.Label)}</td>");
            foreach (var cell in outlet.Cells)
            {
                html.Append(Right(Units(cell.DayUnits, cell.MonthUnits, tracker.IsFinal), cell.MonthUnits == 0m ? Faint : null));
            }

            html.Append(Right(Units(outlet.DayUnits, outlet.MonthUnits, tracker.IsFinal)));
            html.Append(Right(Money(outlet.MonthValueExclVat)));
            html.Append("</tr>");
        }

        html.Append("</table>");
    }

    private static string Units(decimal day, decimal month, bool isFinal) =>
        isFinal ? Quantity(month) : $"{Quantity(day)} / {Quantity(month)}";

    /// <summary>
    /// The product names without the words they all start with: "Vanilla", "Blueberry" under "5 Litre
    /// Shamiso". A list of one, or with nothing in common, keeps its names.
    /// </summary>
    internal static (string Prefix, List<string> Names) ShortNames(List<string> names)
    {
        if (names.Count < 2)
        {
            return (string.Empty, names);
        }

        var words = names.Select(name => name.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var shared = 0;
        while (words.All(word => word.Length > shared + 1)
               && words.All(word => string.Equals(word[shared], words[0][shared], StringComparison.OrdinalIgnoreCase)))
        {
            shared++;
        }

        return shared == 0
            ? (string.Empty, names)
            : (string.Join(' ', words[0].Take(shared)), words.Select(word => string.Join(' ', word.Skip(shared))).ToList());
    }

    // ── Day by day ─────────────────────────────────────────────────────────────────────────

    private static void DayByDay(StringBuilder html, SalesTrackerReport tracker)
    {
        var outlets = tracker.Shops.Concat(tracker.Vending).ToList();
        if (outlets.Count == 0)
        {
            return;
        }

        Section(html, "Day by day");
        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:0 0 8px;\">Each outlet's sales on each day, then the group's running total against target. "
            + "A shaded cell is a day the outlet does not trade.</p>");

        html.Append(TableOpen(11));
        html.Append(HeaderRow("DAY", [.. outlets.Select(Short), "ALL", "TO DATE", "TARGET TO DATE", "%"]));
        for (var index = 0; index < tracker.GrandTotal.Days.Count; index++)
        {
            var total = tracker.GrandTotal.Days[index];
            html.Append($"<tr style=\"border-top:1px solid {Rule};\">");
            html.Append($"<td style=\"white-space:nowrap;\">{D(total.Date, "ddd d")}</td>");
            foreach (var outlet in outlets)
            {
                var day = outlet.Days[index];
                var shade = outlet.HasTarget && !day.IsTradingDay ? $" style=\"background:{Closed};color:{Faint};\"" : string.Empty;
                html.Append($"<td align=\"right\"{shade}>{(day.Actual == 0m ? "–" : Whole(day.Actual))}</td>");
            }

            html.Append(Right($"<b>{Whole(total.Actual)}</b>"));
            html.Append(Right(Whole(total.CumulativeActual)));
            html.Append(Right(total.CumulativeTarget is { } target ? Whole(target) : "—", Faint));
            html.Append(Right(PercentHtml(total.CumulativePercent)));
            html.Append("</tr>");
        }

        html.Append("</table>");

        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:12px 0 8px;\">Each outlet's sales to date as a share of its target to date, day by day.</p>");
        html.Append(TableOpen(11));
        html.Append(HeaderRow("DAY", [.. outlets.Select(Short), "SHOPS", "VENDING", "ALL"]));
        for (var index = 0; index < tracker.GrandTotal.Days.Count; index++)
        {
            html.Append($"<tr style=\"border-top:1px solid {Rule};\">");
            html.Append($"<td style=\"white-space:nowrap;\">{D(tracker.GrandTotal.Days[index].Date, "ddd d")}</td>");
            foreach (var outlet in outlets)
            {
                html.Append(Right(PercentHtml(outlet.Days[index].CumulativePercent)));
            }

            html.Append(Right(PercentHtml(tracker.ShopsTotal.Days[index].CumulativePercent)));
            html.Append(Right(PercentHtml(tracker.VendingTotal.Days[index].CumulativePercent)));
            html.Append(Right($"<b>{PercentHtml(tracker.GrandTotal.Days[index].CumulativePercent)}</b>"));
            html.Append("</tr>");
        }

        html.Append("</table>");
    }

    /// <summary>A column heading short enough for a day-by-day table: the outlet's name without its brand.</summary>
    internal static string Short(SalesTrackerOutlet outlet)
    {
        var words = outlet.Label.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !string.Equals(word, "Kefalos", StringComparison.OrdinalIgnoreCase)
                           && !string.Equals(word, "Cortina", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return words.Count == 0 ? outlet.Label : string.Join(' ', words);
    }

    private static void OtherCurrencies(StringBuilder html, SalesTrackerReport tracker)
    {
        if (tracker.OtherCurrencies.Count == 0)
        {
            return;
        }

        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:12px 0 0;\">Not in the dollar figures — takings in other currencies this month: "
            + string.Join("; ", tracker.OtherCurrencies.Select(amount => $"{E(amount.Label)} {E(amount.Currency)} {amount.Amount.ToString("N2", Invariant)}"))
            + ".</p>");
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private static void Section(StringBuilder html, string label) =>
        html.Append($"<h2 style=\"font-size:18px;margin:26px 0 8px;padding:0 0 4px;border-bottom:2px solid {Accent};\">{E(label)}</h2>");

    private static string TableOpen(int fontSize = 12) =>
        $"<table role=\"presentation\" cellpadding=\"4\" cellspacing=\"0\" width=\"100%\" style=\"font-size:{fontSize}px;border-collapse:collapse;margin:0 0 12px;\">";

    private static string HeaderRow(string first, params string[] rest) =>
        $"<tr style=\"color:{Faint};font-size:10px;\"><td>{E(first)}</td>{string.Concat(rest.Select(cell => $"<td align=\"right\">{E(cell)}</td>"))}</tr>";

    private static string RowOpen(bool isTotal) =>
        isTotal ? $"<tr style=\"border-top:2px solid {Ink};font-weight:bold;\">" : $"<tr style=\"border-top:1px solid {Rule};\">";

    /// <summary>A right-aligned cell. Its content is already markup: callers encode data before passing it.</summary>
    private static string Right(string content, string? color = null) =>
        $"<td align=\"right\" style=\"white-space:nowrap;{(color is null ? string.Empty : $"color:{color};")}\">{content}</td>";

    private static string Tone(decimal? percent) => percent switch
    {
        null => Ink,
        >= 100m => Up,
        >= 90m => Amber,
        _ => Down
    };

    private static string PercentHtml(decimal? percent, string none = "—") =>
        percent is { } value ? $"<span style=\"color:{Tone(value)};\">{PercentText(value)}</span>" : $"<span style=\"color:{Faint};\">{E(none)}</span>";

    private static string PercentText(decimal? percent) => percent is { } value ? $"{value.ToString("0.0", Invariant)}%" : "—";

    private static string VarianceHtml(decimal? variance) =>
        variance is { } value ? $"<span style=\"color:{(value >= 0 ? Up : Down)};\">{SignedMoney(value)}</span>" : "—";

    private static string AgainstHtml(decimal? value, decimal? target) =>
        value is not { } shown ? "—"
        : target is { } basis && basis > 0 ? $"<span style=\"color:{Tone(shown / basis * 100m)};\">{Money(shown)}</span>"
        : Money(shown);

    private static string Money(decimal amount) => $"${amount.ToString("N2", Invariant)}";

    private static string MoneyOrDash(decimal? amount) => amount is { } value ? Money(value) : "—";

    private static string SignedMoney(decimal amount) => $"{(amount < 0 ? "−" : "+")}${Math.Abs(amount).ToString("N2", Invariant)}";

    private static string Whole(decimal amount) => amount.ToString("N0", Invariant);

    private static string Quantity(decimal units) => units.ToString("0.##", Invariant);

    private static string D(DateTime date, string format) => date.ToString(format, Invariant);

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
