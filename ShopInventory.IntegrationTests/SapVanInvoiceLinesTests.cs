using ShopInventory.Models;
using Xunit.Abstractions;

namespace ShopInventory.IntegrationTests;

/// <summary>
/// Compares the van invoice lines read by query with the same invoices read from their documents, field by
/// field, and prints how long each took.
/// </summary>
/// <remarks>
/// Run this before the query first goes live. Nothing offline can say that INV1 fills <c>BaseCard</c> on a row
/// with no base document, or that <c>PriceBefDi</c> is the Service Layer's <c>UnitPrice</c>. Read only, apart
/// from the one query object (<c>VAN_INV_LINES</c>) the app itself uses.
///
/// <para><c>scripts/Compare-VanInvoiceLines.ps1</c> runs it. <c>VAN_CARD_CODES</c> names the vans, comma separated; name one that sells in ZiG.
/// <c>VAN_DAYS</c> is how many days back to read (7).</para>
/// </remarks>
[Collection("SAP")]
public class SapVanInvoiceLinesTests(SapClientFixture fixture, ITestOutputHelper output)
{
    [SapSqlFact]
    public async Task Lines_read_by_query_match_the_documents()
    {
        var vans = (Environment.GetEnvironmentVariable("VAN_CARD_CODES") ?? "VAN009")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var days = int.TryParse(Environment.GetEnvironmentVariable("VAN_DAYS"), out var asked) ? asked : 7;
        var compared = 0;
        var inOtherCurrencies = 0;
        var differences = new List<string>();

        foreach (var van in vans)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var documents = await fixture.Client.GetPagedInvoicesByOffsetAsync(
                0, 100, cardCode: van, fromDate: DateTime.Today.AddDays(-days), toDate: DateTime.Today,
                includeDocumentLines: true);
            var documentsMs = timer.ElapsedMilliseconds;

            if (documents.Count == 0)
            {
                output.WriteLine($"{van}: no invoices in the last {days} days");
                continue;
            }

            timer.Restart();
            var queried = await fixture.Client.GetVanInvoiceLinesAsync(
                van, documents.Min(invoice => invoice.DocEntry), documents.Max(invoice => invoice.DocEntry));
            output.WriteLine(
                $"{van}: {documents.Count} invoices, {documents.Count(invoice => invoice.DocCurrency != "USD")} not in USD; "
                + $"documents {documentsMs} ms, query {timer.ElapsedMilliseconds} ms");

            foreach (var invoice in documents)
            {
                compared++;
                inOtherCurrencies += invoice.DocCurrency == "USD" ? 0 : 1;
                var expected = Shown(invoice.DocumentLines);
                var actual = Shown(queried.GetValueOrDefault(invoice.DocEntry));
                if (!expected.SequenceEqual(actual))
                {
                    differences.Add($"{van} invoice {invoice.DocNum}:\n  document {string.Join(" | ", expected)}\n  query    {string.Join(" | ", actual)}");
                }
            }
        }

        output.WriteLine($"compared {compared} invoices, {inOtherCurrencies} not in USD, {differences.Count} different");
        if (inOtherCurrencies == 0)
        {
            output.WriteLine("None was in ZiG, so the ZiG amounts are still unproven. Name a customer invoiced in ZiG.");
        }

        differences.Take(10).ToList().ForEach(output.WriteLine);
        Assert.True(compared > 0, "No invoices were compared, so this proves nothing. Name other vans or more days.");
        Assert.True(differences.Count == 0, $"{differences.Count} of {compared} invoices differ.\n{string.Join("\n", differences.Take(3))}");
    }

    /// <summary>Every field the van history reads off a line. SAP rounds a document's decimals to six places.</summary>
    private static List<string> Shown(IEnumerable<InvoiceLine>? lines) => (lines ?? [])
        .OrderBy(line => line.LineNum)
        .Select(line => FormattableString.Invariant(
            $"{line.LineNum} {line.ItemCode} '{line.ItemDescription}' {line.Quantity:0.######} x {line.UnitPrice:0.######} ({line.Price:0.######}) = {line.LineTotal:0.######} / {line.RowTotalFC ?? 0m:0.######}"))
        .ToList();
}
