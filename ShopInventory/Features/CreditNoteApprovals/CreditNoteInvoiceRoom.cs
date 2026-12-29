using System.Diagnostics;
using System.Globalization;
using ErrorOr;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Sales;
using ShopInventory.Common.Sap;
using ShopInventory.Features.CreditNotes;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.CreditNoteApprovals;

/// <summary>
/// What is left to credit on the invoice a held credit memo draft reverses, and the guard that refuses
/// to add a draft that credits more than that.
/// </summary>
/// <remarks>
/// <para>
/// ZIMRA refuses a credit note that, with the credit notes already filed against its receipt, credits more
/// than the receipt (RCPT035). SAP does not stop it: it caps only the lines copied from the invoice at
/// their open quantity, so a line typed onto a copied memo — wash bay crates, mostly — takes it past the
/// invoice. Added anyway, the memo is in SAP and the customer's balance, and can never be fiscalised —
/// one added through this page in November 2026 credited USD 1,386.00 against an invoice of USD 1,155.00.
/// </para>
/// <para>
/// The invoice is the one the fiscal platform files the memo against
/// (<see cref="SapCreditNoteOriginalInvoice"/>). What it has already been credited is counted as the
/// platform counts it when it fiscalises a SAP credit memo (<c>SapCreditNoteLinkResolver.DescribeOverCredit</c>):
/// the credits its preflight holds against the receipt (<see cref="IPlatformCreditStanding"/>) — for an invoice
/// REVMax filed, the ones REVMax filed itself too, which no SAP memo may show — plus every live SAP credit
/// memo of the customer filed against the same invoice by the same rule that is not among them, since it
/// will be once it is fiscalised. With no answer from the platform, the SAP memos alone are counted, as the
/// HANA guard <c>KEF_CREDIT_MEMO_CHECK</c> counts them, and the drawer says the platform was not asked.
/// </para>
/// <para>
/// For an invoice REVMax filed, the platform's count also holds what ZIMRA's own page shows credited beyond every
/// credit note it has a document for. That amount names no document, so it may be the very SAP memos the platform
/// does not list: the larger of the two counts, never both. Invoice 661791 (USD 1,120.35) is why: SAP's two memos
/// come to 749.69 and left 370.66 here on 29 December 2026, while ZIMRA showed all of it credited, by a REVMax
/// credit note no SAP memo stands for.
/// </para>
/// <para>
/// Amounts are in the invoice's currency, as ZIMRA compares them: a document's foreign total when SAP holds
/// one, else its total. Only memos in the invoice's currency count; ZIMRA files no other against it.
/// </para>
/// <para>
/// A draft the platform could not file at all — copied from several invoices, or naming none it can find —
/// is not this guard's to refuse; the fiscaliser says why after the add. Anything this guard cannot read
/// from SAP refuses the write: guessing wrong strands a memo that cannot be fiscalised.
/// </para>
/// </remarks>
internal static class CreditNoteInvoiceRoom
{
    /// <summary>Totals are money to the cent; a cent of rounding between SAP's documents is not an over-credit.</summary>
    private const decimal Tolerance = 0.01m;

    /// <summary>What has been credited against an invoice already, and so what is left.</summary>
    /// <param name="Invoice">The invoice the draft reverses.</param>
    /// <param name="EarlierCreditNotes">
    /// The live SAP credit memos filed against it that the platform's credits do not already include.
    /// </param>
    /// <param name="NamedOverCopiedLines">
    /// Whether the draft's Customer Ref. No. named this invoice while its lines were copied from another —
    /// the case where the invoice is not the one the person sees in "Based On".
    /// </param>
    /// <param name="Platform">The platform's standing of the receipt, when it holds the original.</param>
    /// <param name="PlatformNote">
    /// Why the platform's figure is not in the count, when it was asked and is not; or what it may be missing, when
    /// ZIMRA's page could not be read for it.
    /// </param>
    internal sealed record Room(
        Invoice Invoice,
        IReadOnlyList<SAPCreditNote> EarlierCreditNotes,
        bool NamedOverCopiedLines = false,
        PlatformCreditStanding? Platform = null,
        string? PlatformNote = null)
    {
        public string Currency =>
            Platform?.Currency ?? (string.IsNullOrWhiteSpace(Invoice.DocCurrency) ? "USD" : Invoice.DocCurrency.Trim());

        /// <summary>The receipt's total as ZIMRA holds it, or the invoice's in SAP when the platform was not asked.</summary>
        public decimal InvoiceTotal => Platform?.OriginalTotal ?? AmountOf(Invoice.DocTotalFc, Invoice.DocTotal);

        public decimal CreditedOnPlatform => Platform?.TotalCredited ?? 0m;

        /// <summary>The part of <see cref="CreditedOnPlatform"/> ZIMRA shows and nobody holds a document for.</summary>
        public decimal UnlistedCredit => Platform?.UnlistedCredit ?? 0m;

        public decimal CreditedInSapOnly => EarlierCreditNotes.Sum(AmountOf);

        /// <summary>
        /// Whether ZIMRA shows more credited than the SAP memos the platform does not list come to. The count is
        /// then ZIMRA's, and those memos are taken to be in it.
        /// </summary>
        public bool ZimraShowsMore => UnlistedCredit > CreditedInSapOnly;

        /// <summary>
        /// The credits the platform has documents for, plus the larger of what only ZIMRA shows and what only SAP
        /// does: the one may be the other, so adding both could count a credit note twice.
        /// </summary>
        public decimal AlreadyCredited => CreditedOnPlatform - UnlistedCredit + Math.Max(UnlistedCredit, CreditedInSapOnly);

        public decimal Left => Math.Max(0m, InvoiceTotal - AlreadyCredited);

        public bool Admits(SAPCreditNote draft) => AmountOf(draft) <= Left + Tolerance;
    }

    /// <summary>
    /// The room on the invoice the draft reverses: null when the draft names no invoice the platform could
    /// file it against. Throws when SAP cannot be read; a platform that cannot be asked is noted on the room.
    /// </summary>
    public static async Task<Room?> ReadAsync(
        ISAPServiceLayerClient sap,
        IPlatformCreditStanding platform,
        SAPCreditNote draft,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var resolved = await SapCreditNoteOriginalInvoice.ResolveAsync(sap, draft, cancellationToken);

        if (resolved.Invoice is not Invoice invoice)
        {
            // The rule fell through to the copied lines, and SAP could not hand that invoice back: a failed
            // read, not a draft with no invoice.
            if (SapCreditNoteOriginalInvoice.BaseLinkOf(draft).SingleInvoiceDocEntry is int unread)
            {
                throw new InvalidOperationException($"Invoice DocEntry {unread} could not be read from SAP.");
            }

            return null;
        }

        var cardCode = draft.CardCode?.Trim();
        if (string.IsNullOrEmpty(cardCode))
        {
            return null;
        }

        // The platform is asked alongside SAP; it needs nothing SAP is about to say.
        var standingTask = TryReadPlatformAsync(platform, invoice, logger, cancellationToken);

        // A memo cannot be dated before its invoice in SAP, so the invoice's date bounds the read; the upper
        // bound only has to lie past any memo already entered.
        var from = CreditNoteApprovalProjection.ParseSapDate(invoice.DocDate)?.Date ?? new DateTime(2000, 1, 1);
        var to = DateTime.UtcNow.Date.AddYears(1);
        var candidates = await ReadCandidatesAsync(sap, cardCode, invoice, from, to, logger, cancellationToken);
        var earlier = await EarlierCreditsAgainstAsync(sap, invoice, candidates, cancellationToken);
        var (standing, note) = await standingTask;

        var copiedFrom = SapCreditNoteOriginalInvoice.BaseLinkOf(draft).InvoiceDocEntries;
        var namedOverCopiedLines = copiedFrom.Count > 0 && !copiedFrom.Contains(invoice.DocEntry);

        if (standing is not { Found: true })
        {
            return new Room(invoice, earlier, namedOverCopiedLines, PlatformNote: note);
        }

        // A memo the platform has already filed is in its figure; counting it again would refuse a credit
        // that fits. One it has not is added, as the platform adds it when it fiscalises a SAP memo.
        var filed = standing.Credits.Select(credit => credit.SapDocNum).OfType<int>().ToHashSet();
        var notYetFiled = earlier
            .Where(memo => !filed.Contains(memo.DocNum) && !(standing.IsConsole && IsMemoOfAFiledCredit(memo)))
            .ToList();

        return new Room(invoice, notYetFiled, namedOverCopiedLines, standing, note);
    }

    /// <summary>The SAP query object <see cref="CandidateSql"/> runs under.</summary>
    internal const string CandidateQueryCode = "CN_ROOM_CANDIDATES";

    /// <summary>
    /// How long the candidate query may take before the room reads every credit note of the customer instead.
    /// It answers in well under a second; creating its query object the first time is not counted.
    /// </summary>
    internal static readonly TimeSpan CandidateReadBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The customer's credit notes since the invoice that could be filed against it: one row per line of
    /// each whose Customer Ref. No. contains the invoice's number, or that has a line based on the invoice's
    /// DocEntry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Wider than the rule on purpose, so it can only let through a credit note the rule then turns away,
    /// never hold back one the rule would take. A Customer Ref. No. names the invoice when it is the invoice's
    /// number in digits, padded or not (<see cref="SapCreditNoteOriginalInvoice.CustomerReferenceDocNum"/>),
    /// and every such text contains the number. A line's base link counts only when it is an invoice's
    /// (<c>BaseType</c> 13); the query takes any type, which keeps the condition one level deep.
    /// <see cref="EarlierCreditsAgainstAsync"/> then applies the rule to what is read whole.
    /// </para>
    /// <para>
    /// The customer and dates are those the whole-customer read filtered on, compared the same way. The join
    /// to the lines loses no credit note, since SAP holds none without a line. Its shape keeps to statements SAP's validator already runs bound: the RIN1/ORIN join of the POD
    /// credit-note links, a bound <c>LIKE</c> beside an <c>OR</c> as the batch search has, and bound dates
    /// compared with <c>&gt;=</c> and <c>&lt;=</c>.
    /// </para>
    /// </remarks>
    internal const string CandidateSql = """
SELECT T1."DocEntry" AS "CreditNoteDocEntry"
FROM RIN1 T0
INNER JOIN ORIN T1
        ON T1."DocEntry" = T0."DocEntry"
WHERE T1."CardCode" = :cardCode
  AND T1."DocDate" >= :fromDate
  AND T1."DocDate" <= :toDate
  AND (T1."NumAtCard" LIKE :reference OR T0."BaseEntry" = :invoiceEntry)
ORDER BY T1."DocEntry"
""";

    /// <summary>The values <see cref="CandidateSql"/> binds for one invoice.</summary>
    internal static Dictionary<string, string> CandidateParameters(string cardCode, Invoice invoice, DateTime from, DateTime to) =>
        new()
        {
            ["cardCode"] = cardCode,
            ["fromDate"] = SapSqlRow.FormatDate(from),
            ["toDate"] = SapSqlRow.FormatDate(to),
            ["reference"] = $"%{invoice.DocNum.ToString(CultureInfo.InvariantCulture)}%",
            ["invoiceEntry"] = invoice.DocEntry.ToString(CultureInfo.InvariantCulture)
        };

    /// <summary>
    /// The customer's credit notes since <paramref name="from"/> that could be filed against
    /// <paramref name="invoice"/>, whole: found by <see cref="CandidateSql"/>, then read by DocEntry.
    /// </summary>
    /// <remarks>
    /// This used to read every credit note of the customer since the invoice, lines and all, at about 56 ms
    /// each, to keep the few that name or were copied from it. On 9 December 2026 that was 223 credit notes
    /// and 12.5 s for the busiest customers, on every opening of an approval and again on every add, while
    /// the ones kept were a handful. Should SAP refuse the query or not answer it in
    /// <see cref="CandidateReadBudget"/>, the room falls back to that whole read rather than go without:
    /// slower, but it weighs the same credit notes.
    /// </remarks>
    private static async Task<IReadOnlyList<SAPCreditNote>> ReadCandidatesAsync(
        ISAPServiceLayerClient sap,
        string cardCode,
        Invoice invoice,
        DateTime from,
        DateTime to,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        List<int> entries;
        try
        {
            var rows = await sap.ExecuteParameterisedSqlQueryWithBudgetAsync(
                CandidateQueryCode,
                "Credit notes that may be against an invoice",
                CandidateSql,
                CandidateParameters(cardCode, invoice, from, to),
                CandidateReadBudget,
                cancellationToken);

            entries = rows.Select(row => SapSqlRow.GetInt32(row, "CreditNoteDocEntry")).Distinct().Order().ToList();
            if (entries.Any(entry => entry <= 0))
            {
                // A row whose credit note cannot be told is one that may be missed.
                throw new InvalidOperationException($"SQL query '{CandidateQueryCode}' returned a row with no credit note DocEntry.");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "Could not ask SAP which credit notes of customer {CardCode} may be against invoice {InvoiceDocNum}; reading all of them since {From:yyyy-MM-dd}",
                cardCode,
                invoice.DocNum,
                from);
            return await sap.GetCreditNotesByCustomerAsync(cardCode, from, to, cancellationToken);
        }

        var candidates = entries.Count == 0
            ? []
            : await sap.GetCreditNotesByDocEntriesAsync(entries, cancellationToken);

        logger.LogInformation(
            "Read {CandidateCount} credit notes of customer {CardCode} that may be against invoice {InvoiceDocNum} in {ElapsedMs:F0} ms",
            candidates.Count,
            cardCode,
            invoice.DocNum,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return candidates;
    }

    /// <summary>
    /// The live credit notes among <paramref name="creditNotes"/> the platform files against
    /// <paramref name="invoice"/>. Reads, once per number, the invoices SAP holds under the numbers their
    /// Customer Ref. No. carries, since a memo copied from this invoice is filed elsewhere when that names
    /// another of the customer's invoices.
    /// </summary>
    public static async Task<IReadOnlyList<SAPCreditNote>> EarlierCreditsAgainstAsync(
        ISAPServiceLayerClient sap,
        Invoice invoice,
        IEnumerable<SAPCreditNote> creditNotes,
        CancellationToken cancellationToken)
    {
        // Only a memo that names this invoice or was copied from it can be filed against it.
        var candidates = creditNotes
            .Where(Credits)
            .Where(note => SapCreditNoteOriginalInvoice.CustomerReferenceDocNum(note.NumAtCard) == invoice.DocNum
                           || SapCreditNoteOriginalInvoice.BaseLinkOf(note).InvoiceDocEntries.Contains(invoice.DocEntry))
            .DistinctBy(note => note.DocEntry)
            .ToList();

        var numbers = candidates
            .Select(note => SapCreditNoteOriginalInvoice.CustomerReferenceDocNum(note.NumAtCard))
            .OfType<int>()
            .Distinct()
            .ToList();

        var reads = numbers.Select(number => sap.GetInvoiceHeadersByDocNumAsync(number, cancellationToken)).ToList();
        var answers = await Task.WhenAll(reads);
        var invoicesNumbered = numbers
            .Zip(answers, (number, numbered) => (number, (IReadOnlyList<Invoice>)numbered))
            .ToDictionary(pair => pair.number, pair => pair.Item2);

        return EarlierCreditsAgainst(invoice, candidates, invoicesNumbered);
    }

    /// <summary>
    /// The live credit notes among <paramref name="creditNotes"/> the platform files against
    /// <paramref name="invoice"/>, given every invoice SAP holds under each number their Customer Ref. No.
    /// carries. Only memos in the invoice's currency count: ZIMRA files no other against its receipt. Reads
    /// nothing.
    /// </summary>
    public static IReadOnlyList<SAPCreditNote> EarlierCreditsAgainst(
        Invoice invoice,
        IEnumerable<SAPCreditNote> creditNotes,
        IReadOnlyDictionary<int, IReadOnlyList<Invoice>> invoicesNumbered) =>
        creditNotes
            .Where(Credits)
            .Where(note => SameCurrency(note.DocCurrency, invoice.DocCurrency))
            .Where(note => SapCreditNoteOriginalInvoice.FiledAgainst(note, invoicesNumbered) == invoice.DocEntry)
            .DistinctBy(note => note.DocEntry)
            .OrderBy(note => note.DocEntry)
            .ToList();

    /// <summary>
    /// The refusal for a draft whose total does not fit on <paramref name="room"/>; success when it does,
    /// or when the draft names no invoice.
    /// </summary>
    public static ErrorOr<Success> Check(SAPCreditNote draft, Room? room, ILogger logger)
    {
        if (room is null || room.Admits(draft))
        {
            return Result.Success;
        }

        logger.LogWarning(
            "Draft {DraftEntry} credits {DraftTotal} {Currency} against invoice {InvoiceDocNum} of {InvoiceTotal} with {Credited} already credited ({OnPlatform} on the platform, {Unlisted} of it shown only by ZIMRA); refusing the add",
            draft.DocEntry, AmountOf(draft), room.Currency, room.Invoice.DocNum, room.InvoiceTotal, room.AlreadyCredited, room.CreditedOnPlatform, room.UnlistedCredit);
        return Errors.CreditNoteApproval.ExceedsInvoice(Describe(draft, room));
    }

    /// <summary>The sentence the page shows and the refusal carries.</summary>
    public static string Describe(SAPCreditNote draft, Room room) =>
        $"Not added: this credit note is {Money(room, AmountOf(draft))}, but {Standing(room)} "
        + "ZIMRA will not fiscalise a credit note that credits more than its invoice. Lower the quantities, "
        + "or correct the draft in SAP, so it is no more than what is left.";

    /// <summary>
    /// "invoice 820986 is USD 1,027.95, and credit note 64117 has already credited USD 150.15 of it. Only
    /// USD 877.80 is left to credit." — the invoice's standing, for the refusal and the approval drawer. When
    /// ZIMRA shows more than the credit notes known by number: "…, and ZIMRA already shows USD 1,120.35 credited
    /// against it. Nothing is left to credit on it."
    /// </summary>
    public static string Standing(Room room)
    {
        var credits = room.ZimraShowsMore ? PlatformLabels(room) : CreditLabels(room);
        var earlier = credits.Count switch
        {
            0 when room.ZimraShowsMore => $", and ZIMRA already shows {Money(room, room.AlreadyCredited)} credited against it",
            1 when room.ZimraShowsMore => $", and ZIMRA already shows {Money(room, room.AlreadyCredited)} credited against it, credit note {credits[0]} included",
            _ when room.ZimraShowsMore => $", and ZIMRA already shows {Money(room, room.AlreadyCredited)} credited against it, credit notes {string.Join(", ", credits)} included",
            0 when room.AlreadyCredited > 0 => $", and {Money(room, room.AlreadyCredited)} of it is already credited",
            0 => string.Empty,
            1 => $", and credit note {credits[0]} has already credited {Money(room, room.AlreadyCredited)} of it",
            _ => $", and credit notes {string.Join(", ", credits)} have already credited {Money(room, room.AlreadyCredited)} of it"
        };

        var left = room.Left > 0
            ? $"Only {Money(room, room.Left)} is left to credit."
            : "Nothing is left to credit on it.";

        var named = room.NamedOverCopiedLines
            ? " (named in Customer Ref. No., not the invoice the lines were copied from)"
            : string.Empty;

        var revMax = room.Platform is { IsLegacy: true } ? ", filed by REVMax before the fiscal console," : string.Empty;

        return $"invoice {room.Invoice.DocNum}{named}{revMax} is {Money(room, room.InvoiceTotal)}{earlier}. {left}";
    }

    /// <summary>
    /// Every credit counted, by the number it is known under: the platform's (REVMax's marked), then the SAP
    /// memos it has not filed yet, or, when ZIMRA shows more than those come to, what it shows, which has no number.
    /// </summary>
    public static IReadOnlyList<string> CreditLabels(Room room) =>
    [
        .. PlatformLabels(room),
        .. room.ZimraShowsMore
            ? [OtherCreditsAtZimra]
            : room.EarlierCreditNotes.Select(note => note.DocNum.ToString(CultureInfo.InvariantCulture))
    ];

    /// <summary>What the fiscal console calls the credits ZIMRA shows without a document.</summary>
    internal const string OtherCreditsAtZimra = "other credits at ZIMRA";

    private static List<string> PlatformLabels(Room room) =>
        (room.Platform?.Credits ?? [])
        .Select(credit => credit.FiledByRevMax ? $"{credit.DocumentNo.Trim()} (filed by REVMax)" : credit.DocumentNo.Trim())
        .ToList();

    /// <summary>A document's amount in its own currency, as ZIMRA holds it: the foreign total when SAP has one.</summary>
    public static decimal AmountOf(SAPCreditNote document) => AmountOf(document.DocTotalFc, document.DocTotal);

    private static decimal AmountOf(decimal foreign, decimal local) => foreign != 0m ? Math.Abs(foreign) : Math.Abs(local);

    private static bool SameCurrency(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)
        || string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Money(Room room, decimal amount) => $"{room.Currency} {amount.ToString("N2", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Whether this is the SAP memo of a credit raised at a till, van or vending machine. That credit is filed
    /// with ZIMRA first, under the number the memo carries in Customer Ref. No., and only a filed one is posted
    /// to SAP (<c>DesktopCreditSapPoster</c>), so the platform's total for its own receipt holds it already.
    /// </summary>
    /// <remarks>
    /// Told by the number and not by finding it among <see cref="PlatformCreditStanding.Credits"/>: the total
    /// counts credits filed on every device, while the list names only those on the receipt's own.
    /// </remarks>
    private static bool IsMemoOfAFiledCredit(SAPCreditNote memo) =>
        memo.NumAtCard?.Trim().StartsWith(DesktopCreditNoteNumber.FiledPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Asks the platform; any failure becomes the note the drawer shows, never a refusal of its own.</summary>
    private static async Task<(PlatformCreditStanding? Standing, string? Note)> TryReadPlatformAsync(
        IPlatformCreditStanding platform,
        Invoice invoice,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var standing = await platform.ReadAsync(
                invoice.DocNum.ToString(CultureInfo.InvariantCulture),
                CreditStandingInvoiceTotal.Of(invoice.DocCurrency, AmountOf(invoice.DocTotalFc, invoice.DocTotal)),
                invoice.U_Van_saleorder,
                cancellationToken);
            return standing switch
            {
                null => (null, null),
                // Its detail, when there is one, says ZIMRA's page could not be read, so the figure may be short.
                { Found: true } => (standing, standing.Detail),
                _ => (standing, standing.Detail
                    ?? $"The fiscal console holds no receipt for invoice {invoice.DocNum}, so only SAP's credit notes are counted.")
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The platform is a second opinion on SAP's count, and its own preflight still refuses an
            // over-credit before ZIMRA sees it; an outage there must not stop every credit note here.
            logger.LogWarning(exception, "Could not ask the fiscal platform what is credited against invoice {InvoiceDocNum}; weighing on SAP's credit notes alone", invoice.DocNum);
            return (null, "The fiscal console could not be asked what is already credited against this invoice, so only SAP's credit notes are counted. Credits REVMax filed itself may be missing.");
        }
    }

    /// <summary>Neither a cancelled credit note nor the document that cancelled one credits anybody.</summary>
    private static bool Credits(SAPCreditNote creditNote) =>
        !string.Equals(creditNote.Cancelled, SapYesNo.Yes, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(creditNote.CancelStatus)
            || string.Equals(creditNote.CancelStatus, "csNo", StringComparison.OrdinalIgnoreCase));
}
