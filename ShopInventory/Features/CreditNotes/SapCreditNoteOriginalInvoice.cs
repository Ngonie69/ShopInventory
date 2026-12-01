using System.Globalization;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.CreditNotes;

/// <summary>
/// The A/R invoice a SAP credit memo reverses, picked the way the fiscal platform picks it.
/// </summary>
/// <remarks>
/// <para>
/// The platform's rule (<c>SapCreditNoteLinkResolver</c> in the Fiscalisation repository), kept identical
/// here because the two of them file the same memos: when they disagree, one path refuses a memo the
/// other would file, or worse, files it against a different receipt — and a fiscal credit note filed
/// against the wrong original cannot be withdrawn. The SAP guard <c>KEF_CREDIT_MEMO_CHECK</c>
/// (scripts/sap-credit-memo-guard) follows it too.
/// </para>
/// <list type="number">
/// <item>Customer Ref. No. (<c>NumAtCard</c>) first: when it is the DocNum of exactly one live A/R invoice
/// of the memo's own customer, that invoice, whatever the lines were copied from. Users type the invoice
/// they are correcting there, and copy lines from whichever invoice had them — in November 2026 memos were
/// copied from 2025 invoices. The platform moved to this order on 2026-11-20 (Fiscalisation #445).</item>
/// <item>Otherwise, lines copied from exactly one A/R invoice (<c>BaseType</c> 13): that invoice. Lines
/// with no base link are manual additions to a copied memo and are ignored.</item>
/// <item>Otherwise refused: lines copied from more than one invoice (one fiscal credit note reverses one
/// receipt), from something other than an invoice, or nothing copied and Customer Ref. No. naming no
/// invoice of the customer. A typo or the customer's own reference is refused rather than guessed into a
/// link that would credit an unrelated receipt.</item>
/// </list>
/// <para>
/// One copy of this rule for the app: the approval add weighs a draft against the invoice this picks, and
/// hands that same invoice to the fiscaliser.
/// </para>
/// </remarks>
public static class SapCreditNoteOriginalInvoice
{
    /// <summary>SAP <c>ObjType</c> for an A/R invoice, the only base document a fiscal credit note may reverse.</summary>
    public const int ArInvoiceBaseType = 13;

    /// <summary>What the memo's lines were copied from. Reads nothing.</summary>
    public static SapCreditNoteBaseLink BaseLinkOf(SAPCreditNote creditNote)
    {
        var invoiceEntries = new SortedSet<int>();
        var otherBaseTypes = new SortedSet<int>();

        foreach (var line in creditNote.DocumentLines ?? [])
        {
            if (line.BaseEntry is not > 0)
            {
                continue;
            }

            if (line.BaseType == ArInvoiceBaseType)
            {
                invoiceEntries.Add(line.BaseEntry.Value);
            }
            else
            {
                // As the platform reads it: a base link with no type is not an invoice link.
                otherBaseTypes.Add(line.BaseType ?? 0);
            }
        }

        return new SapCreditNoteBaseLink([.. invoiceEntries], [.. otherBaseTypes]);
    }

    /// <summary>
    /// The invoice number Customer Ref. No. holds, read as the platform reads it: ASCII digits only, trimmed,
    /// a positive <see cref="int"/>. Null for anything else, which is never sent to SAP.
    /// </summary>
    public static int? CustomerReferenceDocNum(string? numAtCard)
    {
        var reference = numAtCard?.Trim();
        return !string.IsNullOrEmpty(reference)
               && reference.All(char.IsAsciiDigit)
               && int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var docNum)
               && docNum > 0
            ? docNum
            : null;
    }

    /// <summary>
    /// The live A/R invoices of <paramref name="cardCode"/> among <paramref name="invoicesNumbered"/> — every
    /// invoice SAP holds with DocNum <paramref name="docNum"/>, one per numbering series. Customer Ref. No.
    /// names an invoice only when this is exactly one.
    /// </summary>
    public static IReadOnlyList<Invoice> OwnLiveInvoices(IEnumerable<Invoice> invoicesNumbered, int docNum, string? cardCode)
    {
        var customer = cardCode?.Trim();
        return invoicesNumbered
            .Where(invoice => invoice.DocNum == docNum && !IsCancelled(invoice))
            .Where(invoice => !string.IsNullOrEmpty(customer)
                              && string.Equals(invoice.CardCode?.Trim(), customer, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// The DocEntry of the invoice the platform files <paramref name="creditNote"/> against, from what is
    /// already read: <paramref name="invoicesNumbered"/> holds, for the number in its Customer Ref. No., every
    /// invoice SAP has with that DocNum. Null when it would be refused. Reads nothing.
    /// </summary>
    public static int? FiledAgainst(SAPCreditNote creditNote, IReadOnlyDictionary<int, IReadOnlyList<Invoice>> invoicesNumbered)
    {
        if (CustomerReferenceDocNum(creditNote.NumAtCard) is int docNum
            && invoicesNumbered.TryGetValue(docNum, out var numbered)
            && OwnLiveInvoices(numbered, docNum, creditNote.CardCode) is [var named])
        {
            return named.DocEntry;
        }

        return BaseLinkOf(creditNote).SingleInvoiceDocEntry;
    }

    /// <summary>The invoice the memo reverses, read from SAP, or the sentence saying why there is none.</summary>
    /// <param name="sap">Reads the invoice.</param>
    /// <param name="creditNote">The memo, with its lines, customer and Customer Ref. No.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    public static async Task<SapCreditNoteOriginalInvoiceResult> ResolveAsync(
        ISAPServiceLayerClient sap,
        SAPCreditNote creditNote,
        CancellationToken cancellationToken)
    {
        var reference = await ResolveCustomerReferenceAsync(sap, creditNote, cancellationToken);
        if (reference.Invoice is not null)
        {
            return reference;
        }

        var link = BaseLinkOf(creditNote);

        if (link.SingleInvoiceDocEntry is int baseDocEntry)
        {
            var invoice = await sap.GetInvoiceByDocEntryAsync(baseDocEntry, cancellationToken);

            return invoice is null
                ? SapCreditNoteOriginalInvoiceResult.Refused(
                    $"invoice DocEntry {baseDocEntry} could not be read from SAP, so the receipt it reverses cannot be found.")
                : SapCreditNoteOriginalInvoiceResult.Found(invoice);
        }

        if (link.InvoiceDocEntries.Count > 1)
        {
            return SapCreditNoteOriginalInvoiceResult.Refused(
                $"the credit note is copied from more than one invoice (base DocEntries {string.Join(", ", link.InvoiceDocEntries)}), " +
                "and a fiscal credit note reverses exactly one receipt. Split it into one credit note per invoice.");
        }

        if (link.OtherBaseTypes.Count > 0)
        {
            return SapCreditNoteOriginalInvoiceResult.Refused(
                $"the credit note is copied from base document type(s) {string.Join(", ", link.OtherBaseTypes)}, " +
                $"not an A/R invoice (type {ArInvoiceBaseType}), so there is no receipt for it to reverse.");
        }

        // Nothing copied: Customer Ref. No. was the only way to name the invoice, and it named none.
        return reference;
    }

    /// <summary>
    /// The DocNum in Customer Ref. No., found only when SAP has exactly one live A/R invoice with that DocNum
    /// for this memo's customer; otherwise why it names none, which refuses a memo with nothing copied.
    /// </summary>
    private static async Task<SapCreditNoteOriginalInvoiceResult> ResolveCustomerReferenceAsync(
        ISAPServiceLayerClient sap,
        SAPCreditNote creditNote,
        CancellationToken cancellationToken)
    {
        if (CustomerReferenceDocNum(creditNote.NumAtCard) is not int docNum)
        {
            var reference = creditNote.NumAtCard?.Trim();
            return SapCreditNoteOriginalInvoiceResult.Refused(
                string.IsNullOrEmpty(reference)
                    ? "the credit note is not based on an invoice and its Customer Ref. No. is empty, so there is no receipt for it to reverse. " +
                      "Put the original invoice's SAP number in Customer Ref. No., or create the credit note with Copy From on the invoice."
                    : $"the credit note is not based on an invoice and its Customer Ref. No. ('{reference}') is not an invoice number, " +
                      "so there is no receipt for it to reverse. Put the original invoice's SAP number in Customer Ref. No., " +
                      "or create the credit note with Copy From on the invoice.");
        }

        var cardCode = creditNote.CardCode?.Trim();
        var numbered = await sap.GetInvoiceHeadersByDocNumAsync(docNum, cancellationToken);
        var own = OwnLiveInvoices(numbered, docNum, cardCode);

        if (own is [var named])
        {
            return SapCreditNoteOriginalInvoiceResult.Found(named);
        }

        var live = numbered.Where(invoice => invoice.DocNum == docNum && !IsCancelled(invoice)).ToList();
        return own.Count switch
        {
            0 when live.Count > 0 => SapCreditNoteOriginalInvoiceResult.Refused(
                $"the credit note names invoice {docNum} in Customer Ref. No., but that invoice belongs to " +
                $"{string.Join(", ", live.Select(invoice => invoice.CardCode).Distinct())}, not {cardCode}. " +
                "A credit note can only reverse its own customer's invoice."),
            0 => SapCreditNoteOriginalInvoiceResult.Refused(
                $"the credit note names invoice {docNum} in Customer Ref. No., but SAP has no live A/R invoice with that number. " +
                "Correct Customer Ref. No. to the original invoice's SAP number."),
            _ => SapCreditNoteOriginalInvoiceResult.Refused(
                $"the credit note names invoice {docNum} in Customer Ref. No., and SAP has {own.Count} A/R invoices with that number " +
                $"for {cardCode} (one per numbering series). Create the credit note with Copy From on the original invoice instead.")
        };
    }

    // The platform's test: Cancelled alone, so the invoice SAP adds when a credit memo is cancelled
    // (CancelStatus csCancellation) is live to it, and so here.
    private static bool IsCancelled(Invoice invoice) =>
        invoice.Cancelled?.Trim() is { } cancelled
        && (cancelled.Equals(SapYesNo.Yes, StringComparison.OrdinalIgnoreCase)
            || cancelled.Equals("Y", StringComparison.OrdinalIgnoreCase)
            || cancelled.Equals("true", StringComparison.OrdinalIgnoreCase));
}
