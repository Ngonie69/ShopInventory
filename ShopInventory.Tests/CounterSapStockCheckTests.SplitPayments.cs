using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Features.DesktopIntegration.Commands.CreateDesktopSale;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// A shop till sale paid several ways, through the real handler: refused while the switch is off,
/// refused before any stock is taken when its payments do not add up, and otherwise stored with its
/// payments and declared to the fiscal platform with them.
/// </summary>
public sealed partial class CounterSapStockCheckTests
{
    private DesktopSaleFiscaliser? _fiscaliser;
    private DesktopSalesSettings _desktopSales = new();
    private Action<CreateDesktopSaleRequest>? _shape;
    private readonly List<IReadOnlyList<FiscalPayment>?> _declared = [];

    /// <summary>One unit of cheese at 8.15 net and 15.5% VAT: 8.15 + 1.26.</summary>
    private const decimal OneCheese = 9.41m;

    [Fact]
    public async Task A_split_sale_is_refused_while_split_payments_are_switched_off()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        _shape = Split((TenderTypes.Cash, null, 5m, 10m), (TenderTypes.Ecocash, "MP1", 4.41m, null));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.SplitPaymentsDisabled", result.FirstError.Code);
        Assert.Equal(ErrorOr.ErrorType.Validation, result.FirstError.Type);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
    }

    [Fact]
    public async Task A_split_sale_is_stored_with_its_payments_and_declared_with_them()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        SwitchSplitPaymentsOn();
        _shape = Split((TenderTypes.Cash, null, 5m, 10m), ("ecocash", " MP1 ", 4.41m, null));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        var sale = await _context.DesktopSales.Include(s => s.Payments).SingleAsync();
        Assert.Equal(OneCheese, sale.TotalAmount);
        Assert.Equal((SalePayments.Split, (string?)null, 14.41m), (sale.PaymentMethod, sale.PaymentReference, sale.AmountPaid));
        Assert.Equal(
            [(1, TenderTypes.Cash, (string?)null, 5m, (decimal?)10m), (2, TenderTypes.Ecocash, "MP1", 4.41m, null)],
            sale.Payments.OrderBy(p => p.LineNum).Select(p => (p.LineNum, p.Tender, p.Reference, p.Amount, p.Tendered)).ToList());
        Assert.Equal(DesktopSaleFiscalizationStatus.Success, sale.FiscalizationStatus);

        var declared = Assert.Single(_declared);
        Assert.Equal([new FiscalPayment(MoneyType.Cash, 5m), new FiscalPayment(MoneyType.MobileWallet, 4.41m)], declared!);
    }

    [Fact]
    public async Task Payments_a_cent_or_two_off_the_total_are_put_right_on_the_cash_payment()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        SwitchSplitPaymentsOn();
        _shape = Split((TenderTypes.Ecocash, "MP1", 4.40m, null), (TenderTypes.Cash, null, 5m, 5m));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        var sale = await _context.DesktopSales.Include(s => s.Payments).SingleAsync();
        var cash = sale.Payments.Single(p => p.Tender == TenderTypes.Cash);
        Assert.Equal((5.01m, (decimal?)5.01m), (cash.Amount, cash.Tendered));
        Assert.Equal(OneCheese, sale.Payments.Sum(p => p.Amount));
        Assert.Equal(OneCheese, sale.AmountPaid);
    }

    [Fact]
    public async Task Payments_further_off_the_total_are_refused_before_any_stock_is_taken()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        SwitchSplitPaymentsOn();
        _shape = Split((TenderTypes.Cash, null, 5m, null), (TenderTypes.Ecocash, "MP1", 4m, null));

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.True(result.IsError);
        Assert.Equal("DesktopSales.PaymentsDoNotAddUp", result.FirstError.Code);
        Assert.Equal(ErrorOr.ErrorType.Validation, result.FirstError.Type);
        Assert.Equal(0, await _context.DesktopSales.CountAsync());
        Assert.Equal(30m, await LedgerAsync(Cheese));
        Assert.Empty(_declared);
    }

    [Fact]
    public async Task A_sale_paid_one_way_is_declared_as_it_always_was()
    {
        await SeedLedgerAsync(Cheese, 30m);
        _sapBatches.Add(("B1", 21m));
        SwitchSplitPaymentsOn();

        var result = await SellAsync(fiscalize: true, lines: Line(Cheese, 1m));

        Assert.False(result.IsError);
        Assert.Equal([new FiscalPayment(MoneyType.Cash)], Assert.Single(_declared)!);
        Assert.Empty(await _context.DesktopSalePayments.ToListAsync());
    }

    private void SwitchSplitPaymentsOn()
    {
        _desktopSales = new DesktopSalesSettings { SplitPaymentsEnabled = true };
        _fiscaliser = DeclaringFiscaliser();
    }

    private static Action<CreateDesktopSaleRequest> Split(
        params (string Tender, string? Reference, decimal Amount, decimal? Tendered)[] payments) => request =>
    {
        request.PaymentMethod = SalePayments.Split;
        request.PaymentReference = null;
        request.Payments = payments
            .Select(p => new CreateDesktopSalePaymentRequest
            {
                PaymentMethod = p.Tender,
                PaymentReference = p.Reference,
                Amount = p.Amount,
                Tendered = p.Tendered
            })
            .ToList();
        request.AmountPaid = payments.Sum(p => p.Tendered ?? p.Amount);
    };

    /// <summary>A device that signs everything, noting the payments each receipt declared.</summary>
    private DesktopSaleFiscaliser DeclaringFiscaliser() => new(
        StubProxy.For<IFiscalizationService>((method, args) => method.Name switch
        {
            nameof(IFiscalizationService.FindPreSapReceiptAsync) =>
                (object)Task.FromResult<FiscalizationResult?>(null),
            nameof(IFiscalizationService.FiscalizePreSapInvoiceAsync) => Declare(args![3] as IReadOnlyList<FiscalPayment>),
            _ => throw new InvalidOperationException($"IFiscalizationService.{method.Name} was not expected.")
        }),
        StubProxy.For<INotificationService>((method, _) => method.Name switch
        {
            nameof(INotificationService.CreateNotificationAsync) => Task.FromResult(0),
            _ => throw new InvalidOperationException($"INotificationService.{method.Name} was not expected.")
        }),
        Options.Create(new TaxSettings()),
        NoFiscalPrintFormChoices.Instance, NullLogger<DesktopSaleFiscaliser>.Instance);

    private Task<FiscalizationResult> Declare(IReadOnlyList<FiscalPayment>? payments)
    {
        _declared.Add(payments);
        return Task.FromResult(new FiscalizationResult
        {
            Success = true,
            ReceiptGlobalNo = "1",
            DeviceSerial = "DEV-1",
            QRCode = "qr",
            VerificationCode = "vc",
            FiscalDayNo = "1"
        });
    }
}
