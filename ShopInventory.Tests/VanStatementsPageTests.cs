using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Common;
using ShopInventory.Web.Components;
using ShopInventory.Web.Models;

namespace ShopInventory.Tests;

/// <summary>
/// The parts of /van-sales/statements that decide what a reader sees: how a long ledger is folded, the
/// periods offered, which accounts are vans, and the statement drawn from SAP's figures.
/// </summary>
public sealed class VanStatementsPageTests
{
    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(15, 15, 0, 0)]   // three would be folded, which is not worth a line saying so
    [InlineData(16, 8, 4, 4)]
    [InlineData(1500, 8, 1488, 4)]
    public void A_ledger_folds_its_middle_once_there_is_enough_of_it(int lines, int head, int folded, int tail) =>
        Assert.Equal(
            new StatementLedgerFold(head, folded, tail),
            StatementLedgerFold.For(lines, StatementLedgerFold.OpeningHead));

    [Fact]
    public void Expanding_never_loses_or_repeats_an_entry()
    {
        for (var head = StatementLedgerFold.OpeningHead; head < 1000; head += 200)
        {
            var fold = StatementLedgerFold.For(731, head);
            Assert.Equal(731, fold.Head + fold.Folded + fold.Tail);
        }

        Assert.Equal(new StatementLedgerFold(731, 0, 0), StatementLedgerFold.For(731, int.MaxValue));
    }

    [Theory]
    [InlineData("2026-12-29", "2026-12-01", "2026-12-29", "2026-11-01", "2026-11-30", "2026-10-01")]
    [InlineData("2027-01-01", "2027-01-01", "2027-01-01", "2026-12-01", "2026-12-31", "2026-11-01")]
    [InlineData("2027-03-31", "2027-03-01", "2027-03-31", "2027-02-01", "2027-02-28", "2027-01-01")]
    public void The_offered_periods_are_calendar_months(
        string today, string thisFrom, string thisTo, string lastFrom, string lastTo, string threeFrom)
    {
        var ranges = VanStatementPeriod.QuickRanges(DateTime.Parse(today));

        Assert.Equal(
            [
                new("This month", DateTime.Parse(thisFrom), DateTime.Parse(thisTo)),
                new("Last month", DateTime.Parse(lastFrom), DateTime.Parse(lastTo)),
                new("Last 3 months", DateTime.Parse(threeFrom), DateTime.Parse(thisTo))
            ],
            ranges);
    }

    [Fact]
    public void Every_van_is_offered_and_nothing_else_is()
    {
        var vans = VanSalesAccountOption.All(
        [
            new BusinessPartnerDto { CardCode = "VAN010", CardName = "Van Sales CBD" },
            new BusinessPartnerDto { CardCode = "BP0876", CardName = "A shop" },
            // A warehouse code, not an account a van bills as.
            new BusinessPartnerDto { CardCode = "VAN001", CardName = "Not an account" }
        ]);

        Assert.Equal(VanSalesAccounts.CardCodes.Order(), vans.Select(van => van.CardCode));
        Assert.Equal("VAN010 — Van Sales CBD", vans.Single(van => van.CardCode == "VAN010").Label);
        Assert.Equal("VAN008", vans.Single(van => van.CardCode == "VAN008").Label);
    }

    [Fact]
    public async Task A_long_van_statement_shows_its_ends_and_totals_what_it_folds()
    {
        var html = await RenderAsync(StatementOf(lines: 500), expandBy: 200);

        Assert.Contains("$1,000.00", html);              // opening
        Assert.Contains("$6,000.00", html);              // closing: 500 invoices of 10.00 on top
        Assert.Contains("up $5,000.00 over the period", html);
        Assert.Contains("488 entries between", Collapse(html));
        Assert.Contains("$4,880.00", html);              // the folded 488
        Assert.Contains("Show 200 more", html);
        Assert.Contains("INV-1<", html);
        Assert.Contains("INV-500<", html);
        Assert.DoesNotContain("INV-250<", html);
    }

    [Fact]
    public async Task A_customers_statement_still_expands_all_at_once()
    {
        var html = await RenderAsync(StatementOf(lines: 500), expandBy: null);

        Assert.Contains("Expand", html);
        Assert.DoesNotContain("more<", Collapse(html));
    }

    [Fact]
    public async Task Aging_SAP_could_not_answer_is_not_shown_as_nothing_owed()
    {
        var statement = StatementOf(lines: 3);
        statement.AgingAvailable = false;

        var html = await RenderAsync(statement, expandBy: 200);

        Assert.DoesNotContain("outstanding", html);
        Assert.Contains("be loaded just now", html);
    }

    private static CustomerStatementResponse StatementOf(int lines) => new()
    {
        Customer = new CustomerInfo { CardCode = "VAN010", CardName = "Van Sales CBD" },
        FromDate = new DateTime(2026, 12, 1),
        ToDate = new DateTime(2026, 12, 29),
        OpeningBalance = 1000m,
        TotalDebits = lines * 10m,
        ClosingBalance = 1000m + lines * 10m,
        Lines = Enumerable.Range(1, lines)
            .Select(number => new StatementLine
            {
                Date = new DateTime(2026, 12, 1).AddDays(number % 28),
                OriginCode = "IN",
                OriginNumber = $"INV-{number}",
                Description = "A/R Invoices - VAN010",
                Debit = 10m,
                Balance = 1000m + number * 10m
            })
            .ToList(),
        Aging = new AgingSummary { Current = 6000m, Total = 6000m }
    };

    private static string Collapse(string html) =>
        System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " ").Replace(" <", "<");

    private static async Task<string> RenderAsync(CustomerStatementResponse statement, int? expandBy)
    {
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AccountStatementView>(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(AccountStatementView.Statement)] = statement,
                    [nameof(AccountStatementView.AccountName)] = "Van Sales CBD",
                    [nameof(AccountStatementView.ExpandBy)] = expandBy
                }))).ToHtmlString());

        return Collapse(WebUtility.HtmlDecode(html));
    }
}
