using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Features.Invoices.Queries.GetPagedInvoices;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// What the Invoices list does when the caller leaves before SAP has answered.
/// </summary>
/// <remarks>
/// On 2026-11-30 a page whose caller had gone was logged at ERR as "Error retrieving paged invoices" and
/// answered <c>Invoice.CreationFailed</c>, on a read.
/// </remarks>
public sealed class GetPagedInvoicesCancellationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public GetPagedInvoicesCancellationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connection)
                .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task A_caller_who_leaves_is_not_logged_as_an_error_or_answered_with_a_failure()
    {
        using var leaving = new CancellationTokenSource();
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) =>
        {
            Assert.Equal(nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync), method.Name);
            leaving.Cancel();
            return Task.FromCanceled<List<Invoice>>(leaving.Token);
        });
        var logger = new CapturingLogger<GetPagedInvoicesHandler>();
        var handler = new GetPagedInvoicesHandler(
            _context,
            sap,
            StubProxy.Unused<IInvoiceFiscalStatusBackfillQueue>(),
            _cache,
            Options.Create(new SAPSettings { Enabled = true }),
            Options.Create(new FiscalisationSettings()),
            logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handler.Handle(new GetPagedInvoicesQuery(1, 20, null, null, null, null), leaving.Token));
        Assert.Empty(logger.AtOrAbove(LogLevel.Warning));
    }
}
