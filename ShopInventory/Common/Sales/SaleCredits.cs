using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Features.DesktopCreditNotes;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Common.Sales;

/// <summary>
/// How much of a document has been given back, and under which credit numbers.
/// </summary>
/// <param name="Amount">
/// The tax-inclusive total credited — the same basis as an invoice's <c>DocTotal</c> and a sale's
/// <c>TotalAmount</c>, so a client nets one against the other without knowing about VAT.
/// </param>
/// <param name="Numbers">The credit numbers a person would quote: SAP memo DocNums and <c>CN1753</c>-style till credits.</param>
public sealed record SaleCredit(decimal Amount, IReadOnlyList<string> Numbers)
{
    public static readonly SaleCredit None = new(0m, []);

    /// <summary>
    /// The invoice lines the credits gave back, one entry per credited line of each credit. Filled by
    /// <see cref="SaleCredits.ForInvoicesAsync"/>; read through <see cref="SaleCredits.ByInvoiceLine"/>.
    /// </summary>
    public IReadOnlyList<CreditedLine> Lines { get; init; } = [];

    /// <summary>
    /// On an answer from <see cref="SaleCredits.ForInvoicesInDocumentCurrencyAsync"/>, whether every amount
    /// here is in the invoice's own currency. False when the invoice carries a credit that could not be stated
    /// in it; the amounts are then not to be shown beside the invoice's. The other reads do not set it.
    /// </summary>
    public bool IsInDocumentCurrency { get; init; } = true;

    /// <summary>
    /// On an answer from <see cref="SaleCredits.ForInvoicesInDollarsAsync"/>, the credits that could not be
    /// stated in dollars: named in <see cref="Numbers"/> and counted at nothing. The other reads do not set it.
    /// </summary>
    public IReadOnlyList<string> UncountedNumbers { get; init; } = [];

    /// <summary>Whether this credit gives back the whole of <paramref name="total"/>, to the cent.</summary>
    public bool Covers(decimal total) => Amount > 0m && Amount >= Math.Abs(total) - 0.01m;
}

/// <summary>One line of one credit, as far as it can be tied to the invoice it reverses.</summary>
/// <param name="InvoiceLine">
/// The invoice's <c>LineNum</c> the credit names — a memo line's <c>BaseLine</c>, or a till credit's line
/// on a sale that posted one-to-one. Null for a till credit on a consolidated sale, whose invoice line is
/// shared with the rest of the day and is found by <paramref name="ItemCode"/> instead.
/// </param>
/// <param name="ItemCode">The item given back, as the credit records it; null where the credit does not name one.</param>
/// <param name="Quantity">
/// How many were given back. A till credit knows; the SAP memo projection stores no quantity, so a memo
/// line leaves it null and <see cref="SaleCredits.ByInvoiceLine"/> works it out from <paramref name="Net"/>
/// and the invoice line's own price.
/// </param>
/// <param name="Amount">What was given back, tax included.</param>
/// <param name="Net">What was given back before tax, where the credit records it.</param>
public sealed record CreditedLine(int? InvoiceLine, string? ItemCode, decimal? Quantity, decimal Amount, decimal? Net)
{
    /// <summary>
    /// The sale line the credit gave back, by its id, where the credit can be tied to one. Filled by
    /// <see cref="SaleCredits.ForSalesAsync"/>; read through <see cref="SaleCredits.BySaleLine"/>.
    /// </summary>
    public int? SaleLineId { get; init; }
}

/// <summary>What has been credited against one invoice line, over all of its credits.</summary>
public sealed record InvoiceLineCredit(decimal Quantity, decimal Amount);

/// <summary>
/// The credits against a page of invoices or sales, for the van handset's history and the till's lists.
/// </summary>
/// <remarks>
/// <para>
/// A credit is recorded in one of two places, and both have to be read. A SAP credit memo — raised in SAP,
/// by invoice cancellation, or by a till credit once SAP has taken it — is in the memo projection, tied to
/// its invoice by a line whose base document is that invoice. A till credit ZIMRA has accepted but SAP has
/// not (deferred, failed, or a consolidated sale's credit that is keyed in SAP by hand) is only in
/// <c>DesktopCreditNotes</c>. Once SAP takes a till credit it is in both, so a till credit whose memo is
/// already counted against the same invoice is skipped.
/// </para>
/// <para>
/// Only credits that actually give something back count: a cancelled memo does not, and a till credit
/// counts once it is <see cref="DesktopCreditStatuses.Fiscalised"/> — the rule the console's drawers use.
/// </para>
/// <para>
/// The two places do not hold the same currency. A till credit is in its sale's. A memo is stored twice: SAP's
/// local figures, US dollars on every memo, and on a foreign memo its own (<c>LineTotalFc</c>). So each read
/// says which it answers in, and it has to be the one the caller nets against: <see cref="ForSalesAsync"/> the
/// sale's currency, <see cref="ForInvoicesInDocumentCurrencyAsync"/> the invoice's, and
/// <see cref="ForInvoicesInDollarsAsync"/> dollars, for the van history, which lists invoices at those.
/// <see cref="ForInvoicesAsync"/> converts nothing: it is right for dollar invoices, and on a foreign one it
/// can add a till credit in that currency to a memo in dollars.
/// </para>
/// </remarks>
public static class SaleCredits
{
    /// <summary>
    /// The credits against each SAP invoice, by invoice DocEntry, with the lines they gave back. Invoices
    /// with none are absent. SAP memos count at SAP's local figures, US dollars, and till credits as they were
    /// recorded, in their sale's currency.
    /// </summary>
    public static Task<Dictionary<int, SaleCredit>> ForInvoicesAsync(
        ApplicationDbContext db,
        IEnumerable<int> invoiceDocEntries,
        CancellationToken ct) =>
        ReadForInvoicesAsync(db, invoiceDocEntries.Distinct().ToList(), currencies: null, dollarsOf: null, ct);

    /// <summary>
    /// The same credits with every amount in US dollars, for a caller that lists the invoices at SAP's local
    /// figures whatever their currency.
    /// </summary>
    /// <remarks>
    /// A memo counts at the dollars SAP booked it at. A till credit SAP does not hold yet, on a foreign invoice,
    /// is converted at that invoice's own ratio of its two totals, so one that gives back the whole invoice comes
    /// to the whole of its dollar total. One that cannot be converted keeps its number, counts no money and is
    /// named in <see cref="SaleCredit.UncountedNumbers"/>: its figure read as dollars would be many times what
    /// was given back. A dollar invoice's credits count exactly as <see cref="ForInvoicesAsync"/> counts them.
    /// </remarks>
    /// <param name="db">Where the memo projection and the till credits are.</param>
    /// <param name="invoices">The invoices, read with <c>DocTotalFc</c>.</param>
    /// <param name="ct">Cancels the read.</param>
    public static Task<Dictionary<int, SaleCredit>> ForInvoicesInDollarsAsync(
        ApplicationDbContext db,
        IEnumerable<Invoice> invoices,
        CancellationToken ct)
    {
        var byDocEntry = invoices
            .DistinctBy(invoice => invoice.DocEntry)
            .ToDictionary(invoice => invoice.DocEntry);

        return ReadForInvoicesAsync(db, byDocEntry.Keys.ToList(), currencies: null, dollarsOf: byDocEntry, ct);
    }

    /// <summary>
    /// The same credits with every amount in its invoice's own currency, for a caller that lists the invoices
    /// in theirs. An invoice carrying a credit that cannot be stated that way — a ZiG memo the projection has
    /// not read the ZiG figures of yet, or a credit in some other currency — comes back with
    /// <see cref="SaleCredit.IsInDocumentCurrency"/> false.
    /// </summary>
    /// <param name="db">Where the memo projection and the till credits are.</param>
    /// <param name="invoices">Each invoice's DocEntry and SAP <c>DocCurrency</c>.</param>
    /// <param name="ct">Cancels the read.</param>
    public static Task<Dictionary<int, SaleCredit>> ForInvoicesInDocumentCurrencyAsync(
        ApplicationDbContext db,
        IEnumerable<(int DocEntry, string? Currency)> invoices,
        CancellationToken ct)
    {
        var currencies = invoices
            .DistinctBy(invoice => invoice.DocEntry)
            .ToDictionary(invoice => invoice.DocEntry, invoice => invoice.Currency);

        return ReadForInvoicesAsync(db, currencies.Keys.ToList(), currencies, dollarsOf: null, ct);
    }

    private static async Task<Dictionary<int, SaleCredit>> ReadForInvoicesAsync(
        ApplicationDbContext db,
        List<int> entries,
        IReadOnlyDictionary<int, string?>? currencies,
        IReadOnlyDictionary<int, Invoice>? dollarsOf,
        CancellationToken ct)
    {
        if (entries.Count == 0)
            return [];

        var parts = (await ReadMemosAsync(db, entries, ct))
            .Select(memo => currencies is null ? memo.InDollars() : memo.In(currencies[memo.Invoice]))
            .ToList();
        var memosByInvoice = parts.ToLookup(part => part.Invoice, part => part.MemoDocEntry);

        // A per-sale invoice is the sale's own; a consolidated one is its consolidation's. A credit on
        // any sale in a consolidation is a credit against that consolidated invoice.
        var tillCredits = await db.DesktopCreditNotes
            .AsNoTracking()
            .Where(credit => credit.Status == DesktopCreditStatuses.Fiscalised
                             && ((credit.Sale.SapDocEntry != null && entries.Contains(credit.Sale.SapDocEntry.Value))
                                 || (credit.Sale.Consolidation != null
                                     && credit.Sale.Consolidation.SapDocEntry != null
                                     && entries.Contains(credit.Sale.Consolidation.SapDocEntry.Value))))
            .Select(credit => new
            {
                credit.Id,
                credit.SaleId,
                credit.Amount,
                credit.Currency,
                credit.SapDocEntry,
                credit.PlanJson,
                SaleInvoice = credit.Sale.SapDocEntry,
                ConsolidatedInvoice = credit.Sale.Consolidation != null ? credit.Sale.Consolidation.SapDocEntry : null
            })
            .ToListAsync(ct);

        var tillNumbers = tillCredits.Count == 0
            ? []
            : await DesktopCreditNoteNumber.ForSalesAsync(db, tillCredits.Select(c => c.SaleId), ct);

        var saleLines = await ReadSaleLinesAsync(db, tillCredits.Select(credit => credit.SaleId), ct);

        foreach (var credit in tillCredits)
        {
            var invoice = credit.SaleInvoice ?? credit.ConsolidatedInvoice;
            if (invoice is not { } docEntry || !entries.Contains(docEntry))
                continue;

            if (credit.SapDocEntry is { } memo && memosByInvoice[docEntry].Contains(memo))
                continue;

            var part = new CreditPart(
                docEntry,
                null,
                credit.Amount,
                tillNumbers.GetValueOrDefault(credit.Id, ""),
                TillCreditLines(credit.PlanJson, saleLines[credit.SaleId].ToList(), perSaleInvoice: credit.SaleInvoice is not null))
            {
                InDocumentCurrency = currencies is null || SameCurrency(credit.Currency, currencies[docEntry])
            };

            parts.Add(dollarsOf is null ? part : InDollars(part, credit.Currency, dollarsOf[docEntry]));
        }

        return Summarise(parts);
    }

    /// <summary>
    /// A till credit in US dollars, at the rate of the invoice it is against; with no money and
    /// <see cref="CreditPart.Uncounted"/> set when it is in a currency that invoice gives no rate for.
    /// </summary>
    /// <remarks>
    /// Nothing on a dollar invoice is converted, whatever the credit says: a credit is in its sale's currency,
    /// and a sale SAP holds as a dollar invoice was made in dollars.
    /// </remarks>
    private static CreditPart InDollars(CreditPart part, string? currency, Invoice invoice)
    {
        if (CurrencyTaxCodes.IsUsd(invoice.DocCurrency) || CurrencyTaxCodes.IsUsd(currency))
            return part;

        if (!SameCurrency(currency, invoice.DocCurrency) || invoice.DocTotal <= 0m || invoice.DocTotalFc <= 0m)
            return part with { Amount = 0m, Lines = [], Uncounted = true };

        return part with
        {
            Amount = Dollars(part.Amount),
            Lines = part.Lines.Select(line => line with { Amount = Dollars(line.Amount) }).ToList()
        };

        decimal Dollars(decimal amount) =>
            Math.Round(amount * invoice.DocTotal / invoice.DocTotalFc, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The credits against each till or van sale, by sale id, with the sale lines they gave back. Sales
    /// with none are absent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A sale's own till credits, plus any SAP memo against the sale's own invoice when it posted
    /// one-to-one — which is how an invoice cancelled in SAP reaches the sale. A consolidated sale's invoice
    /// is shared with the rest of its day, so a memo against it cannot be put on any one sale and is not.
    /// </para>
    /// <para>
    /// Each credited line names its sale line (<see cref="CreditedLine.SaleLineId"/>). A till credit knows
    /// which receipt line it gave back and how many. Once SAP has taken it the memo is what is counted, so
    /// the money and the number are SAP's — but the lines stay the till credit's, because the memo
    /// projection stores no quantity and the credit that raised the memo does.
    /// </para>
    /// <para>
    /// Every amount is in the sale's own currency, like the <c>TotalAmount</c> it nets against. A ZiG memo
    /// whose ZiG figures the projection has not read yet counts at the till credit that raised it. With none,
    /// it keeps its number and counts no money: its dollars taken off a ZiG total would be a wrong figure
    /// nobody could see was wrong. <c>CreditNoteProjectionSyncService</c> reads those figures for every older
    /// memo, so that lasts only until it has.
    /// </para>
    /// </remarks>
    public static async Task<Dictionary<int, SaleCredit>> ForSalesAsync(
        ApplicationDbContext db,
        IEnumerable<(int SaleId, int? SapDocEntry)> sales,
        CancellationToken ct)
    {
        var page = sales.DistinctBy(sale => sale.SaleId).ToList();
        if (page.Count == 0)
            return [];

        var saleIds = page.Select(sale => sale.SaleId).ToList();

        var tillCredits = await db.DesktopCreditNotes
            .AsNoTracking()
            .Where(credit => saleIds.Contains(credit.SaleId) && credit.Status == DesktopCreditStatuses.Fiscalised)
            .Select(credit => new { credit.Id, credit.SaleId, credit.Amount, credit.SapDocEntry, credit.PlanJson })
            .ToListAsync(ct);

        var tillNumbers = tillCredits.Count == 0
            ? []
            : await DesktopCreditNoteNumber.ForSalesAsync(db, tillCredits.Select(c => c.SaleId), ct);

        var saleByInvoice = page
            .Where(sale => sale.SapDocEntry is not null)
            .GroupBy(sale => sale.SapDocEntry!.Value)
            .Where(invoice => invoice.Count() == 1)
            .ToDictionary(invoice => invoice.Key, invoice => invoice.Single().SaleId);

        var memos = await ReadMemosAsync(db, saleByInvoice.Keys.ToList(), ct);

        var saleLines = await ReadSaleLinesAsync(
            db,
            tillCredits.Select(credit => credit.SaleId).Concat(memos.Select(memo => saleByInvoice[memo.Invoice])),
            ct);

        // A memo is in the currency of the invoice it reverses, and so of the sale that posted it, whatever
        // the sale row says: an old row's currency can be the column's default. Only a sale recorded in
        // dollars overrides it, so that no dollar sale can be credited in anything else.
        var dollarSales = await ReadDollarSalesAsync(
            db, memos.Where(memo => !CurrencyTaxCodes.IsUsd(memo.Currency)).Select(memo => saleByInvoice[memo.Invoice]), ct);

        var parts = new List<CreditPart>();
        var memosBySale = new Dictionary<int, HashSet<int>>();

        foreach (var memo in memos)
        {
            var saleId = saleByInvoice[memo.Invoice];
            var lines = saleLines[saleId].ToList();
            var part = dollarSales.Contains(saleId) ? memo.InDollars() : memo.In(memo.Currency);

            // The till credit this memo was raised from, when there is one: it knows the quantities.
            var raisedFrom = tillCredits.FirstOrDefault(
                credit => credit.SaleId == saleId && credit.SapDocEntry == memo.DocEntry);
            var fromTill = raisedFrom is null ? [] : TillCreditLines(raisedFrom.PlanJson, lines, perSaleInvoice: true);

            if (!part.InDocumentCurrency)
                part = part with { Amount = raisedFrom?.Amount ?? 0m, Lines = [], InDocumentCurrency = true };

            parts.Add(part with
            {
                Invoice = saleId,
                Lines = fromTill.Count > 0 ? fromTill : MemoLinesOnSale(part.Lines, lines)
            });

            if (!memosBySale.TryGetValue(saleId, out var counted))
                memosBySale[saleId] = counted = [];
            counted.Add(memo.DocEntry);
        }

        foreach (var credit in tillCredits)
        {
            if (credit.SapDocEntry is { } memo
                && memosBySale.TryGetValue(credit.SaleId, out var counted)
                && counted.Contains(memo))
                continue;

            parts.Add(new CreditPart(
                credit.SaleId,
                null,
                credit.Amount,
                tillNumbers.GetValueOrDefault(credit.Id, ""),
                TillCreditLines(credit.PlanJson, saleLines[credit.SaleId].ToList(), perSaleInvoice: false)));
        }

        return Summarise(parts);
    }

    /// <summary>
    /// What has been credited against each line of a sale, by the sale line's id. Lines nothing was
    /// credited against are absent.
    /// </summary>
    /// <param name="credit">The sale's credits, as <see cref="ForSalesAsync"/> answers them.</param>
    /// <remarks>
    /// By id and not by <c>LineNum</c>, which a sale can repeat — see <see cref="DesktopSaleLineOrder"/>.
    /// A credited line that could not be tied to a sale line is left out: the sale's credited total
    /// still counts it, only no line can show it.
    /// </remarks>
    public static Dictionary<int, InvoiceLineCredit> BySaleLine(SaleCredit? credit)
    {
        var result = new Dictionary<int, InvoiceLineCredit>();

        foreach (var credited in credit?.Lines ?? [])
        {
            if (credited.SaleLineId is not { } lineId)
                continue;

            var quantity = credited.Quantity ?? 0m;

            result[lineId] = result.TryGetValue(lineId, out var soFar)
                ? new InvoiceLineCredit(soFar.Quantity + quantity, soFar.Amount + credited.Amount)
                : new InvoiceLineCredit(quantity, credited.Amount);
        }

        return result;
    }

    /// <summary>
    /// What has been credited against each line of an invoice, by the invoice line's <c>LineNum</c>.
    /// Lines nothing was credited against are absent.
    /// </summary>
    /// <param name="credit">The invoice's credits, as <see cref="ForInvoicesAsync"/> answers them.</param>
    /// <param name="invoiceLines">The invoice's own lines, with their net line totals.</param>
    /// <remarks>
    /// A credited line that names its invoice line lands on it; one that does not — a till credit on a
    /// consolidated sale — lands on the first invoice line carrying its item. A memo line's quantity is
    /// worked out from its net and the invoice line's net price per unit, because the memo projection
    /// stores none; to three places, which is as fine as SAP sells anything.
    /// </remarks>
    public static Dictionary<int, InvoiceLineCredit> ByInvoiceLine(
        SaleCredit? credit,
        IReadOnlyCollection<(int LineNum, string? ItemCode, decimal Quantity, decimal LineTotal)> invoiceLines)
    {
        var result = new Dictionary<int, InvoiceLineCredit>();
        if (credit is null || credit.Lines.Count == 0 || invoiceLines.Count == 0)
            return result;

        var lines = invoiceLines.ToList();

        foreach (var credited in credit.Lines)
        {
            var index = credited.InvoiceLine is { } number ? lines.FindIndex(line => line.LineNum == number) : -1;

            if (index < 0 && !string.IsNullOrWhiteSpace(credited.ItemCode))
            {
                index = lines.FindIndex(line =>
                    string.Equals(line.ItemCode, credited.ItemCode, StringComparison.OrdinalIgnoreCase));
            }

            if (index < 0)
                continue;

            var target = lines[index];
            var quantity = credited.Quantity
                ?? (credited.Net is { } net && target.Quantity != 0m && target.LineTotal != 0m
                    ? Math.Round(net / (target.LineTotal / target.Quantity), 3, MidpointRounding.AwayFromZero)
                    : 0m);

            result[target.LineNum] = result.TryGetValue(target.LineNum, out var soFar)
                ? new InvoiceLineCredit(soFar.Quantity + quantity, soFar.Amount + credited.Amount)
                : new InvoiceLineCredit(quantity, credited.Amount);
        }

        return result;
    }

    /// <summary>
    /// Puts an invoice's credits on it for the till: the credited total and numbers on the header, and on
    /// each line what was given back of it. A line nothing was credited against reads 0, not null, so the
    /// till can tell "looked, and none" from a read that did not look.
    /// </summary>
    public static void ApplyTo(DTOs.InvoiceDto invoice, SaleCredit? credit)
    {
        credit ??= SaleCredit.None;
        invoice.CreditedAmount = credit.Amount;
        invoice.CreditNoteNumbers = credit.Numbers.ToList();

        if (invoice.Lines is not { Count: > 0 } lines)
            return;

        var byLine = ByInvoiceLine(
            credit, lines.Select(line => (line.LineNum, line.ItemCode, line.Quantity, line.LineTotal)).ToList());

        foreach (var line in lines)
        {
            var credited = byLine.GetValueOrDefault(line.LineNum);
            line.CreditedQuantity = credited?.Quantity ?? 0m;
            line.CreditedAmount = credited?.Amount ?? 0m;
        }
    }

    /// <summary>
    /// The lines of a till credit, from the plan it was filed with. An unreadable plan gives none: the
    /// credit's amount still counts, only its lines cannot be shown.
    /// </summary>
    private static List<CreditedLine> TillCreditLines(
        string planJson, List<DesktopSaleLineEntity> saleLines, bool perSaleInvoice)
    {
        DesktopCreditPlan? plan;

        try
        {
            plan = JsonSerializer.Deserialize<DesktopCreditPlan>(planJson, DesktopCreditNoteService.Json);
        }
        catch (JsonException)
        {
            return [];
        }

        if (plan is null)
            return [];

        // A receipt line is found by position on the receipt, and an invoice line by position on the
        // invoice — never by LineNum, which a sale can repeat. See DesktopSaleLineOrder.
        var invoiceOrder = DesktopSaleLineOrder.Invoice(saleLines);

        return plan.Quantities
            .Where(quantity => quantity.Quantity > 0)
            .Select(quantity =>
            {
                var saleLine = DesktopSaleLineOrder.ForReceiptLine(saleLines, quantity.LineNo);
                var source = plan.Source.Lines.FirstOrDefault(line => line.LineNo == quantity.LineNo);
                var index = saleLine is null ? -1 : invoiceOrder.IndexOf(saleLine);

                return new CreditedLine(
                    perSaleInvoice && index >= 0 ? index : null,
                    saleLine?.ItemCode,
                    quantity.Quantity,
                    Math.Round(quantity.Quantity * (source?.UnitPrice ?? 0m), 2, MidpointRounding.AwayFromZero),
                    null)
                {
                    SaleLineId = saleLine?.Id
                };
            })
            .ToList();
    }

    /// <summary>
    /// A memo's lines against a sale that posted as its own invoice, each on the sale line it reverses
    /// and with its quantity worked out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A memo's <c>BaseLine</c> is the position of the line on the SAP invoice, which is the sale's lines
    /// in <see cref="DesktopSaleLineOrder.Invoice"/> order. A memo line that names no base line, or one
    /// whose item is not the item at that position, is put on the first sale line carrying its item.
    /// </para>
    /// <para>
    /// The memo projection stores no quantity, so it is the memo line's money over the sale line's price
    /// per unit — on the same tax basis. A till sale's line totals are before tax and a van's offline
    /// lines include it, and the sale says which: its lines add up to its total, or to its total less VAT.
    /// </para>
    /// </remarks>
    private static List<CreditedLine> MemoLinesOnSale(
        IReadOnlyList<CreditedLine> memoLines, List<DesktopSaleLineEntity> saleLines)
    {
        if (saleLines.Count == 0)
            return memoLines.ToList();

        var invoiceOrder = DesktopSaleLineOrder.Invoice(saleLines);
        var sale = saleLines[0].Sale;
        var linesTotal = saleLines.Sum(line => line.LineTotal);
        var linesIncludeTax = Math.Abs(linesTotal - sale.TotalAmount)
                              < Math.Abs(linesTotal - (sale.TotalAmount - sale.VatAmount));

        return memoLines
            .Select(credited =>
            {
                var target = credited.InvoiceLine is { } position && position >= 0 && position < invoiceOrder.Count
                    ? invoiceOrder[position]
                    : null;

                if (!string.IsNullOrWhiteSpace(credited.ItemCode)
                    && (target is null
                        || !string.Equals(target.ItemCode, credited.ItemCode, StringComparison.OrdinalIgnoreCase)))
                {
                    target = invoiceOrder.FirstOrDefault(line =>
                        string.Equals(line.ItemCode, credited.ItemCode, StringComparison.OrdinalIgnoreCase)) ?? target;
                }

                if (target is null)
                    return credited;

                var money = linesIncludeTax ? credited.Amount : credited.Net ?? credited.Amount;
                var quantity = target.Quantity != 0m && target.LineTotal != 0m
                    ? Math.Round(money / (target.LineTotal / target.Quantity), 3, MidpointRounding.AwayFromZero)
                    : 0m;

                return credited with { SaleLineId = target.Id, Quantity = credited.Quantity ?? quantity };
            })
            .ToList();
    }

    /// <summary>
    /// The lines of the given sales, by sale id, with as much of each as placing a credit on it needs.
    /// </summary>
    private static async Task<ILookup<int, DesktopSaleLineEntity>> ReadSaleLinesAsync(
        ApplicationDbContext db, IEnumerable<int> saleIds, CancellationToken ct)
    {
        var ids = saleIds.Distinct().ToList();
        if (ids.Count == 0)
            return Array.Empty<DesktopSaleLineEntity>().ToLookup(line => line.SaleId);

        return (await db.DesktopSaleLines
                .AsNoTracking()
                .Where(line => ids.Contains(line.SaleId))
                .Select(line => new DesktopSaleLineEntity
                {
                    Id = line.Id,
                    SaleId = line.SaleId,
                    LineNum = line.LineNum,
                    ItemCode = line.ItemCode,
                    Quantity = line.Quantity,
                    LineTotal = line.LineTotal,
                    Sale = new DesktopSaleEntity { TotalAmount = line.Sale.TotalAmount, VatAmount = line.Sale.VatAmount }
                })
                .ToListAsync(ct))
            .ToLookup(line => line.SaleId);
    }

    /// <summary>Which of the given sales were rung up in US dollars.</summary>
    private static async Task<HashSet<int>> ReadDollarSalesAsync(
        ApplicationDbContext db, IEnumerable<int> saleIds, CancellationToken ct)
    {
        var ids = saleIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        return (await db.DesktopSales
                .AsNoTracking()
                .Where(sale => ids.Contains(sale.Id))
                .Select(sale => new { sale.Id, sale.Currency })
                .ToListAsync(ct))
            .Where(sale => CurrencyTaxCodes.IsUsd(sale.Currency))
            .Select(sale => sale.Id)
            .ToHashSet();
    }

    /// <summary>Whether two codes name one currency, however each is spelled; a blank one is US dollars.</summary>
    private static bool SameCurrency(string? left, string? right) =>
        CurrencyTaxCodes.IsUsd(left) || CurrencyTaxCodes.IsUsd(right)
            ? CurrencyTaxCodes.IsUsd(left) && CurrencyTaxCodes.IsUsd(right)
            : SapCurrencyCodes.ToSapCode(left!) == SapCurrencyCodes.ToSapCode(right!);

    /// <summary>Each live SAP memo against the given invoices, one per memo and invoice.</summary>
    /// <remarks>
    /// Summed from the lines based on that invoice rather than taken from the memo's total, because one
    /// memo can credit lines from several invoices.
    /// </remarks>
    private static async Task<List<Memo>> ReadMemosAsync(
        ApplicationDbContext db,
        List<int> invoiceDocEntries,
        CancellationToken ct)
    {
        if (invoiceDocEntries.Count == 0)
            return [];

        var lines = await db.SapCreditNoteLineSnapshots
            .AsNoTracking()
            .Where(line => line.BaseType == VanSaleCreditNotes.InvoiceBaseType
                           && line.BaseEntry != null
                           && invoiceDocEntries.Contains(line.BaseEntry.Value)
                           && !line.CreditNote.IsCancelled)
            .Select(line => new
            {
                Invoice = line.BaseEntry!.Value,
                line.CreditNoteDocEntry,
                line.CreditNote.SapDocNum,
                line.CreditNote.DocCurrency,
                Line = new MemoLine(
                    line.BaseLine, line.ItemCode, line.LineTotal, line.VatSum, line.LineTotalFc, line.VatSumFc)
            })
            .ToListAsync(ct);

        return lines
            .GroupBy(line => (line.Invoice, line.CreditNoteDocEntry))
            .Select(memo => new Memo(
                memo.Key.Invoice,
                memo.Key.CreditNoteDocEntry,
                memo.First().SapDocNum,
                memo.First().DocCurrency,
                memo.Select(line => line.Line).ToList()))
            .ToList();
    }

    private static Dictionary<int, SaleCredit> Summarise(IEnumerable<CreditPart> parts) =>
        parts
            .GroupBy(part => part.Invoice)
            .ToDictionary(
                document => document.Key,
                document => new SaleCredit(
                    document.Sum(part => part.Amount),
                    document
                        .Select(part => part.Number)
                        .Where(number => !string.IsNullOrWhiteSpace(number))
                        .Distinct(StringComparer.Ordinal)
                        .ToList())
                {
                    Lines = document.SelectMany(part => part.Lines).ToList(),
                    IsInDocumentCurrency = document.All(part => part.InDocumentCurrency),
                    UncountedNumbers = document.Where(part => part.Uncounted).Select(part => part.Number).ToList()
                });

    /// <param name="Invoice">The document the credit is against: an invoice DocEntry or a sale id.</param>
    /// <param name="MemoDocEntry">The SAP credit memo's DocEntry; null for a till credit that has no memo.</param>
    /// <param name="Amount">The tax-inclusive total this credit gave back.</param>
    /// <param name="Number">The number a person would quote the credit by.</param>
    /// <param name="Lines">What the credit gave back of each line, where it can be tied to one.</param>
    private sealed record CreditPart(
        int Invoice, int? MemoDocEntry, decimal Amount, string Number, IReadOnlyList<CreditedLine> Lines)
    {
        /// <summary>Whether the amounts are in the currency they were asked for in.</summary>
        public bool InDocumentCurrency { get; init; } = true;

        /// <summary>Whether the credit's money was left out because it could not be stated in dollars.</summary>
        public bool Uncounted { get; init; }
    }

    /// <summary>One SAP memo's lines against one invoice, in both of the currencies SAP booked them in.</summary>
    /// <param name="Invoice">The DocEntry of the invoice the lines reverse.</param>
    /// <param name="DocEntry">The memo's own DocEntry.</param>
    /// <param name="DocNum">The memo's number, as a person would quote it.</param>
    /// <param name="Currency">The memo's currency.</param>
    /// <param name="Lines">The memo's lines based on that invoice.</param>
    private sealed record Memo(int Invoice, int DocEntry, int DocNum, string? Currency, IReadOnlyList<MemoLine> Lines)
    {
        /// <summary>The credit at SAP's local figures, which are US dollars on every memo.</summary>
        public CreditPart InDollars() => Part(Lines.Select(line => (line, line.Net, line.Vat)).ToList());

        /// <summary>
        /// The credit in <paramref name="currency"/>, at the figures SAP booked. Where the memo has none in
        /// that currency, its dollars with <see cref="CreditPart.InDocumentCurrency"/> false.
        /// </summary>
        public CreditPart In(string? currency)
        {
            if (CurrencyTaxCodes.IsUsd(currency))
                return InDollars();

            // A line of nothing is nothing in any currency, and SAP sends no foreign figure for one.
            var stated = Lines
                .Select(line => (
                    line,
                    Net: line.NetFc ?? (line.Net == 0m ? 0m : null),
                    Vat: line.VatFc ?? (line.Vat == 0m ? 0m : null)))
                .ToList();

            return SameCurrency(Currency, currency) && stated.All(line => line.Net is not null && line.Vat is not null)
                ? Part(stated.Select(line => (line.line, line.Net!.Value, line.Vat!.Value)).ToList())
                : InDollars() with { InDocumentCurrency = false };
        }

        private CreditPart Part(IReadOnlyCollection<(MemoLine Line, decimal Net, decimal Vat)> amounts) => new(
            Invoice,
            DocEntry,
            amounts.Sum(line => Math.Abs(line.Net + line.Vat)),
            DocNum.ToString(CultureInfo.InvariantCulture),
            amounts
                .Select(line => new CreditedLine(
                    line.Line.BaseLine, line.Line.ItemCode, null, Math.Abs(line.Net + line.Vat), Math.Abs(line.Net)))
                .ToList());
    }

    /// <summary>A memo line's net and VAT in US dollars, and in the memo's own currency where it has one.</summary>
    private sealed record MemoLine(
        int? BaseLine, string? ItemCode, decimal Net, decimal Vat, decimal? NetFc, decimal? VatFc);
}
