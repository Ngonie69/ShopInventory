using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.Invoices.Queries.GetInvoicesByCustomer;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// What one page of a customer's invoices costs SAP, and what it says about the pages after it.
/// </summary>
/// <remarks>
/// On 2026-11-30 a handset walked SIM001 FCA's whole history 25 invoices at a time, 122 pages in 85 seconds,
/// and every page asked SAP for the page and for a fresh count.
/// </remarks>
public sealed class GetInvoicesByCustomerPagingTests : IDisposable
{
    private const string Customer = "SIM001 FCA";

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly List<Invoice> _sapInvoices = [];
    private int _pageReads;
    private int _countReads;

    public GetInvoicesByCustomerPagingTests()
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
    public async Task A_walk_of_every_page_reads_the_count_once()
    {
        HasInvoices(60);

        var pages = new List<InvoiceDateResponseDto>();
        for (var page = 1; page <= 3; page++)
        {
            pages.Add(await Page(page));
        }

        Assert.Equal(3, _pageReads);
        Assert.Equal(1, _countReads);
        Assert.Equal([true, true, false], pages.Select(page => page.HasMore));
        Assert.Equal([25, 25, 10], pages.Select(page => page.Count));
        Assert.All(pages, page =>
        {
            Assert.Equal(60, page.TotalCount);
            Assert.Equal(3, page.TotalPages);
        });
    }

    [Fact]
    public async Task Page_one_always_reads_a_fresh_count()
    {
        HasInvoices(60);
        await Page(1);

        HasInvoices(70);
        var again = await Page(1);

        Assert.Equal(2, _countReads);
        Assert.Equal(70, again.TotalCount);
    }

    [Fact]
    public async Task A_count_older_than_the_walk_does_not_end_it_early()
    {
        HasInvoices(50);
        Assert.Equal(50, (await Page(1)).TotalCount);

        // Ten more land in SAP while the walk is under way; the cached count still says 50.
        HasInvoices(60);

        var second = await Page(2);
        Assert.True(second.HasMore);
        Assert.Equal(51, second.TotalCount);

        var third = await Page(3);
        Assert.False(third.HasMore);
        Assert.Equal(10, third.Count);
        Assert.Equal(60, third.TotalCount);
    }

    [Fact]
    public async Task A_customer_with_one_page_costs_no_count()
    {
        HasInvoices(7);

        var page = await Page(1);

        Assert.Equal(0, _countReads);
        Assert.False(page.HasMore);
        Assert.Equal(7, page.TotalCount);
        Assert.Equal(1, page.TotalPages);
    }

    [Fact]
    public async Task A_page_past_the_end_still_reports_the_real_total()
    {
        HasInvoices(30);

        var page = await Page(5);

        Assert.Equal(1, _countReads);
        Assert.Equal(0, page.Count);
        Assert.False(page.HasMore);
        Assert.Equal(30, page.TotalCount);
        Assert.Equal(2, page.TotalPages);
    }

    [Fact]
    public async Task A_failed_count_is_not_kept_for_the_rest_of_the_walk()
    {
        // The Service Layer client answers 0 when $count fails.
        HasInvoices(60);
        _countAnswer = 0;
        var first = await Page(1);

        _countAnswer = null;
        var second = await Page(2);

        Assert.Equal(26, first.TotalCount);
        Assert.Equal(2, _countReads);
        Assert.Equal(60, second.TotalCount);
    }

    private int? _countAnswer;

    private void HasInvoices(int count)
    {
        _sapInvoices.Clear();
        _sapInvoices.AddRange(Enumerable.Range(1, count)
            .Reverse()
            .Select(number => new Invoice
            {
                DocEntry = 2_400_000 + number,
                DocNum = 820_000 + number,
                DocDate = "2026-11-30",
                CardCode = Customer,
                DocTotal = 10m
            }));
    }

    private async Task<InvoiceDateResponseDto> Page(int page)
    {
        var result = await Handler().Handle(
            new GetInvoicesByCustomerQuery(Customer, null, null, page, 25),
            CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private GetInvoicesByCustomerHandler Handler()
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(ISAPServiceLayerClient.GetPagedInvoicesByOffsetAsync):
                    _pageReads++;
                    var skip = (int)args![0]!;
                    var take = (int)args[1]!;
                    return Task.FromResult(_sapInvoices.Skip(skip).Take(take).ToList());
                case nameof(ISAPServiceLayerClient.GetInvoicesCountAsync):
                    _countReads++;
                    return Task.FromResult(_countAnswer ?? _sapInvoices.Count);
                default:
                    throw new InvalidOperationException($"SAP {method.Name} was not expected.");
            }
        });

        return new GetInvoicesByCustomerHandler(
            _context,
            sap,
            StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
            _cache,
            Options.Create(new SAPSettings { Enabled = true }),
            NullLogger<GetInvoicesByCustomerHandler>.Instance);
    }
}
