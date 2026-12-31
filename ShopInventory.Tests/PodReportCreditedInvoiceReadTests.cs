using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Caching;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Invoices.Queries.GetPodUploadStatus;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The emailed POD report adds the older invoices credited inside its dates, and reads them from SAP
/// without their lines. With lines, 402 of them took 30 seconds on 2026-12-22.
/// </summary>
public sealed class PodReportCreditedInvoiceReadTests : IDisposable
{
    private static readonly DateTime FromDate = new(2026, 12, 1);
    private static readonly DateTime ToDate = new(2026, 12, 22);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;

    public PodReportCreditedInvoiceReadTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task An_older_credited_invoice_is_listed_from_its_header_and_still_checked_for_crates()
    {
        await CreditAsync(invoiceDocEntry: 4200);

        var headersAsked = new List<int>();
        var crateRanges = new List<(int Start, int End)>();
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDateRangeAsync) =>
                Task.FromResult(new List<Invoice> { Header(9100, "Inside the dates") }),
            nameof(ISAPServiceLayerClient.GetPodInvoiceHeadersAsync) => Headers((IEnumerable<int>)args![0]!),
            nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryAsync) => Crates(method, args!),
            _ => throw new InvalidOperationException($"{method.Name} was not expected: it may read lines.")
        });

        var result = await CreateHandler(sap).Handle(
            new GetPodUploadStatusQuery(FromDate, ToDate, UserId: null, IncludeCreditNoteActivity: true),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal([4200], headersAsked);
        Assert.Equal(["Inside the dates", "Credited later"], result.Value.Items.Select(item => item.CardName));

        var credited = result.Value.Items.Single(item => item.DocEntry == 4200);
        Assert.Equal("9001", credited.CreditNoteNumber);
        Assert.False(credited.IsFullyCredited);

        // Its lines are no longer to hand, so the crate query is what says whether it carries any.
        Assert.Contains(crateRanges, range => range.Start <= 4200 && range.End >= 4200);

        Task<List<Invoice>> Headers(IEnumerable<int> docEntries)
        {
            headersAsked.AddRange(docEntries);
            return Task.FromResult(headersAsked.Select(docEntry => Header(docEntry, "Credited later")).ToList());
        }

        Task<List<Dictionary<string, object?>>> Crates(MethodInfo _, object?[] args)
        {
            Assert.Equal(GetPodUploadStatusHandler.CrateInvoiceClassificationQueryCode, args[0]);
            var parameters = (IReadOnlyDictionary<string, string>)args[3]!;
            crateRanges.Add((int.Parse(parameters["docEntryStart"]), int.Parse(parameters["docEntryEnd"])));
            return Task.FromResult(new List<Dictionary<string, object?>>());
        }
    }

    /// <summary>
    /// The report's amounts are SAP's dollars, a ZiG invoice's included. The pages and the workbooks print them as
    /// that, so a ZiG figure here would be shown as dollars.
    /// </summary>
    [Fact]
    public async Task A_ZiG_invoice_is_reported_in_the_dollars_SAP_keeps_it_in()
    {
        var invoice = Header(9100, "Inside the dates");
        (invoice.DocCurrency, invoice.DocTotal, invoice.DocTotalFc) = ("ZiG", 92.40m, 2772m);
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDateRangeAsync) => Task.FromResult(new List<Invoice> { invoice }),
            nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryAsync) => Task.FromResult(new List<Dictionary<string, object?>>()),
            _ => null
        });

        var result = await CreateHandler(sap).Handle(
            new GetPodUploadStatusQuery(FromDate, ToDate, UserId: null, IncludeCreditNoteActivity: true),
            CancellationToken.None);

        var item = Assert.Single(result.Value.Items);
        Assert.Equal((92.40m, "ZiG"), (item.DocTotal, item.DocCurrency));
    }

    [Fact]
    public void The_header_read_asks_for_no_lines()
    {
        var select = (string)typeof(SAPServiceLayerClient)
            .GetField("PodInvoiceHeaderSelect", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetRawConstantValue()!;

        Assert.DoesNotContain("DocumentLines", select, StringComparison.Ordinal);
        Assert.Contains("UserSign", select, StringComparison.Ordinal);
    }

    private static Invoice Header(int docEntry, string cardName) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry,
        DocDate = "2026-11-10",
        CardCode = "C001",
        CardName = cardName,
        DocTotal = 230m,
        DocCurrency = "USD"
    };

    private async Task CreditAsync(int invoiceDocEntry)
    {
        _context.SapCreditNoteSnapshots.Add(new SapCreditNoteSnapshotEntity
        {
            SapDocEntry = 7001,
            SapDocNum = 9001,
            DocDate = new DateTime(2026, 12, 10),
            SyncedAtUtc = DateTime.UtcNow,
            LastSeenInSapAtUtc = DateTime.UtcNow,
            Lines =
            [
                new SapCreditNoteLineSnapshotEntity
                {
                    CreditNoteDocEntry = 7001,
                    LineNum = 0,
                    BaseType = 13,
                    BaseEntry = invoiceDocEntry,
                    LineTotal = 100,
                    VatSum = 15,
                    CreditReason = "Returned"
                }
            ]
        });
        await _context.SaveChangesAsync();
    }

    private GetPodUploadStatusHandler CreateHandler(ISAPServiceLayerClient sap) => new(
        sap,
        StubProxy.For<IDocumentService>((method, _) =>
            method.Name == nameof(IDocumentService.GetPodStatusByDocEntriesAsync)
                ? Task.FromResult(new Dictionary<int, PodStatusInfo>())
                : throw new InvalidOperationException($"IDocumentService.{method.Name} was not expected.")),
        _context,
        Options.Create(new SAPSettings { Enabled = true }),
        Options.Create(new CreditNoteSyncSettings { Enabled = true, UseForPodReports = true }),
        StubProxy.Unused<IPodReportCacheStore>(),
        new PodReportWarmSet(),
        NullLogger<GetPodUploadStatusHandler>.Instance);
}
