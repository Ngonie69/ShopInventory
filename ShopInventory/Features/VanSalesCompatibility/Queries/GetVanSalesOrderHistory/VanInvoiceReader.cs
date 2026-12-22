using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;

/// <summary>
/// Reads a van's invoices from SAP with their lines: the headers from the invoice list and the lines from one
/// query, because asking the list for lines takes about 65 ms an invoice.
/// </summary>
/// <remarks>
/// The lines are money a rep shows a customer, so an invoice keeps the ones the query gave only when they add
/// up to its own net total. Any other invoice — no lines came back, some are missing, a document discount or
/// freight sits outside them, or the query failed — has its lines read the way they always were, from the
/// document. That is slower and never wrong.
/// </remarks>
internal static class VanInvoiceReader
{
    /// <summary>How long the lines query may take before the lines are read from the documents instead.</summary>
    internal static readonly TimeSpan LinesQueryBudget = TimeSpan.FromSeconds(20);

    /// <summary>How far an invoice's lines may add up from its net total: rounding, and nothing more.</summary>
    private const decimal RoundingTolerance = 0.05m;

    /// <param name="sapClient">SAP.</param>
    /// <param name="logger">Told when the lines had to be read from the documents.</param>
    /// <param name="cardCode">The van's business partner.</param>
    /// <param name="fromDate">The window's first document date.</param>
    /// <param name="toDate">The window's last document date.</param>
    /// <param name="afterDocEntry">Only the invoices SAP added after this one, when set.</param>
    /// <param name="top">The most invoices to return.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<List<Invoice>> ReadAsync(
        ISAPServiceLayerClient sapClient,
        ILogger logger,
        string cardCode,
        DateTime fromDate,
        DateTime toDate,
        int? afterDocEntry,
        int top,
        CancellationToken cancellationToken)
    {
        var invoices = await sapClient.GetPagedInvoicesByOffsetAsync(
            0,
            top,
            docNum: null,
            cardCode: cardCode,
            fromDate: fromDate,
            toDate: toDate,
            vanSalesOnly: null,
            includeDocumentLines: false,
            cancellationToken: cancellationToken,
            afterDocEntry: afterDocEntry);

        if (invoices.Count == 0)
        {
            return invoices;
        }

        var lines = await QueryLinesAsync(sapClient, logger, cardCode, invoices, cancellationToken);
        var unmatched = new List<Invoice>();

        foreach (var invoice in invoices)
        {
            if (lines.TryGetValue(invoice.DocEntry, out var own) && AddUp(invoice, own))
            {
                invoice.DocumentLines = own;
            }
            else
            {
                unmatched.Add(invoice);
            }
        }

        if (unmatched.Count > 0)
        {
            logger.LogInformation(
                "Reading the lines of {UnmatchedCount} of {InvoiceCount} invoices for {CardCode} from the documents: the lines query did not account for them",
                unmatched.Count,
                invoices.Count,
                cardCode);

            var documents = (await sapClient.GetInvoiceHeadersByDocEntriesAsync(
                    unmatched.Select(invoice => invoice.DocEntry),
                    cancellationToken))
                .ToDictionary(document => document.DocEntry);

            foreach (var invoice in unmatched)
            {
                // An invoice listed with nothing on it looks exactly like one that sold nothing.
                invoice.DocumentLines = documents.TryGetValue(invoice.DocEntry, out var document)
                    ? document.DocumentLines
                    : throw new InvalidOperationException(
                        $"SAP listed invoice {invoice.DocNum} for {cardCode} and then did not return its lines.");
            }
        }

        return invoices;
    }

    private static async Task<Dictionary<int, List<InvoiceLine>>> QueryLinesAsync(
        ISAPServiceLayerClient sapClient,
        ILogger logger,
        string cardCode,
        List<Invoice> invoices,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(LinesQueryBudget);

        try
        {
            return await sapClient.GetVanInvoiceLinesAsync(
                cardCode,
                invoices.Min(invoice => invoice.DocEntry),
                invoices.Max(invoice => invoice.DocEntry),
                budget.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The invoice lines query for {CardCode} failed", cardCode);
            return [];
        }
    }

    private static bool AddUp(Invoice invoice, List<InvoiceLine> lines) =>
        Math.Abs(lines.Sum(line => line.LineTotal) - (invoice.DocTotal - invoice.VatSum)) <= RoundingTolerance;
}
