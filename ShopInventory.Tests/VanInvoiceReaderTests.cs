using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesOrderHistory;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A van's invoice lines come from one query, and any invoice that query does not fully account for has its
/// lines read from the document instead.
/// </summary>
public sealed class VanInvoiceReaderTests
{
    private const string Van = "VAN009";

    private readonly List<int> _readFromDocument = [];
    private (string CardCode, int Start, int End)? _queried;

    [Fact]
    public async Task Lines_that_add_up_to_the_invoice_are_kept_and_no_document_is_read()
    {
        var invoices = await ReadAsync(
            [Header(12, net: 30m), Header(10, net: 34m)],
            _ => Task.FromResult(new Dictionary<int, List<InvoiceLine>>
            {
                [10] = [Line("MOZ", 24m), Line("FET", 10m)],
                [12] = [Line("MOZ", 30m)],
                [11] = [Line("NOT-LISTED", 5m)]
            }));

        Assert.Equal((Van, 10, 12), _queried);
        Assert.Empty(_readFromDocument);
        Assert.Equal(["MOZ"], invoices[0].DocumentLines!.Select(line => line.ItemCode));
        Assert.Equal(["MOZ", "FET"], invoices[1].DocumentLines!.Select(line => line.ItemCode));
    }

    [Fact]
    public async Task Only_the_invoices_that_do_not_add_up_are_read_from_their_documents()
    {
        var invoices = await ReadAsync(
            [Header(12, net: 30m), Header(11, net: 20m), Header(10, net: 34m)],
            _ => Task.FromResult(new Dictionary<int, List<InvoiceLine>>
            {
                [10] = [Line("MOZ", 24m)],
                [12] = [Line("MOZ", 30m)]
            }));

        Assert.Equal([11, 10], _readFromDocument);
        Assert.Equal(["MOZ", "DOCUMENT", "DOCUMENT"], invoices.Select(invoice => invoice.DocumentLines!.Single().ItemCode));
    }

    [Fact]
    public async Task A_failed_query_reads_every_document_and_does_not_fail_the_history()
    {
        var invoices = await ReadAsync(
            [Header(12, net: 30m), Header(10, net: 34m)],
            _ => throw new TimeoutException("all 2 VAN_INV_LINES slots are taken"));

        Assert.Equal([12, 10], _readFromDocument);
        Assert.All(invoices, invoice => Assert.Equal("DOCUMENT", invoice.DocumentLines!.Single().ItemCode));
    }

    [Fact]
    public async Task A_read_that_was_given_up_is_not_started_again_from_the_documents()
    {
        using var given = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(
            [Header(12, net: 30m)],
            token =>
            {
                given.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new Dictionary<int, List<InvoiceLine>>());
            },
            given.Token));

        Assert.Empty(_readFromDocument);
    }

    [Fact]
    public async Task No_invoices_means_no_further_read()
    {
        Assert.Empty(await ReadAsync([], _ => throw new InvalidOperationException("nothing to ask about")));
        Assert.Null(_queried);
    }

    private Task<List<Invoice>> ReadAsync(
        List<Invoice> headers,
        Func<CancellationToken, Task<Dictionary<int, List<InvoiceLine>>>> lines,
        CancellationToken cancellationToken = default)
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync):
                    return Task.FromResult(headers);
                case nameof(ISAPServiceLayerClient.GetVanInvoiceLinesAsync):
                    _queried = ((string)args![0]!, (int)args[1]!, (int)args[2]!);
                    return lines((CancellationToken)args[3]!);
                case nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocEntriesAsync):
                    _readFromDocument.AddRange((IEnumerable<int>)args![0]!);
                    return Task.FromResult(_readFromDocument
                        .Select(docEntry => new Invoice { DocEntry = docEntry, DocumentLines = [Line("DOCUMENT", 1m)] })
                        .ToList());
                default:
                    throw new InvalidOperationException($"{method.Name} was not expected.");
            }
        });

        return VanInvoiceReader.ReadAsync(
            sap, NullLogger.Instance, Van, new DateTime(2026, 12, 8), new DateTime(2026, 12, 22), null, 500, cancellationToken);
    }

    private static Invoice Header(int docEntry, decimal net) =>
        new() { DocEntry = docEntry, DocNum = docEntry, CardCode = Van, DocTotal = net * 1.155m, VatSum = net * 0.155m };

    private static InvoiceLine Line(string itemCode, decimal total) =>
        new() { ItemCode = itemCode, Quantity = 1m, LineTotal = total };
}
