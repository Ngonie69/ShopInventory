using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;
using ShopInventory.Web.Components;
using ShopInventory.Web.Components.Pages;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;
using static ShopInventory.Tests.ShopAndVendingPhonePageTests;
using Error = ErrorOr.Error;

namespace ShopInventory.Tests;

/// <summary>
/// The staff pages that show an invoice's money. SAP states a ZiG invoice in US dollars unless it is asked for in
/// ZiG, and these pages used to print that figure as ZiG.
/// </summary>
/// <remarks>
/// The ZiG invoice here is ZiG 2,772.00 at a rate of 30, USD 92.40, half of it paid. The other is USD 50.00.
/// </remarks>
public sealed class InvoiceAmountCurrencyPageTests
{
    private const int ZigEntry = 1;
    private const int UsdEntry = 2;

    // ── /invoices ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_invoice_list_says_its_dollars_are_dollars()
    {
        await using var page = await OpenInvoicesAsync();

        Assert.Equal(["ZiG", "USD 12.40", "USD 92.40"], MoneyCells(Plain(page.Html), ZigEntry));
        Assert.Equal(["USD", "USD 0.00", "USD 50.00"], MoneyCells(Plain(page.Html), UsdEntry));
        Assert.DoesNotContain("ZiG 92.40", Plain(page.Html));
    }

    /// <summary>The details ask for ZiG, so the prices, the totals and the credit notes are all in one currency.</summary>
    [Fact]
    public async Task The_details_of_a_ZiG_invoice_are_all_in_ZiG()
    {
        await using var page = await OpenInvoicesAsync(credits: [Credit(400m, "ZiG"), Credit(9_999m, "ZiG", CreditNoteStatus.Cancelled)]);

        var html = Plain(await page.PressAsync("ViewInvoice", ZigEntry));

        Assert.Equal("ZiG 2,772.00", Text(html, "ivx-total-value"));
        Assert.Equal("ZiG 2,772.00", Text(html, "nmb-lead-total"));
        Assert.Contains("<strong>ZiG 400.00</strong>", html);
        Assert.DoesNotContain("ZiG 92.40", html);

        var credit = Plain(await page.PressAsync("OpenCreateCreditNoteModal"));
        Assert.Contains("ZiG 400.00.", credit);
        Assert.Contains("Remaining creditable amount: ZiG 2,372.00.", credit);

        page.Set("showCreateCreditNoteModal", false);
        page.Set("showCancelInvoiceModal", true);
        var cancel = Plain(await page.DrawAsync());
        Assert.Contains("<strong>ZiG 2,772.00</strong>", cancel);
        Assert.Contains("Credit the remaining ZiG 2,372.00 with", cancel);
    }

    /// <summary>A ZiG 400.00 credit used to be taken from USD 92.40, which left nothing and locked the invoice.</summary>
    [Fact]
    public async Task A_credit_in_ZiG_does_not_use_up_an_invoice_in_dollars()
    {
        await using var page = await OpenInvoicesAsync(credits: [Credit(400m, "ZiG")], statesZig: false);

        var html = Plain(await page.PressAsync("ViewInvoice", ZigEntry));

        Assert.Equal("USD 92.40", Text(html, "ivx-total-value"));
        Assert.Contains("<strong>ZiG 400.00</strong>", html);
        Assert.DoesNotContain("Fully credited", html);

        var credit = Plain(await page.PressAsync("OpenCreateCreditNoteModal"));
        Assert.Contains("ZiG 400.00.", credit);
        Assert.DoesNotContain("Remaining creditable amount", credit);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(50, true)]
    public async Task A_dollar_invoice_is_fully_credited_once_its_credits_reach_its_total(int credited, bool full)
    {
        await using var page = await OpenInvoicesAsync(credits: [Credit(credited, "USD")]);

        var html = Plain(await page.PressAsync("ViewInvoice", UsdEntry));

        Assert.Equal("USD 50.00", Text(html, "ivx-total-value"));
        Assert.Contains($"<strong>USD {credited}.00</strong>", html);
        Assert.Equal(full, html.Contains("Fully credited"));
    }

    [Fact]
    public async Task Invoices_picked_to_fiscalise_together_are_one_total_in_dollars()
    {
        await using var page = await OpenInvoicesAsync();
        page.Set("bulkQueue", new List<InvoiceDto> { Listed(ZigEntry), Listed(UsdEntry) });

        Assert.Equal("USD 142.40", page.Get("BulkTotalsLabel"));
    }

    /// <summary>Fiscalising reads the invoice again, for the row in dollars and for the open details in ZiG.</summary>
    [Fact]
    public async Task Fiscalising_leaves_the_row_in_dollars_and_the_details_in_ZiG()
    {
        await using var page = await OpenInvoicesAsync();
        await page.PressAsync("ViewInvoice", ZigEntry);

        var html = Plain(await page.PressAsync("RecordFiscalOutcomeAsync", page.Get("selectedInvoice")!,
            FiscalRetryResult.From(780001, new FiscalizationResult { Success = true })));

        Assert.Equal(["ZiG", "USD 12.40", "USD 92.40"], MoneyCells(html, ZigEntry));
        Assert.Equal("ZiG 2,772.00", Text(html, "ivx-total-value"));
    }

    // ── /pods ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, "ZiG 2,772.00", "ZiG 1,386.00")]
    [InlineData(false, "USD 92.40", "USD 46.20")]
    public async Task The_pod_lookup_names_the_currency_the_amounts_came_in(bool statesZig, string total, string half)
    {
        await using var page = await Host<ProofOfDelivery>.OpenAsync("PodOperator", services =>
        {
            services.AddSingleton(Nothing<IPodService>());
            services.AddSingleton(Invoices(statesZig));
            services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
            services.AddSingleton(new BrowserUploads(NullLogger<BrowserUploads>.Instance));
        });
        page.Set("uploadDocNum", 780000 + ZigEntry);

        var html = Plain(await page.PressAsync("LookupInvoice"));

        // The phone's line, the total, and the foot of the lines.
        Assert.Equal(3, Regex.Matches(html, $">{Regex.Escape(total)}<").Count);
        Assert.Contains($"<div class=\"podx-dd\">{half}</div>", html);
        Assert.Contains($"Balance: {half}<", html);
    }

    // ── /pod-dashboard and /pod-report ──────────────────────────────────────

    [Fact]
    public async Task The_pod_dashboard_values_a_ZiG_invoice_in_dollars()
    {
        await using var page = await Host<PodDashboard>.OpenAsync("PodOperator", services =>
        {
            services.AddSingleton<PageLifetime>();
            services.AddSingleton(Pods());
            services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
        });

        // The page loads after its first render, which this renderer never reports.
        var html = Plain(await page.PressAsync("LoadAsync"));

        Assert.Equal(["Value", "$92", "$50"], Texts(html, "pdo-row-value"));
        Assert.DoesNotContain("ZIG", html);
    }

    [Fact]
    public async Task The_pod_report_states_and_adds_up_dollars()
    {
        await using var page = await OpenPodReportAsync();
        var html = Plain(await page.DrawAsync());

        Assert.Equal(["USD 92.40", "USD 50.00", "USD 7.60"], AmountCells(html));
        // Three invoices raised in three spellings of two currencies, and one figure.
        Assert.Contains("USD 150.00 at risk", html);
        Assert.Equal(["ZiG", "ZiG"], Regex.Matches(html, "Raised in (\\w+)<").Select(match => match.Groups[1].Value));
        Assert.DoesNotContain("ZiG 92.40", html);
    }

    /// <summary>The filter is still by the currency an invoice was raised in, and both spellings of ZiG are one.</summary>
    [Fact]
    public async Task The_pod_report_filters_by_the_currency_an_invoice_was_raised_in()
    {
        await using var page = await OpenPodReportAsync();
        var options = ((IEnumerable)page.Get("CurrencyFilterOptions")!).Cast<NocturneSelectOption<string>>();
        Assert.Equal([("all", "All currencies"), ("USD", "USD"), ("ZIG", "ZiG")], options.Select(option => (option.Value, option.Label)));

        page.Set("currencyFilter", "ZIG");
        var html = Plain(await page.DrawAsync());

        Assert.Equal(["USD 92.40", "USD 7.60"], AmountCells(html));
        Assert.Contains("USD 100.00 at risk", html);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static Task<Host<Invoices>> OpenInvoicesAsync(List<CreditNoteDto>? credits = null, bool statesZig = true) =>
        Host<Invoices>.OpenAsync("Admin", services =>
        {
            services.AddSupplyValueFromQueryProvider();
            services.AddSingleton<PageLifetime>();
            services.AddSingleton(Invoices(statesZig));
            services.AddSingleton(StubProxy.For<ICreditNoteService>((_, _) => Task.FromResult<CreditNotesByInvoiceResponse?>(new()
            {
                HasExistingCreditNotes = credits is not null,
                CreditNotes = credits ?? []
            })));
            services.AddSingleton(StubProxy.For<IAppSettingsProvider>((_, _) => 10));
            services.AddSingleton(StubProxy.For<IAuditService>((_, _) => Task.CompletedTask));
            services.AddMudServices();
            services.AddSingleton(StubProxy.For<IMediator>((method, _) => Refused(method.ReturnType.GetGenericArguments()[0])));
        });

    private static async Task<Host<PodUploadReport>> OpenPodReportAsync()
    {
        var page = await Host<PodUploadReport>.OpenAsync("Admin", services =>
        {
            services.AddSingleton(Pods());
            services.AddSingleton(StubProxy.Unused<IReportExportService>());
            services.AddSingleton(StubProxy.For<IDeliveryRouteDirectory>((_, _) => Task.FromResult<RouteMap?>(null)));
        });
        page.Set("report", Report());
        page.Set("sortKey", "amount");
        page.Set("sortAscending", false);
        return page;
    }

    /// <summary>The API: dollars from the list, and from the other reads unless they are asked for ZiG and can give it.</summary>
    private static IInvoiceService Invoices(bool statesZig) => StubProxy.For<IInvoiceService>((method, args) => method.Name switch
    {
        nameof(IInvoiceService.GetInvoicesAsync) => Task.FromResult<InvoiceListResponse?>(new()
        {
            TotalCount = 2,
            Invoices = [Listed(ZigEntry), Listed(UsdEntry)]
        }),
        nameof(IInvoiceService.GetInvoiceByDocEntryAsync) => One((int)args![0]!, (bool)args[1]!, statesZig),
        nameof(IInvoiceService.GetInvoiceByDocNumAsync) => One((int)args![0]! - 780000, (bool)args[1]!, statesZig),
        _ => null
    });

    private static Task<InvoiceDto?> One(int docEntry, bool inZig, bool statesZig) =>
        Task.FromResult<InvoiceDto?>(inZig && statesZig && docEntry == ZigEntry ? InZig() : Listed(docEntry));

    private static InvoiceDto Listed(int docEntry) => docEntry == ZigEntry
        ? new()
        {
            DocEntry = ZigEntry, DocNum = 780001, CardCode = "SHOPZ", CardName = "Hillside ZiG", DocCurrency = "ZiG",
            DocTotal = 92.40m, VatSum = 12.40m, PaidToDate = 46.20m, Lines = [Line(80m)]
        }
        : new()
        {
            DocEntry = UsdEntry, DocNum = 780002, CardCode = "SHOPU", CardName = "Hillside USD", DocCurrency = "USD",
            DocTotal = 50m, Lines = [Line(50m)]
        };

    private static InvoiceDto InZig()
    {
        var invoice = Listed(ZigEntry);
        (invoice.AmountsCurrency, invoice.DocTotal, invoice.VatSum, invoice.PaidToDate) = ("ZiG", 2772m, 372m, 1386m);
        invoice.Lines = [Line(2400m)];
        return invoice;
    }

    private static InvoiceLineDto Line(decimal total) =>
        new() { ItemCode = "MOZ-1KG", ItemDescription = "Mozzarella", Quantity = 12m, UnitPrice = 200m, LineTotal = total };

    private static CreditNoteDto Credit(decimal total, string currency, CreditNoteStatus status = CreditNoteStatus.Approved) => new()
    {
        CreditNoteNumber = "CN-1", CardCode = "SHOPZ", Currency = currency, DocTotal = total, Status = status
    };

    private static IPodService Pods() => StubProxy.For<IPodService>((method, _) => method.Name switch
    {
        nameof(IPodService.GetPodUploadStatusAsync) => Task.FromResult<PodUploadStatusReport?>(Report(2)),
        nameof(IPodService.GetPodDashboardAsync) => Task.FromResult<PodDashboardModel?>(new()),
        _ => null
    });

    private static PodUploadStatusReport Report(int invoices = 3)
    {
        var date = DateTime.Today.ToString("yyyy-MM-dd");
        List<PodUploadStatusItem> items =
        [
            new() { DocEntry = 1, DocNum = 780001, DocDate = date, CardCode = "SHOPZ", CardName = "Hillside ZiG", DocCurrency = "ZiG", DocTotal = 92.40m },
            new() { DocEntry = 2, DocNum = 780002, DocDate = date, CardCode = "SHOPU", CardName = "Hillside USD", DocCurrency = "USD", DocTotal = 50m },
            new() { DocEntry = 3, DocNum = 780003, DocDate = date, CardCode = "SHOPZ", CardName = "Hillside ZiG", DocCurrency = "ZWG", DocTotal = 7.60m }
        ];
        return new() { FromDate = date, ToDate = date, TotalInvoices = invoices, PendingCount = invoices, Items = items[..invoices] };
    }

    /// <summary>The page's amounts are held on one line by a space that does not break.</summary>
    private static string Plain(string html) => html.Replace('\u00A0', ' ');

    /// <summary>What the invoice was raised in, its VAT and its total, from its row in the list.</summary>
    private static string[] MoneyCells(string html, int docEntry)
    {
        var row = html.Split("<tr").Single(part => part.Contains($"aria-label=\"View invoice {780000 + docEntry}\""));
        return [.. Regex.Matches(row, "<td class=\"(?:ivx-curr|ivx-num[^\"]*)\">([^<]*)</td>").Select(match => match.Groups[1].Value)];
    }

    private static string[] AmountCells(string html) =>
        [.. Regex.Matches(html, "podr-cell podr-amount\" role=\"cell\">\\s*<span class=\"podr-strong\">\\s*([^<]*?)\\s*</span>").Select(match => match.Groups[1].Value)];

    private static string Text(string html, string cssClass) => Assert.Single(Texts(html, cssClass));

    private static string[] Texts(string html, string cssClass) =>
        [.. Regex.Matches(html, $"class=\"{cssClass}\">([^<]*)<").Select(match => match.Groups[1].Value.Trim())];

    private static object? Refused(Type answer) => typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(answer).Invoke(null,
        [answer.GetMethod("From", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [new List<Error> { Error.Failure(description: "Not today.") }])]);
}
