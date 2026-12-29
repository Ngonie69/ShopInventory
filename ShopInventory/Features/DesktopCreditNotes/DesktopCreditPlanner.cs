using ShopInventory.Common.Sales;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.DesktopCreditNotes;

/// <summary>Only quantities and a reason come from the client; fiscal values come from the original receipt.</summary>
public static class DesktopCreditPlanner
{
    public static DesktopCreditPlan Build(DesktopCreditSource source, CreateDesktopCreditRequest request,
        IReadOnlyDictionary<int, decimal> reserved, decimal reservedAmount, DateTime now)
    {
        if (!Guid.TryParseExact(request.RequestKey, "N", out _))
            throw new InvalidOperationException("A stable request key is required.");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            throw new InvalidOperationException("Enter a reason of at most 500 characters.");
        var notes = ReceiptNotes(request);
        if (notes.Length > 500)
            throw new InvalidOperationException("The reason and note together must be at most 500 characters.");
        if (request.Lines is not { Count: > 0 } ||
            request.Lines.Select(l => l.LineNo).Distinct().Count() != request.Lines.Count)
            throw new InvalidOperationException("Select each original receipt line at most once.");
        var lines = new List<LineApiRequest>();
        foreach (var selection in request.Lines.OrderBy(l => l.LineNo))
        {
            var original = source.Lines.SingleOrDefault(l => l.LineNo == selection.LineNo)
                ?? throw new InvalidOperationException("A selected line is not on the original receipt.");
            var remaining = original.Quantity - reserved.GetValueOrDefault(original.LineNo);
            if (selection.Quantity <= 0 || selection.Quantity > remaining ||
                decimal.Round(selection.Quantity, 6) != selection.Quantity)
                throw new InvalidOperationException($"Invalid quantity for {original.Name}; {remaining} remains available.");
            lines.Add(new LineApiRequest
            {
                Name = original.Name, Quantity = selection.Quantity, Price = -original.UnitPrice,
                TaxId = original.TaxId, TaxPercent = original.TaxPercent,
                TaxCode = original.TaxCode, HsCode = original.HsCode
            });
        }
        var amount = lines.Sum(l => Round(Math.Abs(l.Price) * l.Quantity));
        if (amount <= 0 || amount + reservedAmount + source.ExternalCreditedAmount > source.OriginalTotal)
        {
            var remaining = Math.Max(0m, source.OriginalTotal - reservedAmount - source.ExternalCreditedAmount);
            var elsewhere = source.ExternalCredits is { Count: > 0 } credits
                ? $" ZIMRA already holds credits against it from {string.Join("; ", credits)}."
                : "";
            throw new InvalidOperationException(remaining <= 0
                ? $"The original receipt has already been fully credited.{elsewhere}"
                : $"The credit exceeds the original receipt's remaining balance of {source.Currency} "
                  + $"{remaining.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}.{elsewhere}");
        }
        if (source.DeviceId <= 0 || source.FiscalDayNo <= 0 || source.ReceiptGlobalNo <= 0)
            throw new InvalidOperationException("The original device, fiscal day and receipt number are required.");
        return new DesktopCreditPlan(source, request.Lines.OrderBy(l => l.LineNo).ToList(),
            new SubmitReceiptApiRequest
            {
                InvoiceNo = $"{DesktopCreditNoteNumber.FiledPrefix}{request.RequestKey}", ReceiptType = ReceiptType.CreditNote,
                Currency = source.Currency, ReceiptDate = now, TaxInclusive = true,
                PaymentType = MoneyType.Credit, PaymentAmount = -amount, Lines = lines,
                ReceiptNotes = notes, ReceiptPrintForm = ReceiptPrintForm.InvoiceA4,
                Buyer = source.Buyer,
                CreditDebitNote = new CreditDebitNoteApiRequest
                {
                    ReceiptID = source.ReceiptId,
                    DeviceID = source.DeviceId, FiscalDayNo = source.FiscalDayNo,
                    ReceiptGlobalNo = source.ReceiptGlobalNo
                }
            }, amount);
    }

    /// <summary>What the credit receipt prints: the reason, then the operator's note when there is one.</summary>
    /// <remarks>
    /// The reason stays on its own in the credit's <c>Reason</c>, because SAP takes it as the line's
    /// return reason and refuses a value its list does not define. The note only ever travels here.
    /// </remarks>
    public static string ReceiptNotes(CreateDesktopCreditRequest request) =>
        string.IsNullOrWhiteSpace(request.Note)
            ? request.Reason.Trim()
            : $"{request.Reason.Trim()} — {request.Note.Trim()}";

    /// <summary>The operator's note, read back out of what <see cref="ReceiptNotes"/> printed. Null when there was none.</summary>
    /// <remarks>
    /// The note is not stored on its own: the plan is what the credit files, and it carries the note
    /// after the reason. <paramref name="reason"/> is the credit's stored, trimmed reason.
    /// </remarks>
    public static string? NoteOf(string? receiptNotes, string reason)
    {
        var prefix = $"{reason.Trim()} — ";
        return receiptNotes is not null && receiptNotes.StartsWith(prefix, StringComparison.Ordinal)
            && receiptNotes.Length > prefix.Length
            ? receiptNotes[prefix.Length..]
            : null;
    }

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
