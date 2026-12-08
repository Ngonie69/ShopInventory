using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.VanSalesCompatibility;
using ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesCustomers;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The van handset's partner reads. Signing in, refreshing, the customer list, a check-in and starting
/// the day each read the van account from SAP, and a refresh read it twice. In December 2026 that was
/// about 900 reads a day of partners that rarely change, each one waiting on Service Layer's 6 s stalls.
/// </summary>
public sealed class VanSalesPartnersTests : IDisposable
{
    private const string VanAccount = "VAN018";
    private static readonly Guid Rep = Guid.Parse("18181818-1818-1818-1818-181818181818");

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly List<string> _asked = [];
    private Func<string, BusinessPartnerDto?> _sapAnswer = code => new BusinessPartnerDto
    {
        CardCode = code,
        CardName = "Van Sales Bulawayo - Local",
        Currency = "USD",
        PriceListNum = 48,
        IsActive = true
    };

    public VanSalesPartnersTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        _context.Users.Add(new User
        {
            Id = Rep,
            Username = "van018",
            Email = "van018@example.com",
            PasswordHash = "x",
            Role = "Sales",
            IsActive = true,
            AssignedWarehouseCode = VanAccount,
            AssignedCostCentreCode = "CC018",
            AssignedBusinessPartnerCode = VanAccount
        });

        _context.RouteCustomers.Add(new RouteCustomerEntity
        {
            AssignedBusinessPartnerCode = VanAccount,
            Code = "ATHIENS",
            Name = "Athiens",
            IsActive = true,
            CreatedByUserId = Rep,
            CreatedAt = new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc)
        });

        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        _cache.Dispose();
    }

    [Fact]
    public async Task A_partner_read_once_is_not_asked_of_SAP_again()
    {
        var partners = Partners();

        var first = await partners.GetAsync(VanAccount, CancellationToken.None);
        var second = await partners.GetAsync(VanAccount, CancellationToken.None);

        Assert.Equal("Van Sales Bulawayo - Local", first?.CardName);
        Assert.Same(first, second);
        Assert.Equal([VanAccount], _asked);
    }

    /// <summary>The cache outlives a request: each request gets a new reader over the one shared cache.</summary>
    [Fact]
    public async Task The_next_request_reuses_what_the_last_one_read()
    {
        await Partners().GetAsync(VanAccount, CancellationToken.None);
        await Partners().GetAsync(VanAccount, CancellationToken.None);

        Assert.Single(_asked);
    }

    [Fact]
    public async Task The_code_is_trimmed_before_it_is_asked_for_or_kept()
    {
        var partners = Partners();

        await partners.GetAsync("  VAN018 ", CancellationToken.None);
        await partners.GetAsync(VanAccount, CancellationToken.None);

        Assert.Equal([VanAccount], _asked);
    }

    /// <summary>SAP's card codes are case-sensitive, so two codes differing only in case are two partners.</summary>
    [Fact]
    public async Task Codes_differing_only_in_case_are_kept_apart()
    {
        var partners = Partners();

        await partners.GetAsync("VAN018", CancellationToken.None);
        await partners.GetAsync("van018", CancellationToken.None);

        Assert.Equal(["VAN018", "van018"], _asked);
    }

    [Fact]
    public async Task A_partner_SAP_has_no_record_of_is_asked_for_again()
    {
        _sapAnswer = _ => null;
        var partners = Partners();

        Assert.Null(await partners.GetAsync(VanAccount, CancellationToken.None));
        Assert.Null(await partners.GetAsync(VanAccount, CancellationToken.None));

        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task A_failed_read_throws_and_is_not_kept()
    {
        _sapAnswer = _ => throw new SapReadFailedException(System.Net.HttpStatusCode.BadGateway, "Service Layer is down");
        var partners = Partners();

        await Assert.ThrowsAsync<SapReadFailedException>(() => partners.GetAsync(VanAccount, CancellationToken.None));

        _sapAnswer = code => new BusinessPartnerDto { CardCode = code, CardName = "Back again" };
        var partner = await partners.GetAsync(VanAccount, CancellationToken.None);

        Assert.Equal("Back again", partner?.CardName);
        Assert.Equal(2, _asked.Count);
    }

    /// <summary>
    /// What a refresh and a sign-in do: list the rep's shops, then name the route. SAP is asked once.
    /// </summary>
    [Fact]
    public async Task Listing_the_shops_and_naming_the_route_read_the_van_account_once()
    {
        var partners = Partners();
        var handler = new GetVanSalesCustomersHandler(_context, partners, NullLogger<GetVanSalesCustomersHandler>.Instance);

        var shops = await handler.Handle(new GetVanSalesCustomersQuery(Rep), CancellationToken.None);
        var routeName = await VanSalesRouteName.ResolveAsync(VanAccount, partners.GetAsync, NullLogger.Instance, CancellationToken.None);

        Assert.False(shops.IsError);
        Assert.Equal("USD", Assert.Single(shops.Value).Currency);
        Assert.Equal("Van Sales Bulawayo - Local", routeName);
        Assert.Equal([VanAccount], _asked);
    }

    /// <summary>
    /// A rep still gets their shops when the van account cannot be read: by name, without the account's
    /// currency or price list. The read is not kept, so the next screen tries SAP again.
    /// </summary>
    [Fact]
    public async Task The_shops_are_still_listed_when_the_van_account_cannot_be_read()
    {
        _sapAnswer = _ => throw new SapReadFailedException(System.Net.HttpStatusCode.BadGateway, "Service Layer is down");
        var handler = new GetVanSalesCustomersHandler(_context, Partners(), NullLogger<GetVanSalesCustomersHandler>.Instance);

        var shops = await handler.Handle(new GetVanSalesCustomersQuery(Rep), CancellationToken.None);
        await handler.Handle(new GetVanSalesCustomersQuery(Rep), CancellationToken.None);

        var shop = Assert.Single(shops.Value);
        Assert.Equal("Athiens", shop.Name);
        Assert.Equal(string.Empty, shop.Currency);
        Assert.Equal(2, _asked.Count);
    }

    private VanSalesPartners Partners() => new(Sap(), _cache);

    private ISAPServiceLayerClient Sap() =>
        StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            if (method.Name != nameof(ISAPServiceLayerClient.GetBusinessPartnerByCodeAsync))
            {
                throw new InvalidOperationException($"ISAPServiceLayerClient.{method.Name} was not expected.");
            }

            var code = (string)args![0]!;
            _asked.Add(code);
            try
            {
                return Task.FromResult(_sapAnswer(code));
            }
            catch (Exception ex)
            {
                return Task.FromException<BusinessPartnerDto?>(ex);
            }
        });
}
