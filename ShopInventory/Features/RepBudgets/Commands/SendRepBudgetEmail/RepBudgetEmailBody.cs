using System.Globalization;
using System.Net;
using System.Text;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

namespace ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;

/// <summary>
/// The budget email: the headline against the month's budget, then each rep's chains store by store, as the
/// budget workbooks lay them out.
/// </summary>
/// <remarks>Tables and inline styles only, as the other management emails, and every value from data HTML-encoded.</remarks>
internal static class RepBudgetEmailBody
{
    private const string Ink = "#0f1a22";
    private const string Muted = "#44525c";
    private const string Rule = "#dde4e8";
    private const string Tile = "#f3f6f8";
    private const string Accent = "#1d5f8a";
    private const string Up = "#1e7a3c";
    private const string Down = "#c03131";
    private const string Amber = "#b26f00";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <param name="audience">Who the copy is for, under the title: "Tsitsi's chains", "All reps".</param>
    public static string Build(RepBudgetReport report, string audience, DateTime generatedAtCat)
    {
        var html = new StringBuilder();
        var monthName = report.Month.ToString("MMMM yyyy", Invariant);
        html.Append($"<div style=\"font-family:Segoe UI,Helvetica,Arial,sans-serif;color:{Ink};max-width:960px;margin:0 auto;\">");
        html.Append($"<p style=\"font-size:11px;letter-spacing:1px;color:{Accent};margin:0 0 4px;\"><b>SALES REP BUDGETS · {E(audience.ToUpperInvariant())}</b></p>");
        html.Append($"<h1 style=\"font-size:24px;margin:0 0 4px;\">{E(monthName)} budget{(report.IsFinal ? ", final" : " to date")}</h1>");
        html.Append($"<p style=\"font-size:14px;color:{Muted};margin:0 0 16px;\">To {E(report.AsOf.ToString("dddd d MMMM yyyy", Invariant))} · day {report.DaysElapsed} of {report.DaysInMonth} · "
            + "SAP invoices less credit notes, before VAT</p>");

        var total = report.Total;
        html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"4\" width=\"100%\" style=\"margin:0 0 8px;\"><tr>");
        TileCell(html, "Actual to date", Money(total.ActualToDate),
            total.BudgetToDate is { } due ? $"{Percent(total.PercentToDate)} of {Money(due)} budget to date" : "no budget set", total.PercentToDate);
        TileCell(html, $"Of {report.Month.ToString("MMMM", Invariant)}'s budget", Percent(total.PercentOfBudget),
            total.Budget is { } budget ? $"{Money(budget)} budget · {Money(Math.Max(0, budget - total.ActualToDate))} to go" : "no budget set", total.PercentOfBudget);
        TileCell(html, "Needed per day", total.RequiredPerDay is { } needed ? Money(needed) : "—",
            report.DaysRemaining > 0 ? $"over the {report.DaysRemaining} days left · on pace for {Money(total.ProjectedMonth)}" : "the month is over");
        html.Append("</tr></table>");

        if (report.StoresWithoutCustomer > 0)
        {
            html.Append($"<p style=\"font-size:13px;border-left:3px solid {Amber};padding:4px 10px;\">{report.StoresWithoutCustomer} "
                + $"store{(report.StoresWithoutCustomer == 1 ? " is" : "s are")} not matched to a SAP customer yet, so their sales show as nothing. "
                + "Match them under Reports → Rep Budgets.</p>");
        }

        foreach (var rep in report.Reps)
        {
            if (report.Reps.Count > 1)
            {
                html.Append($"<h2 style=\"font-size:18px;margin:24px 0 4px;\">{E(rep.Name)}</h2>");
                html.Append($"<p style=\"font-size:13px;color:{Muted};margin:0 0 8px;\">{Money(rep.Total.ActualToDate)} · "
                    + $"{Percent(rep.Total.PercentToDate)} of budget to date · {Percent(rep.Total.PercentOfBudget)} of the month</p>");
            }

            foreach (var chain in rep.Chains)
            {
                ChainTable(html, report, chain);
            }
        }

        if (report.Reps.Count > 1)
        {
            html.Append($"<h2 style=\"font-size:18px;margin:24px 0 8px;\">All reps</h2>");
            Table(html, report, "Rep", report.Reps.Select(rep => (rep.Name, rep.Total)).ToList(), ("Total", report.Total));
        }

        html.Append($"<p style=\"font-size:12px;color:{Muted};margin:24px 0 4px;line-height:1.5;\">Actuals are each store's SAP AR invoices less its AR credit notes, "
            + "in US dollars before VAT, on their posting dates. <b>Budget to date</b> is the month's budget over the days in the month, times the days so far, "
            + "as the budget workbooks work out their Cum Budget. <b>Needed per day</b> is what is still to sell over the days left. "
            + "The attached workbook has every store, with yesterday's sales, credit notes and last month's actual.</p>");
        html.Append($"<p style=\"font-size:11px;color:#84919a;margin:0;\">Generated {E(generatedAtCat.ToString("d MMM yyyy, HH:mm", Invariant))} CAT.</p>");
        html.Append("</div>");
        return html.ToString();
    }

    private static void ChainTable(StringBuilder html, RepBudgetReport report, RepBudgetChainRow chain)
    {
        html.Append($"<h3 style=\"font-size:15px;margin:18px 0 6px;\">{E(chain.Name)}</h3>");
        Table(html, report, "Store", chain.Stores.Select(store => (store.CardCode is null ? $"{store.Label} (no SAP customer)" : store.Label, store.Figures)).ToList(), ("Total", chain.Total));
    }

    private static void Table(StringBuilder html, RepBudgetReport report, string first, List<(string Label, RepBudgetFigures Figures)> rows, (string Label, RepBudgetFigures Figures) total)
    {
        string[] headings = [first, "Budget", "Budget to date", "Actual to date", "Var to date", "% to date", "% of month", "Needed / day"];
        html.Append($"<table cellpadding=\"6\" cellspacing=\"0\" width=\"100%\" style=\"border-collapse:collapse;font-size:13px;\">");
        html.Append("<tr>");
        for (var index = 0; index < headings.Length; index++)
        {
            html.Append($"<th style=\"text-align:{(index == 0 ? "left" : "right")};border-bottom:2px solid {Rule};color:{Muted};font-weight:600;\">{headings[index]}</th>");
        }

        html.Append("</tr>");
        foreach (var row in rows)
        {
            Row(html, row.Label, row.Figures, report, bold: false);
        }

        Row(html, total.Label, total.Figures, report, bold: true);
        html.Append("</table>");
    }

    private static void Row(StringBuilder html, string label, RepBudgetFigures figures, RepBudgetReport report, bool bold)
    {
        var weight = bold ? "font-weight:700;" : string.Empty;
        var top = bold ? $"border-top:2px solid {Rule};" : $"border-top:1px solid {Rule};";
        string Cell(string text, string? color = null, bool left = false) =>
            $"<td style=\"{top}{weight}text-align:{(left ? "left" : "right")};{(color is null ? string.Empty : $"color:{color};")}\">{text}</td>";

        html.Append("<tr>");
        html.Append(Cell(E(label), left: true));
        html.Append(Cell(figures.Budget is { } budget ? Money(budget) : "—"));
        html.Append(Cell(figures.BudgetToDate is { } due ? Money(due) : "—"));
        html.Append(Cell(Money(figures.ActualToDate)));
        html.Append(Cell(figures.VarianceToDate is { } variance ? SignedMoney(variance) : "—", figures.VarianceToDate is { } v ? (v >= 0 ? Up : Down) : null));
        html.Append(Cell(Percent(figures.PercentToDate), Shade(figures.PercentToDate)));
        html.Append(Cell(Percent(figures.PercentOfBudget)));
        html.Append(Cell(figures.RequiredPerDay is { } needed ? Money(needed) : "—"));
        html.Append("</tr>");
    }

    private static void TileCell(StringBuilder html, string label, string value, string note, decimal? percent = null)
    {
        html.Append($"<td valign=\"top\" style=\"background:{Tile};padding:12px 14px;border-radius:6px;width:33%;\">");
        html.Append($"<div style=\"font-size:12px;color:{Muted};\">{E(label)}</div>");
        html.Append($"<div style=\"font-size:22px;font-weight:700;margin:2px 0;{(Shade(percent) is { } color ? $"color:{color};" : string.Empty)}\">{E(value)}</div>");
        html.Append($"<div style=\"font-size:12px;color:{Muted};\">{E(note)}</div>");
        html.Append("</td>");
    }

    private static string? Shade(decimal? percent) => percent switch
    {
        null => null,
        >= 100m => Up,
        >= 90m => Amber,
        _ => Down
    };

    internal static string Money(decimal value) => "$" + value.ToString("N2", Invariant);

    private static string SignedMoney(decimal value) => (value < 0 ? "−$" : "+$") + Math.Abs(value).ToString("N2", Invariant);

    private static string Percent(decimal? value) => value is { } percent ? percent.ToString("0.0", Invariant) + "%" : "—";

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
