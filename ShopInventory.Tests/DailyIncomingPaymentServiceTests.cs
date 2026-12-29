using System.Net;
using ClosedXML.Excel;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Pins the rule the business asked for: one incoming payment per business partner per day for each method
/// of payment, posted at 17:00, settling every invoice that customer had posted by then, and no invoice
/// with a payment of its own.
/// </summary>
/// <remarks>
/// SAP has no idempotency for a payment, so most of these are about never sending one twice: a second
/// pass the same day, a lost reply, a refusal, and a day that never posted.
/// </remarks>
public sealed class DailyIncomingPaymentServiceTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 9, 14);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly FakeSap _sap = new();
    private readonly List<(string To, string Subject, string Body, List<(byte[] Content, string FileName, string MimeType)> Attachments)> _emails = [];
    private bool _emailDelivers = true;
    private int _nextReference = 1;

    public DailyIncomingPaymentServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = NewContext();
        _context.Database.EnsureCreated();

        GivenMapping("BP-1", "700300", "701100");
        GivenMapping("BP-2", "700610", "701100");
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    /// <summary>CAT is UTC+2 all year, so 17:05 CAT is 15:05 UTC.</summary>
    private static DateTime Cat(DateTime day, int hour, int minute) =>
        DateTime.SpecifyKind(day.Date.AddHours(hour - 2).AddMinutes(minute), DateTimeKind.Utc);

    [Fact]
    public async Task Every_invoice_a_customer_had_posted_by_17_00_goes_on_its_methods_payment()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Ecocash, 10m, postedAt: Cat(Day, 16, 59));
        await GivenConsolidationAsync("BP-1", docEntry: 103, total: 50m, postedAt: Cat(Day, 16, 46));
        await GivenSaleAsync("BP-2", docEntry: 201, TenderTypes.Cash, 7m, postedAt: Cat(Day, 12, 0), source: SaleSourceSystems.Vending);

        var result = await Run(Cat(Day, 17, 0));

        Assert.Equal(3, result.Created);
        Assert.Equal(3, result.Posted);
        Assert.Equal(3, _sap.CreateCalls);

        var cash = _sap.For("BP-1", TenderTypes.Cash);
        Assert.Equal([101, 103], cash.Request.PaymentInvoices!.Select(line => line.DocEntry).Order());
        Assert.Equal(75m, cash.Request.CashSum);
        Assert.Equal(0m, cash.Request.TransferSum);
        Assert.Equal("2026-09-14", cash.Request.DocDate);

        var ecocash = _sap.For("BP-1", TenderTypes.Ecocash);
        Assert.Equal(102, Assert.Single(ecocash.Request.PaymentInvoices!).DocEntry);
        Assert.Equal(0m, ecocash.Request.CashSum);
        Assert.Equal(10m, ecocash.Request.TransferSum);
        Assert.Equal("2026-09-14", ecocash.Request.DocDate);

        // Every invoice points at the payment that settled it.
        var sales = await _context.DesktopSales.AsNoTracking().Where(sale => sale.CardCode == "BP-1" && sale.ConsolidationId == null).ToListAsync();
        Assert.All(sales, sale =>
        {
            Assert.Equal(DesktopSalePaymentStatuses.Posted, sale.PaymentStatus);
            Assert.Equal((sale.PaymentMethod == TenderTypes.Cash ? cash : ecocash).Payment.DocNum, sale.PaymentSapDocNum);
        });

        var consolidation = await _context.SaleConsolidations.AsNoTracking().SingleAsync();
        Assert.Equal(DesktopSalePaymentStatuses.Posted, consolidation.PaymentStatus);
        Assert.Equal(cash.Payment.DocNum, consolidation.PaymentSapDocNum);
    }

    // ---- A sale paid several ways ----------------------------------------------------------------------

    [Fact]
    public async Task A_sale_paid_two_ways_is_settled_by_two_payments()
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Cash, 5m, postedAt: Cat(Day, 9, 5));

        var result = await Run(Cat(Day, 17, 0));

        Assert.Equal(2, result.Posted);
        Assert.Equal(65m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        var ecocash = Assert.Single(_sap.For("BP-1", TenderTypes.Ecocash).Request.PaymentInvoices!);
        Assert.Equal((101, 40m), (ecocash.DocEntry, ecocash.SumApplied));
        Assert.Equal(100m, _sap.Invoices[101].PaidToDate);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);
    }

    [Fact]
    public async Task A_sale_is_settled_only_once_every_method_has_posted()
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        _sap.Decide = request => request.TransferSum > 0m ? CreateOutcome.Refuse : null;

        var first = await Run(Cat(Day, 17, 0));

        Assert.Equal((1, 1), (first.Posted, first.Failed));
        Assert.Equal(DesktopSalePaymentStatuses.PartlyPosted, (await Reload(sale)).PaymentStatus);

        _sap.Decide = null;
        var retry = await Run(Cat(Day, 17, 10));

        Assert.Equal((0, 1), (retry.Created, retry.Posted));
        Assert.Equal(100m, _sap.Invoices[101].PaidToDate);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);
    }

    [Fact]
    public async Task Only_the_method_that_never_posted_goes_to_the_next_day()
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        _sap.Decide = request => request.TransferSum > 0m ? CreateOutcome.Refuse : null;
        await Run(Cat(Day, 17, 0));

        _sap.Decide = null;
        var nextDay = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal((1, 1, 1), (nextDay.Released, nextDay.Created, nextDay.Posted));
        Assert.Equal(2, _sap.Held.Count);
        var ecocash = _sap.For("BP-1", TenderTypes.Ecocash).Request;
        Assert.Equal("2026-09-15", ecocash.DocDate);
        Assert.Equal(40m, Assert.Single(ecocash.PaymentInvoices!).SumApplied);
        Assert.Equal(100m, _sap.Invoices[101].PaidToDate);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);

        var third = await Run(Cat(Day.AddDays(2), 17, 0));
        Assert.Equal(0, third.Created);
    }

    [Fact]
    public async Task A_credit_on_a_sale_paid_two_ways_comes_off_both_payments_in_proportion()
    {
        await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        // A 20.00 return was credited against it at the counter.
        _sap.Invoices[101].PaidToDate = 20m;

        await Run(Cat(Day, 17, 0));

        Assert.Equal(48m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        Assert.Equal(32m, _sap.For("BP-1", TenderTypes.Ecocash).Request.TransferSum);
        Assert.Equal(100m, _sap.Invoices[101].PaidToDate);

        var stored = await _context.DailyIncomingPayments.AsNoTracking().ToListAsync();
        Assert.Equal(48m, stored.Single(payment => payment.Method == TenderTypes.Cash).CashSum);
        Assert.Equal(32m, stored.Single(payment => payment.Method == TenderTypes.Ecocash).TransferSum);
    }

    [Theory]
    [InlineData(CreateOutcome.CommitThenLoseReply)]
    [InlineData(CreateOutcome.LoseRequest)]
    public async Task A_lost_reply_on_one_method_neither_stops_nor_repeats_the_other(CreateOutcome outcome)
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        _sap.Invoices[101].PaidToDate = 20m;
        _sap.Decide = request => request.CashSum > 0m ? outcome : null;

        var first = await Run(Cat(Day, 17, 0));

        Assert.Equal((1, 1), (first.Unresolved, first.Posted));
        Assert.Equal(DesktopSalePaymentStatuses.PartlyPosted, (await Reload(sale)).PaymentStatus);

        _sap.Decide = null;
        await Run(Cat(Day, 17, 20));

        Assert.Equal(2, _sap.Held.Count);
        Assert.Equal(48m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        Assert.Equal(32m, _sap.For("BP-1", TenderTypes.Ecocash).Request.TransferSum);
        Assert.Equal(100m, _sap.Invoices[101].PaidToDate);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);
    }

    [Fact]
    public async Task A_consolidated_invoice_partly_settled_in_SAP_is_left_off_every_methods_payment()
    {
        await GivenConsolidationAsync("BP-1", docEntry: 103, total: 60m, postedAt: Cat(Day, 16, 46), ecocash: 40m);
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.Invoices[103].PaidToDate = 50m;

        var result = await Run(Cat(Day, 17, 0));

        // The Ecocash payment had only that invoice.
        Assert.Equal((1, 1), (result.Posted, result.NothingToPay));
        Assert.Equal(101, Assert.Single(Assert.Single(_sap.Held).Request.PaymentInvoices!).DocEntry);
        var consolidation = await _context.SaleConsolidations.AsNoTracking().SingleAsync();
        Assert.Equal(DesktopSalePaymentStatuses.NeedsReview, consolidation.PaymentStatus);
        Assert.Contains("owes 50.00 but its sales paid 100.00", consolidation.LastError);
    }

    [Fact]
    public async Task A_consolidated_invoice_paid_two_ways_is_settled_by_two_payments()
    {
        await GivenConsolidationAsync("BP-1", docEntry: 103, total: 60m, postedAt: Cat(Day, 16, 46), ecocash: 40m);

        await Run(Cat(Day, 17, 0));

        Assert.Equal(60m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        Assert.Equal(40m, _sap.For("BP-1", TenderTypes.Ecocash).Request.TransferSum);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await _context.SaleConsolidations.AsNoTracking().SingleAsync()).PaymentStatus);
    }

    // ---- Payments claimed before the methods were split --------------------------------------------------

    [Fact]
    public async Task A_payment_claimed_before_the_split_posts_as_it_was_on_one_document()
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        await GivenUnsplitPaymentAsync("BP-1", sale, cash: 60m, transfer: 40m);

        var result = await Run(Cat(Day, 17, 10));

        Assert.Equal((0, 1), (result.Created, result.Posted));
        var request = Assert.Single(_sap.Held).Request;
        Assert.Equal((60m, 40m), (request.CashSum, request.TransferSum));
        Assert.StartsWith("DAYPAY-20260914-BP-1: daily payment for 1 invoice(s)", request.Remarks);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);
    }

    [Fact]
    public async Task A_payment_claimed_before_the_split_that_never_posted_is_split_the_next_day()
    {
        var sale = await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));
        await GivenUnsplitPaymentAsync("BP-1", sale, cash: 60m, transfer: 40m);

        var result = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal((1, 2, 2), (result.Released, result.Created, result.Posted));
        Assert.Equal(60m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        Assert.Equal(40m, _sap.For("BP-1", TenderTypes.Ecocash).Request.TransferSum);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(sale)).PaymentStatus);
    }

    [Fact]
    public async Task A_sale_posted_after_17_00_goes_on_the_next_days_payment()
    {
        var late = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 17, 30));

        var sameEvening = await Run(Cat(Day, 17, 35));
        Assert.Equal(0, sameEvening.Created);
        Assert.Equal(0, _sap.CreateCalls);

        await Run(Cat(Day.AddDays(1), 17, 0));

        var held = Assert.Single(_sap.Held);
        Assert.Equal("2026-09-15", held.Request.DocDate);
        Assert.Equal(101, Assert.Single(held.Request.PaymentInvoices!).DocEntry);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(late)).PaymentStatus);
    }

    [Fact]
    public async Task An_invoice_posted_late_is_paid_though_its_sale_is_older_than_the_lookback()
    {
        // Sold on the 4th, signed and posted on the 14th once the fiscal device was back. The 4th is
        // outside the seven-day lookback, and before, the invoice was never put on a payment.
        var late = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m,
            postedAt: Cat(Day, 9, 0), docDate: Day.AddDays(-10));

        await Run(Cat(Day, 17, 0));

        var held = Assert.Single(_sap.Held);
        Assert.Equal("2026-09-14", held.Request.DocDate);
        Assert.Equal(101, Assert.Single(held.Request.PaymentInvoices!).DocEntry);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(late)).PaymentStatus);
    }

    [Fact]
    public async Task An_invoice_posted_late_is_left_for_finance_past_the_outage_limit()
    {
        var late = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m,
            postedAt: Cat(Day, 9, 0), docDate: Day.AddDays(-31));

        await Run(Cat(Day, 17, 0));

        Assert.Equal(0, _sap.CreateCalls);
        Assert.Null((await Reload(late)).PaymentStatus);
    }

    [Fact]
    public async Task An_old_invoice_posted_long_ago_is_still_left_for_finance()
    {
        // Posted on the 5th and dated the 4th: outside the lookback on both counts. Whatever kept it off
        // that week's payments, a person has dealt with it since.
        var old = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m,
            postedAt: Cat(Day.AddDays(-9), 9, 0), docDate: Day.AddDays(-10));

        await Run(Cat(Day, 17, 0));

        Assert.Equal(0, _sap.CreateCalls);
        Assert.Null((await Reload(old)).PaymentStatus);
    }

    [Fact]
    public async Task A_pass_before_17_00_does_not_pay_todays_invoices()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));

        var result = await Run(Cat(Day, 16, 55));

        Assert.Equal(0, result.Created);
        Assert.Equal(0, _sap.CreateCalls);
    }

    // ---- G/L accounts ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_payment_posts_to_its_partners_mapped_accounts_and_records_them()
    {
        await GivenSaleAsync("BP-2", docEntry: 201, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-2", docEntry: 202, TenderTypes.Ecocash, 10m, postedAt: Cat(Day, 9, 5));

        await Run(Cat(Day, 17, 0));

        var cash = _sap.For("BP-2", TenderTypes.Cash).Request;
        Assert.Equal(("700610", null), (cash.CashAccount, cash.TransferAccount));
        var ecocash = _sap.For("BP-2", TenderTypes.Ecocash).Request;
        Assert.Equal((null, "701100"), (ecocash.CashAccount, ecocash.TransferAccount));

        // One SAP Reference finds the day; the Remarks tell its payments apart.
        Assert.All(_sap.Held, held => Assert.Equal("DAYPAY-20260914-BP-2", held.Request.CounterReference));

        var payments = await _context.DailyIncomingPayments.AsNoTracking().ToListAsync();
        Assert.Equal("700610", payments.Single(payment => payment.Method == TenderTypes.Cash).CashAccount);
        Assert.Equal("701100", payments.Single(payment => payment.Method == TenderTypes.Ecocash).TransferAccount);
    }

    [Fact]
    public async Task A_partner_with_no_mapping_is_not_paid_and_its_invoices_stay_open()
    {
        // No mapping means no switch to turn on. SAP's default cash account is 700300, the factory's, so
        // claiming these would also risk posting them there.
        var sale = await GivenSaleAsync("BP-9", docEntry: 901, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));

        var unmapped = await Run(Cat(Day, 17, 0));

        Assert.Equal(0, unmapped.Created);
        Assert.Equal(0, _sap.CreateCalls);
        Assert.Empty(await _context.DailyIncomingPayments.AsNoTracking().ToListAsync());
        Assert.Null((await Reload(sale)).PaymentStatus);

        GivenMapping("BP-9", "701500", "701100");
        var mapped = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal(1, mapped.Posted);
        var request = Assert.Single(_sap.Held).Request;
        Assert.Equal("701500", request.CashAccount);
        Assert.Equal(901, Assert.Single(request.PaymentInvoices!).DocEntry);
    }

    [Fact]
    public async Task Only_switched_on_partners_are_paid()
    {
        GivenMapping("BP-2", "700610", "701100", isActive: false);
        var off = await GivenSaleAsync("BP-2", docEntry: 201, TenderTypes.Cash, 30m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));

        var result = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, result.Created);
        Assert.Equal(0, result.Held);
        Assert.Equal("BP-1", Assert.Single(_sap.Held).Request.CardCode);
        Assert.Null((await Reload(off)).PaymentStatus);
    }

    [Fact]
    public async Task Switching_a_partner_on_pays_its_open_invoices_within_the_lookback()
    {
        GivenMapping("BP-1", "700300", "701100", isActive: false);
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));

        await Run(Cat(Day, 17, 0));
        Assert.Equal(0, _sap.CreateCalls);

        GivenMapping("BP-1", "700300", "701100", isActive: true);
        var result = await Run(Cat(Day.AddDays(2), 17, 0));

        Assert.Equal(1, result.Posted);
        Assert.Equal(101, Assert.Single(Assert.Single(_sap.Held).Request.PaymentInvoices!).DocEntry);
    }

    [Fact]
    public async Task Switching_a_partner_on_leaves_its_earlier_invoices_for_finance()
    {
        // The cashier posted the 14th's receipt on account, so SAP still shows the invoice unpaid. Paying it
        // again would book that cash twice.
        GivenMapping("BP-1", "700300", "701100", paysFrom: Day.AddDays(1));
        var before = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Cash, 40m, postedAt: Cat(Day.AddDays(1), 9, 0));
        await GivenConsolidationAsync("BP-1", docEntry: 103, total: 15m, postedAt: Cat(Day, 10, 0));

        var result = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal(1, result.Posted);
        Assert.Equal(102, Assert.Single(Assert.Single(_sap.Held).Request.PaymentInvoices!).DocEntry);
        Assert.Null((await Reload(before)).PaymentStatus);
        Assert.Equal(0, await _context.DailyIncomingPaymentLines.CountAsync(line => line.InvoiceDocEntry != 102));
    }

    [Fact]
    public async Task An_online_van_sale_counts_from_its_CAT_day_when_set_against_the_switch_on_date()
    {
        GivenMapping("VAN008", "700610", "700610", DailyPaymentRun.Vans, paysFrom: Day.AddDays(1));
        // 23:00 CAT on the 14th: the day before the switch. 00:30 CAT on the 15th is the 14th in UTC.
        await GivenReservationAsync("VAN008", docEntry: 821, netValue: 10m, invoiceTotal: 10m, tender: TenderTypes.Cash, confirmedAt: Cat(Day, 23, 0));
        await GivenReservationAsync("VAN008", docEntry: 822, netValue: 20m, invoiceTotal: 20m, tender: TenderTypes.Cash, confirmedAt: Cat(Day.AddDays(1), 0, 31));

        await Run(Cat(Day.AddDays(1), 20, 0));

        Assert.Equal(822, Assert.Single(Assert.Single(_sap.Held).Request.PaymentInvoices!).DocEntry);
    }

    [Fact]
    public async Task A_payment_claimed_before_its_partner_was_switched_off_is_held()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.NextCreate = CreateOutcome.Refuse;
        await Run(Cat(Day, 17, 0));

        GivenMapping("BP-1", "700300", "701100", isActive: false);
        var result = await Run(Cat(Day, 17, 10));

        Assert.Equal(1, result.Held);
        var pending = await _context.DailyIncomingPayments.AsNoTracking().SingleAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Pending, pending.Status);
        Assert.Contains("switched off", pending.LastError);
    }

    [Fact]
    public async Task A_swipe_is_banked_to_the_electronic_account_on_a_payment_of_its_own()
    {
        var swipe = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Swipe, 40m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Ecocash, 12.50m, postedAt: Cat(Day, 9, 5));
        await GivenSaleAsync("BP-1", docEntry: 103, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 10));

        await Run(Cat(Day, 17, 0));

        Assert.Equal(3, _sap.Held.Count);
        Assert.Equal(25m, _sap.For("BP-1", TenderTypes.Cash).Request.CashSum);
        Assert.Equal(12.50m, _sap.For("BP-1", TenderTypes.Ecocash).Request.TransferSum);

        var request = _sap.For("BP-1", TenderTypes.Swipe).Request;
        Assert.Equal(40m, request.TransferSum);
        Assert.Equal(0m, request.CreditSum);
        Assert.Equal("701100", request.TransferAccount);
        Assert.Equal(DesktopSalePaymentStatuses.Posted, (await Reload(swipe)).PaymentStatus);
    }

    // ---- Vans ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_vans_invoices_are_paid_by_the_20_00_run_not_the_17_00_one()
    {
        GivenMapping("VAN008", "700610", "700610", DailyPaymentRun.Vans);
        await GivenSaleAsync("VAN008", docEntry: 801, TenderTypes.Cash, 30m, postedAt: Cat(Day, 18, 0), source: SaleSourceSystems.VanSales);
        await GivenSaleAsync("VAN008", docEntry: 802, TenderTypes.Ecocash, 20m, postedAt: Cat(Day, 19, 30), source: SaleSourceSystems.VanSales);

        var shops = await Run(Cat(Day, 17, 0));
        Assert.Equal(0, shops.Created);

        var evening = await Run(Cat(Day, 20, 0));

        Assert.Equal(2, evening.Posted);
        Assert.All(_sap.Held, held => Assert.Equal("2026-09-14", held.Request.DocDate));
        var cash = _sap.For("VAN008", TenderTypes.Cash).Request;
        Assert.Equal(801, Assert.Single(cash.PaymentInvoices!).DocEntry);
        Assert.Equal("700610", cash.CashAccount);
        var ecocash = _sap.For("VAN008", TenderTypes.Ecocash).Request;
        Assert.Equal(802, Assert.Single(ecocash.PaymentInvoices!).DocEntry);
        Assert.Equal("700610", ecocash.TransferAccount);
    }

    [Fact]
    public async Task An_online_van_sale_is_paid_what_its_invoice_owes_not_its_net_reservation_value()
    {
        GivenMapping("VAN008", "700610", "700610", DailyPaymentRun.Vans);
        // Reserved at SAP's net price; the customer paid the invoice's gross total.
        await GivenReservationAsync("VAN008", docEntry: 811, netValue: 86.96m, invoiceTotal: 100m, tender: null, confirmedAt: Cat(Day, 11, 0));
        await GivenReservationAsync("VAN008", docEntry: 812, netValue: 43.48m, invoiceTotal: 50m, tender: TenderTypes.Ecocash, confirmedAt: Cat(Day, 12, 0));
        await GivenReservationAsync("VAN008", docEntry: 813, netValue: 10m, invoiceTotal: 11.50m, tender: TenderTypes.Cash, confirmedAt: Cat(Day, 13, 0));
        _sap.Invoices[813].PaidToDate = 11.50m;

        await Run(Cat(Day, 20, 0));

        var cash = _sap.For("VAN008", TenderTypes.Cash).Request;
        Assert.Equal(811, Assert.Single(cash.PaymentInvoices!).DocEntry);
        Assert.Equal(100m, cash.CashSum);
        var ecocash = _sap.For("VAN008", TenderTypes.Ecocash).Request;
        Assert.Equal(812, Assert.Single(ecocash.PaymentInvoices!).DocEntry);
        Assert.Equal(50m, ecocash.TransferSum);

        // Claimed once: a second evening pass leaves it alone.
        await Run(Cat(Day, 20, 10));
        Assert.Equal(2, _sap.CreateCalls);
    }

    [Fact]
    public async Task A_shop_run_does_not_release_a_vans_payment_that_the_van_run_is_still_working_on()
    {
        GivenMapping("VAN008", "700610", "700610", DailyPaymentRun.Vans);
        await GivenSaleAsync("VAN008", docEntry: 801, TenderTypes.Cash, 30m, postedAt: Cat(Day, 18, 0), source: SaleSourceSystems.VanSales);
        _sap.RefuseAll = true;
        await Run(Cat(Day, 20, 0));

        // The next day at 17:00 the shop run is on the 15th, but the van run is still on the 14th.
        _sap.RefuseAll = false;
        var next = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal(0, next.Released);
        Assert.Equal(1, next.Posted);
        Assert.Equal("2026-09-14", Assert.Single(_sap.Held).Request.DocDate);
    }

    // ---- Email to the people holding the cash ----------------------------------------------------------

    [Fact]
    public async Task The_people_holding_the_cash_are_emailed_once_after_the_payment_posts()
    {
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com, supervisor@example.com");
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Ecocash, 10m, postedAt: Cat(Day, 9, 5));

        var first = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, first.Emailed);
        Assert.Equal(["shop@example.com", "supervisor@example.com"], _emails.Select(email => email.To));
        var body = _emails[0].Body;
        Assert.Contains("DAYPAY-20260914-BP-1", body);
        Assert.Contains("25.00", body);
        Assert.Contains("10.00", body);
        Assert.Contains("700300", body);
        Assert.Contains("701100", body);

        // One message for the day, naming the SAP payment behind each figure.
        Assert.Contains($"SAP payment {_sap.For("BP-1", TenderTypes.Cash).Payment.DocNum}", body);
        Assert.Contains($"SAP payment {_sap.For("BP-1", TenderTypes.Ecocash).Payment.DocNum}", body);

        await Run(Cat(Day, 17, 10));
        Assert.Equal(2, _emails.Count);
        Assert.All(
            await _context.DailyIncomingPayments.AsNoTracking().ToListAsync(),
            payment => Assert.NotNull(payment.EmailSentAtUtc));
    }

    [Fact]
    public async Task A_payment_that_posts_later_is_emailed_on_its_own_and_says_what_it_leaves_out()
    {
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com", cardName: "Factory shop");
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Ecocash, 10m, postedAt: Cat(Day, 9, 5));
        _sap.Decide = request => request.TransferSum > 0m ? CreateOutcome.Refuse : null;
        await Run(Cat(Day, 17, 0));

        var cash = Assert.Single(_emails);
        Assert.Equal("Daily takings posted: Factory shop, Mon 14 Sep 2026 · Cash 25.00 (DAYPAY-20260914-BP-1)", cash.Subject);
        Assert.Contains("Cash to hand in", cash.Body);
        Assert.Contains("Ecocash 10.00 (not in SAP yet)", cash.Body);

        _sap.Decide = null;
        await Run(Cat(Day, 17, 10));

        Assert.Equal(2, _emails.Count);
        Assert.Contains("Ecocash 10.00 (DAYPAY-20260914-BP-1)", _emails[1].Subject);
        // A zero there would read as no cash to hand in.
        Assert.DoesNotContain("Cash to hand in", _emails[1].Body);
        Assert.Contains($"Cash 25.00 (SAP payment {_sap.For("BP-1", TenderTypes.Cash).Payment.DocNum}, sent separately)", _emails[1].Body);
    }

    [Fact]
    public async Task An_invoice_paid_two_ways_is_one_row_of_the_email()
    {
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com");
        await GivenSplitSaleAsync("BP-1", docEntry: 101, Cat(Day, 9, 0), (TenderTypes.Cash, 60m), (TenderTypes.Ecocash, 40m));

        await Run(Cat(Day, 17, 0));

        var email = Assert.Single(_emails);
        Assert.Contains("1 invoice settled", email.Body);
        using var workbook = new XLWorkbook(new MemoryStream(Assert.Single(email.Attachments).Content));
        var sheet = workbook.Worksheet("Invoices");
        const int row = DailyIncomingPaymentWorkbook.HeaderRow + 1;
        Assert.Equal(
            [60m, 40m, 100m],
            Enumerable.Range(7, 3).Select(column => sheet.Cell(row, column).GetValue<decimal>()));
        Assert.Equal(
            $"Cash {_sap.For("BP-1", TenderTypes.Cash).Payment.DocNum} · Ecocash {_sap.For("BP-1", TenderTypes.Ecocash).Payment.DocNum}",
            sheet.Cell(4, 9).GetString());
    }

    [Fact]
    public async Task The_email_names_the_partner_and_carries_every_invoice_in_a_workbook()
    {
        // Till sales carry no customer name, so the name comes from the partner's mapping, its double
        // space closed up. The code itself is never shown as the name.
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com", cardName: "Factory Kefalos shop POS  USD");
        for (var docEntry = 101; docEntry <= 110; docEntry++)
        {
            await GivenSaleAsync("BP-1", docEntry, TenderTypes.Cash, 10m, postedAt: Cat(Day, 9, docEntry - 100));
        }

        var vending = await GivenSaleAsync("BP-1", docEntry: 111, TenderTypes.Ecocash, 2.5m, postedAt: Cat(Day, 12, 0), source: SaleSourceSystems.Vending);

        await Run(Cat(Day, 17, 0));

        var email = Assert.Single(_emails);
        Assert.Equal("Daily takings posted: Factory Kefalos shop POS USD, Mon 14 Sep 2026 · 102.50 (DAYPAY-20260914-BP-1)", email.Subject);
        Assert.Contains("Factory Kefalos shop POS USD", email.Body);
        Assert.DoesNotContain(">BP-1<", email.Body);

        // The email lists the first eight invoices and points at the workbook for the rest.
        Assert.Contains(">108<", email.Body);
        Assert.DoesNotContain(">109<", email.Body);
        Assert.Contains("+ 3 more invoices in the attached workbook", email.Body);
        Assert.Contains("All 11 invoices", email.Body);

        var attachment = Assert.Single(email.Attachments);
        Assert.Equal("Daily takings 14 Sep 2026 - Factory Kefalos shop POS USD.xlsx", attachment.FileName);
        Assert.Equal(DailyIncomingPaymentWorkbook.ContentType, attachment.MimeType);

        using var workbook = new XLWorkbook(new MemoryStream(attachment.Content));
        var sheet = workbook.Worksheet("Invoices");
        const int header = DailyIncomingPaymentWorkbook.HeaderRow;
        Assert.Equal("Daily incoming payment · Factory Kefalos shop POS USD", sheet.Cell(1, 1).GetString());
        Assert.Equal("DAYPAY-20260914-BP-1", sheet.Cell(4, 3).GetString());
        Assert.Equal(700300d, sheet.Cell(5, 3).GetDouble());
        Assert.Equal(2, sheet.Cell(header, 7).Style.Alignment.Indent);
        Assert.Equal(
            ["#", "Invoice no.", "SAP DocEntry", "Invoice date", "Sale reference", "Source", "Cash", "Electronic", "Total"],
            Enumerable.Range(1, 9).Select(column => sheet.Cell(header, column).GetString()));

        // One row per invoice, in invoice order; the vending sale is the last.
        var last = header + 11;
        Assert.Equal(111, sheet.Cell(last, 2).GetValue<int>());
        Assert.Equal(vending.ExternalReferenceId, sheet.Cell(last, 5).GetString());
        Assert.Equal("Vending", sheet.Cell(last, 6).GetString());
        Assert.Equal(Day, sheet.Cell(last, 4).GetDateTime());
        Assert.Equal(0m, sheet.Cell(last, 7).GetValue<decimal>());
        Assert.Equal(2.5m, sheet.Cell(last, 8).GetValue<decimal>());
        Assert.Equal("Shop till", sheet.Cell(header + 1, 6).GetString());

        // Totals follow the filter, and add up to the payment.
        Assert.Equal($"SUBTOTAL(109,I{header + 1}:I{last})", sheet.Cell(last + 1, 9).FormulaA1);
        Assert.Equal(102.5m, sheet.Cell(last + 1, 9).GetValue<decimal>());
        Assert.Equal(100m, sheet.Cell(last + 1, 7).GetValue<decimal>());
        Assert.Equal(header, sheet.SheetView.SplitRow);
    }

    [Fact]
    public async Task An_email_that_did_not_go_is_tried_again_on_the_next_pass()
    {
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com");
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _emailDelivers = false;

        await Run(Cat(Day, 17, 0));

        var payment = await _context.DailyIncomingPayments.AsNoTracking().SingleAsync();
        Assert.Null(payment.EmailSentAtUtc);
        Assert.Contains("shop@example.com", payment.EmailError);

        _emailDelivers = true;
        var retry = await Run(Cat(Day, 17, 10));

        Assert.Equal(1, retry.Emailed);
        payment = await _context.DailyIncomingPayments.AsNoTracking().SingleAsync();
        Assert.NotNull(payment.EmailSentAtUtc);
        Assert.Null(payment.EmailError);
    }

    [Fact]
    public async Task A_payment_posted_before_the_mapping_existed_is_never_emailed()
    {
        GivenMapping("BP-1", "700300", "701100", emails: "shop@example.com");
        _context.DailyIncomingPayments.Add(new DailyIncomingPaymentEntity
        {
            CardCode = "BP-1",
            PaymentDate = Day,
            Reference = "DAYPAY-20260914-BP-1",
            Status = DailyIncomingPaymentStatus.Posted,
            SapDocNum = 89820,
            PostedAtUtc = Cat(Day, 17, 0)
        });
        await _context.SaveChangesAsync();

        await Run(Cat(Day, 17, 10));

        Assert.Empty(_emails);
    }

    [Fact]
    public async Task A_second_pass_the_same_day_never_starts_a_second_payment_for_a_customer()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await Run(Cat(Day, 17, 0));

        // Posted before the cut-off, but only committed here after the 17:00 pass had read.
        var straggler = await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Cash, 5m, postedAt: Cat(Day, 16, 59));

        var retry = await Run(Cat(Day, 17, 10));

        Assert.Equal(0, retry.Created);
        // Left alone, not refused by the unique index. That index is the backstop, and leaning on it
        // would report a failure for every such customer on every retry all evening.
        Assert.Equal(0, retry.Failed);
        Assert.Equal(1, _sap.CreateCalls);
        Assert.Null((await Reload(straggler)).PaymentStatus);

        await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal(2, _sap.CreateCalls);
        Assert.Equal(102, Assert.Single(_sap.Held.Last().Request.PaymentInvoices!).DocEntry);
    }

    [Fact]
    public async Task A_lost_reply_is_adopted_from_SAP_and_never_sent_twice()
    {
        var sale = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.NextCreate = CreateOutcome.CommitThenLoseReply;

        var first = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, first.Unresolved);
        Assert.Equal(DailyIncomingPaymentStatus.Unresolved, (await _context.DailyIncomingPayments.AsNoTracking().SingleAsync()).Status);

        var second = await Run(Cat(Day, 17, 10));

        Assert.Equal(1, second.Adopted);
        Assert.Equal(1, _sap.CreateCalls);

        var payment = await _context.DailyIncomingPayments.AsNoTracking().SingleAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Posted, payment.Status);
        Assert.Equal(_sap.Held.Single().Payment.DocNum, payment.SapDocNum);
        Assert.Equal(payment.SapDocNum, (await Reload(sale)).PaymentSapDocNum);
    }

    [Fact]
    public async Task An_unanswered_post_SAP_does_not_hold_is_sent_again_only_after_the_grace_window()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.NextCreate = CreateOutcome.LoseRequest;

        await Run(Cat(Day, 17, 0));

        // Inside the window a committed payment may simply not be visible yet.
        await Run(Cat(Day, 17, 10));
        Assert.Equal(1, _sap.CreateCalls);

        var afterGrace = await Run(Cat(Day, 17, 20));

        Assert.Equal(2, _sap.CreateCalls);
        Assert.Equal(1, afterGrace.Posted);
        Assert.Single(_sap.Held);
    }

    /// <summary>
    /// A payment whose SAP login failed was never sent, so it is not held for the grace window the way
    /// a lost reply is. It used to be: the marker stayed, the payment went Unresolved, and the day's
    /// settlement waited fifteen minutes over a request SAP never received.
    /// </summary>
    [Fact]
    public async Task A_payment_whose_login_failed_is_not_held_and_posts_on_the_next_run()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.NextCreate = CreateOutcome.LoginFails;

        var failed = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, failed.Failed);
        Assert.Equal(0, failed.Unresolved);
        var pending = await _context.DailyIncomingPayments.AsNoTracking().SingleAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Pending, pending.Status);
        Assert.Null(pending.PostIssuedAtUtc);
        // An outage, not a refusal: the budget is untouched.
        Assert.Equal(0, pending.Attempts);

        // Ten minutes later, inside the window a lost reply would still be waiting out.
        var retried = await Run(Cat(Day, 17, 10));

        Assert.Equal(1, retried.Posted);
        Assert.Equal(2, _sap.CreateCalls);
        Assert.Single(_sap.Held);
    }

    [Fact]
    public async Task A_refused_payment_keeps_its_invoices_and_is_sent_again()
    {
        var sale = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.NextCreate = CreateOutcome.Refuse;

        var refused = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, refused.Failed);
        var pending = await _context.DailyIncomingPayments.AsNoTracking().Include(p => p.Lines).SingleAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Pending, pending.Status);
        Assert.Null(pending.PostIssuedAtUtc);
        Assert.Equal(1, pending.Attempts);
        Assert.Equal(sale.Id, Assert.Single(pending.Lines).DesktopSaleId);

        var retried = await Run(Cat(Day, 17, 10));

        Assert.Equal(1, retried.Posted);
        Assert.Equal(2, _sap.CreateCalls);
        Assert.Single(_sap.Held);
    }

    [Fact]
    public async Task A_day_that_never_posted_hands_its_invoices_to_the_next_days_payment()
    {
        var sale = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.RefuseAll = true;
        await Run(Cat(Day, 17, 0));

        _sap.RefuseAll = false;
        var nextDay = await Run(Cat(Day.AddDays(1), 17, 0));

        Assert.Equal(1, nextDay.Released);
        Assert.Equal(1, nextDay.Posted);

        var rows = await _context.DailyIncomingPayments.AsNoTracking().OrderBy(p => p.PaymentDate).ToListAsync();
        Assert.Equal(DailyIncomingPaymentStatus.Released, rows[0].Status);
        Assert.Equal(DailyIncomingPaymentStatus.Posted, rows[1].Status);

        var held = Assert.Single(_sap.Held);
        Assert.Equal("2026-09-15", held.Request.DocDate);
        Assert.Equal(held.Payment.DocNum, (await Reload(sale)).PaymentSapDocNum);
    }

    [Fact]
    public async Task An_invoice_SAP_shows_settled_is_left_off_and_a_credited_one_pays_only_what_it_owes()
    {
        var settled = await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        await GivenSaleAsync("BP-1", docEntry: 102, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 5));
        _sap.Invoices[101].PaidToDate = 25m;
        // A 10.00 return was credited against it at the counter.
        _sap.Invoices[102].PaidToDate = 10m;

        await Run(Cat(Day, 17, 0));

        var held = Assert.Single(_sap.Held);
        var line = Assert.Single(held.Request.PaymentInvoices!);
        Assert.Equal(102, line.DocEntry);
        Assert.Equal(15m, line.SumApplied);
        Assert.Equal(15m, held.Request.CashSum);

        Assert.Equal(DesktopSalePaymentStatuses.PostedUnconfirmed, (await Reload(settled)).PaymentStatus);
    }

    [Fact]
    public async Task A_customer_whose_every_invoice_is_settled_gets_no_payment()
    {
        await GivenSaleAsync("BP-1", docEntry: 101, TenderTypes.Cash, 25m, postedAt: Cat(Day, 9, 0));
        _sap.Invoices[101].PaidToDate = 25m;

        var result = await Run(Cat(Day, 17, 0));

        Assert.Equal(1, result.NothingToPay);
        Assert.Equal(0, _sap.CreateCalls);
    }

    [Theory]
    // 17:00 CAT exactly is today's cut-off.
    [InlineData(15, 0, "2026-09-14", 15)]
    [InlineData(21, 59, "2026-09-14", 15)]
    // A minute before it, the most recent cut-off passed is yesterday's.
    [InlineData(14, 59, "2026-09-13", 15)]
    // 01:00 CAT on the 15th is 23:00 UTC on the 14th: still the 14th's cut-off.
    [InlineData(23, 0, "2026-09-14", 15)]
    public void The_period_is_the_most_recent_17_00_CAT_that_has_passed(
        int utcHour, int utcMinute, string expectedDate, int expectedCutoffUtcHour)
    {
        var (paymentDate, cutoffUtc) = DailyIncomingPaymentService.PeriodFor(
            DateTime.SpecifyKind(Day.AddHours(utcHour).AddMinutes(utcMinute), DateTimeKind.Utc),
            new TimeSpan(17, 0, 0),
            QuartzConfiguration.CatTimeZone);

        Assert.Equal(DateTime.Parse(expectedDate), paymentDate);
        Assert.Equal(expectedCutoffUtcHour, cutoffUtc.Hour);
        Assert.Equal(paymentDate, cutoffUtc.Date);
    }

    // ---- Harness ------------------------------------------------------------------------------------

    private ApplicationDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

    /// <summary>Each pass gets its own context and service, the way each Quartz firing gets a scope.</summary>
    private async Task<DailyIncomingPaymentRunResult> Run(DateTime utcNow)
    {
        await using var context = NewContext();
        var service = new DailyIncomingPaymentService(
            context,
            _sap.Client,
            new SapCircuitBreakerState(Options.Create(new SAPSettings())),
            Options.Create(new DesktopSalePostingSettings()),
            Email,
            NullLogger<DailyIncomingPaymentService>.Instance);

        return await service.RunAsync(utcNow);
    }

    private IEmailService Email => StubProxy.For<IEmailService>((method, args) =>
    {
        if (method.Name == nameof(IEmailService.SendEmailAsync) && args!.Length == 6)
        {
            if (_emailDelivers)
            {
                _emails.Add(((string)args[0]!, (string)args[1]!, (string)args[2]!,
                    ((List<(byte[], string, string)>?)args[3] ?? []).Select(a => (a.Item1, a.Item2, a.Item3)).ToList()));
            }

            return Task.FromResult(_emailDelivers);
        }

        throw new InvalidOperationException($"Unexpected email call: {method.Name}");
    });

    private void GivenMapping(
        string cardCode,
        string cash,
        string electronic,
        DailyPaymentRun run = DailyPaymentRun.Shops,
        string? emails = null,
        bool isActive = true,
        DateTime? paysFrom = null,
        string? cardName = null)
    {
        using var context = NewContext();
        var mapping = context.IncomingPaymentGlMappings.Find(cardCode);
        if (mapping is null)
        {
            mapping = new IncomingPaymentGlMappingEntity { CardCode = cardCode };
            context.IncomingPaymentGlMappings.Add(mapping);
        }

        mapping.CashAccount = cash;
        mapping.ElectronicAccount = electronic;
        mapping.Run = run;
        mapping.NotifyEmails = emails;
        mapping.IsActive = isActive;
        mapping.PaysFrom = paysFrom;
        mapping.CardName = cardName;
        context.SaveChanges();
    }

    private async Task GivenReservationAsync(
        string cardCode,
        int docEntry,
        decimal netValue,
        decimal invoiceTotal,
        string? tender,
        DateTime confirmedAt)
    {
        _context.StockReservations.Add(new StockReservationEntity
        {
            ExternalReferenceId = $"VAN-ONLINE-{_nextReference++:000000}",
            SourceSystem = SaleSourceSystems.VanSales,
            CardCode = cardCode,
            TotalValue = netValue,
            Currency = "USD",
            PaymentMethod = tender,
            Status = ReservationStatus.Confirmed,
            CreatedAt = confirmedAt.AddMinutes(-1),
            ExpiresAt = confirmedAt.AddHours(1),
            ConfirmedAt = confirmedAt,
            SAPDocEntry = docEntry,
            SAPDocNum = docEntry
        });
        await _context.SaveChangesAsync();

        _sap.Invoices[docEntry] = new Invoice { DocEntry = docEntry, DocNum = docEntry, DocTotal = invoiceTotal, DocCurrency = "USD" };
    }

    private async Task<DesktopSaleEntity> Reload(DesktopSaleEntity sale) =>
        await _context.DesktopSales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);

    private async Task<DesktopSaleEntity> GivenSaleAsync(
        string cardCode,
        int docEntry,
        string tender,
        decimal amount,
        DateTime postedAt,
        string source = SaleSourceSystems.ShopTill,
        int? consolidationId = null,
        DateTime? docDate = null)
    {
        var sale = new DesktopSaleEntity
        {
            ExternalReferenceId = $"KEFSHOP-01-20260914-{_nextReference++:000000}",
            SourceSystem = source,
            CardCode = cardCode,
            DocDate = docDate ?? postedAt.Date,
            TotalAmount = amount,
            Currency = "USD",
            FiscalizationStatus = DesktopSaleFiscalizationStatus.Success,
            ConsolidationStatus = DesktopSaleConsolidationStatus.Consolidated,
            ConsolidationId = consolidationId,
            WarehouseCode = "KEFSHOP",
            PaymentMethod = tender,
            AmountPaid = amount,
            SapDocEntry = consolidationId is null ? docEntry : null,
            SapDocNum = consolidationId is null ? docEntry : null,
            PostedAt = postedAt
        };

        _context.DesktopSales.Add(sale);
        await _context.SaveChangesAsync();

        if (consolidationId is null)
        {
            _sap.Invoices[docEntry] = new Invoice { DocEntry = docEntry, DocNum = docEntry, DocTotal = amount, DocCurrency = "USD" };
        }

        return sale;
    }

    /// <summary>A till sale paid several ways: its header says Split and its payments say how.</summary>
    private async Task<DesktopSaleEntity> GivenSplitSaleAsync(
        string cardCode, int docEntry, DateTime postedAt, params (string Tender, decimal Amount)[] payments)
    {
        var sale = await GivenSaleAsync(cardCode, docEntry, SalePayments.Split, payments.Sum(payment => payment.Amount), postedAt);
        sale.Payments = payments
            .Select((payment, index) => new DesktopSalePaymentEntity { LineNum = index, Tender = payment.Tender, Amount = payment.Amount })
            .ToList();
        await _context.SaveChangesAsync();
        return sale;
    }

    /// <summary>A payment for the day as it was claimed before each method had its own: every tender on it, unsent.</summary>
    private async Task GivenUnsplitPaymentAsync(string cardCode, DesktopSaleEntity sale, decimal cash, decimal transfer)
    {
        _context.DailyIncomingPayments.Add(new DailyIncomingPaymentEntity
        {
            CardCode = cardCode,
            PaymentDate = Day,
            Reference = DailyIncomingPaymentBuilder.DayReferenceFor(Day, cardCode),
            CashSum = cash,
            TransferSum = transfer,
            Lines =
            [
                new DailyIncomingPaymentLineEntity
                {
                    DesktopSaleId = sale.Id,
                    InvoiceDocEntry = sale.SapDocEntry!.Value,
                    CashAmount = cash,
                    TransferAmount = transfer
                }
            ]
        });
        await _context.SaveChangesAsync();
    }

    private async Task GivenConsolidationAsync(
        string cardCode, int docEntry, decimal total, DateTime postedAt, decimal ecocash = 0m)
    {
        var consolidation = new SaleConsolidationEntity
        {
            CardCode = cardCode,
            ConsolidationDate = postedAt.Date,
            SapDocEntry = docEntry,
            SapDocNum = docEntry,
            PostedAt = postedAt,
            Status = ConsolidationStatus.Posted,
            TotalAmount = total + ecocash,
            SaleCount = 1
        };

        _context.SaleConsolidations.Add(consolidation);
        await _context.SaveChangesAsync();

        await GivenSaleAsync(cardCode, docEntry, TenderTypes.Cash, total, postedAt,
            source: SaleSourceSystems.LegacyDesktop, consolidationId: consolidation.Id);
        if (ecocash > 0m)
        {
            await GivenSaleAsync(cardCode, docEntry, TenderTypes.Ecocash, ecocash, postedAt,
                source: SaleSourceSystems.LegacyDesktop, consolidationId: consolidation.Id);
        }

        _sap.Invoices[docEntry] = new Invoice { DocEntry = docEntry, DocNum = docEntry, DocTotal = total + ecocash, DocCurrency = "USD" };
    }

    public enum CreateOutcome
    {
        Succeed,

        /// <summary>SAP commits the payment and the reply never arrives.</summary>
        CommitThenLoseReply,

        /// <summary>The request never reaches SAP, and the caller cannot tell.</summary>
        LoseRequest,

        /// <summary>The client could not log in, so the payment was never sent — and the client says so.</summary>
        LoginFails,

        /// <summary>SAP answers with a refusal.</summary>
        Refuse
    }

    private sealed class FakeSap
    {
        public Dictionary<int, Invoice> Invoices { get; } = new();
        public List<(CreateIncomingPaymentRequest Request, IncomingPayment Payment)> Held { get; } = [];
        public CreateOutcome NextCreate { get; set; } = CreateOutcome.Succeed;
        public bool RefuseAll { get; set; }

        /// <summary>What becomes of one payment by what is on it, whichever order they are sent in; null for the usual.</summary>
        public Func<CreateIncomingPaymentRequest, CreateOutcome?>? Decide { get; set; }

        /// <summary>The one payment SAP holds for a partner's method, told by its Remarks as a person would.</summary>
        public (CreateIncomingPaymentRequest Request, IncomingPayment Payment) For(string cardCode, string method) =>
            Held.Single(held => held.Request.CardCode == cardCode && held.Request.Remarks!.Contains($"daily {method} payment"));

        public int CreateCalls { get; private set; }

        private int _nextDocNum = 9000;

        public ISAPServiceLayerClient Client => StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetIncomingPaymentsByCustomerAsync) when args!.Length == 4 =>
                (object)Task.FromResult(Held
                    .Where(held => held.Payment.CardCode == (string)args[0]!
                                   && held.Payment.DocDate == ((DateTime)args[1]!).ToString("yyyy-MM-dd"))
                    .Select(held => held.Payment)
                    .ToList()),

            nameof(ISAPServiceLayerClient.GetInvoiceBalancesByDocEntriesAsync) =>
                Task.FromResult(((IEnumerable<int>)args![0]!)
                    .Where(Invoices.ContainsKey)
                    .Select(docEntry => Invoices[docEntry])
                    .ToList()),

            nameof(ISAPServiceLayerClient.CreateIncomingPaymentAsync) => Create((CreateIncomingPaymentRequest)args![0]!),

            _ => throw new InvalidOperationException($"Unexpected SAP call: {method.Name}")
        });

        private Task<IncomingPayment> Create(CreateIncomingPaymentRequest request)
        {
            CreateCalls++;
            var outcome = RefuseAll ? CreateOutcome.Refuse : Decide?.Invoke(request) ?? NextCreate;
            NextCreate = CreateOutcome.Succeed;

            if (outcome == CreateOutcome.Refuse)
            {
                throw new SapRequestRejectedException("create the incoming payment", HttpStatusCode.BadRequest, "Refused.");
            }

            if (outcome == CreateOutcome.LoseRequest)
            {
                throw new TimeoutException("The request timed out.");
            }

            if (outcome == CreateOutcome.LoginFails)
            {
                // Marked the way SAPServiceLayerClient.BeforeSendAsync marks it.
                var loginFailure = new HttpRequestException("No connection could be made to the Service Layer.");
                SapFailureClassifier.MarkNotSent(loginFailure);
                throw loginFailure;
            }

            var docNum = _nextDocNum++;
            var payment = new IncomingPayment
            {
                DocEntry = docNum,
                DocNum = docNum,
                CardCode = request.CardCode,
                DocDate = request.DocDate,
                Remarks = request.Remarks,
                Cancelled = "tNO"
            };
            Held.Add((request, payment));

            foreach (var line in request.PaymentInvoices!)
            {
                Invoices[line.DocEntry].PaidToDate += line.SumApplied;
            }

            if (outcome == CreateOutcome.CommitThenLoseReply)
            {
                throw new TimeoutException("The reply was lost.");
            }

            return Task.FromResult(payment);
        }
    }
}
