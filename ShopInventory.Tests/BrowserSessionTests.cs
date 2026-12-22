using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using ShopInventory.Web.Data;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Sign-in tokens stay on the server. The browser has a cookie no script can read, collected with a ticket
/// that works once.
/// </summary>
public sealed class BrowserSessionTests : IDisposable
{
    private static readonly BrowserSessionTokens Tokens = new("access-1", "refresh-1");

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _services;
    private readonly MovableClock _clock = new();
    private readonly BrowserSessionStore _store;

    public BrowserSessionTests()
    {
        _connection.Open();
        _services = new ServiceCollection()
            .AddDbContextFactory<WebAppDbContext>(options => options.UseSqlite(_connection))
            .BuildServiceProvider();
        using var db = NewContext();
        db.Database.EnsureCreated();
        _store = new BrowserSessionStore(
            _services.GetRequiredService<IDbContextFactory<WebAppDbContext>>(), new EphemeralDataProtectionProvider(), _clock);
    }

    [Fact]
    public async Task What_the_database_holds_is_neither_the_cookie_nor_a_token()
    {
        var id = BrowserSessionStore.NewId();
        var ticket = await _store.CreateAsync(BrowserSessionKind.Staff, id, Tokens);

        using var db = NewContext();
        var row = await db.BrowserSessions.SingleAsync();
        Assert.DoesNotContain(id, row.IdHash);
        Assert.DoesNotContain("access-1", row.Tokens);
        Assert.DoesNotContain("refresh-1", row.Tokens);
        Assert.DoesNotContain(id, ticket);
        Assert.Equal(Tokens, await _store.ReadAsync(BrowserSessionKind.Staff, id));
    }

    [Fact]
    public async Task A_ticket_is_good_once()
    {
        var id = BrowserSessionStore.NewId();
        var ticket = await _store.CreateAsync(BrowserSessionKind.Staff, id, Tokens);

        Assert.Equal((BrowserSessionKind.Staff, id), await _store.RedeemAsync(ticket));
        Assert.Null(await _store.RedeemAsync(ticket));
        Assert.Null(await _store.RedeemAsync("made up"));
    }

    [Fact]
    public async Task A_ticket_is_no_good_after_a_minute()
    {
        _clock.Now -= TimeSpan.FromMinutes(2);
        var ticket = await _store.CreateAsync(BrowserSessionKind.Staff, BrowserSessionStore.NewId(), Tokens);

        Assert.Null(await _store.RedeemAsync(ticket));
    }

    [Fact]
    public async Task A_customers_session_is_not_a_staff_one()
    {
        var id = BrowserSessionStore.NewId();
        await _store.CreateAsync(BrowserSessionKind.Customer, id, Tokens);

        Assert.Null(await _store.ReadAsync(BrowserSessionKind.Staff, id));
    }

    [Fact]
    public async Task Tokens_copied_to_another_session_do_not_open_there()
    {
        var (mine, theirs) = (BrowserSessionStore.NewId(), BrowserSessionStore.NewId());
        await _store.CreateAsync(BrowserSessionKind.Staff, mine, new("mine", "r1"));
        await _store.CreateAsync(BrowserSessionKind.Staff, theirs, new("theirs", "r2"));
        using (var db = NewContext())
        {
            var rows = await db.BrowserSessions.ToListAsync();
            (rows[0].Tokens, rows[1].Tokens) = (rows[1].Tokens, rows[0].Tokens);
            await db.SaveChangesAsync();
        }

        Assert.Null(await _store.ReadAsync(BrowserSessionKind.Staff, mine));
    }

    [Fact]
    public async Task An_unused_session_ends_and_a_renewal_keeps_it()
    {
        var id = BrowserSessionStore.NewId();
        await _store.CreateAsync(BrowserSessionKind.Staff, id, Tokens);
        _clock.Now += TimeSpan.FromDays(20);
        await _store.UpdateAsync(BrowserSessionKind.Staff, id, Tokens with { AccessToken = "access-2" });
        _clock.Now += TimeSpan.FromDays(20);
        Assert.Equal("access-2", (await _store.ReadAsync(BrowserSessionKind.Staff, id))?.AccessToken);

        _clock.Now += TimeSpan.FromDays(11);
        Assert.Null(await _store.ReadAsync(BrowserSessionKind.Staff, id));

        await _store.CreateAsync(BrowserSessionKind.Staff, BrowserSessionStore.NewId(), Tokens);
        using var db = NewContext();
        Assert.Equal(1, await db.BrowserSessions.CountAsync());
    }

    [Fact]
    public async Task Signing_out_ends_the_session_for_every_tab()
    {
        var browser = new Browser(_store);
        var first = browser.OpenTab();
        await first.BeginAsync(BrowserSessionKind.Staff, Tokens);
        var second = browser.OpenTab();
        Assert.Equal(Tokens, await second.ReadAsync(BrowserSessionKind.Staff));

        await first.EndAsync(BrowserSessionKind.Staff);

        Assert.Null(await second.ReadAsync(BrowserSessionKind.Staff));
        Assert.Empty(browser.Cookies);
        await second.UpdateAsync(BrowserSessionKind.Staff, Tokens);
        Assert.Null(await browser.OpenTab().ReadAsync(BrowserSessionKind.Staff));
    }

    /// <summary>A cookie planted before the sign-in names nothing after it.</summary>
    [Fact]
    public async Task A_sign_in_never_keeps_the_id_the_browser_came_with()
    {
        var browser = new Browser(_store);
        var tab = browser.OpenTab();
        await tab.BeginAsync(BrowserSessionKind.Staff, Tokens);
        var before = browser.Cookies[BrowserSessionKind.Staff];

        await browser.OpenTab().BeginAsync(BrowserSessionKind.Staff, new("access-2", "refresh-2"));

        Assert.NotEqual(before, browser.Cookies[BrowserSessionKind.Staff]);
        Assert.Null(await _store.ReadAsync(BrowserSessionKind.Staff, before));
    }

    /// <summary>Nobody is signed out by the change, and two tabs making it at once share one session.</summary>
    [Fact]
    public async Task A_sign_in_from_local_storage_is_moved_and_removed()
    {
        var browser = new Browser(_store) { OldAccessToken = "old-access", OldRefreshToken = "old-refresh" };
        var (first, second) = (browser.OpenTab(), browser.OpenTab());

        Assert.Equal("old-access", (await first.ReadAsync(BrowserSessionKind.Staff))?.AccessToken);
        browser.OldAccessToken = "old-access";
        browser.OldRefreshToken = "old-refresh";
        await first.UpdateAsync(BrowserSessionKind.Staff, new("renewed", "refresh-2"));

        Assert.Equal("renewed", (await second.ReadAsync(BrowserSessionKind.Staff))?.AccessToken);
        Assert.Null(browser.OldRefreshToken);
        Assert.Equal("renewed", (await browser.OpenTab().ReadAsync(BrowserSessionKind.Staff))?.AccessToken);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://sis.kefaloscheese.com", true)]
    [InlineData("http://10.10.10.9:5107", true)]
    [InlineData("https://shop.kefaloscheese.com", false)]
    [InlineData("https://sis.kefaloscheese.com.example.com", false)]
    [InlineData("null", false)]
    public void Another_sites_page_does_not_bring_the_session_along(string? origin, bool read)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ReverseProxy:ForwardedHosts:0"] = "sis.kefaloscheese.com"
                }).Build()).BuildServiceProvider()
        };
        context.Request.Host = new HostString("10.10.10.9", 5107);
        context.Request.Headers.Cookie = $"{BrowserSessionCookies.NameOf(BrowserSessionKind.Staff)}=abc";
        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }

        Assert.Equal(read ? "abc" : null, BrowserSessionCookies.Read(context.Request, BrowserSessionKind.Staff));

        var described = new ClaimsPrincipal(BrowserSessionCookies.Describe(context.Request));
        Assert.Equal(read ? "abc" : null, BrowserSessionCookies.IdFrom(described, BrowserSessionKind.Staff));
        Assert.False(described.Identity!.IsAuthenticated);
    }

    private WebAppDbContext NewContext() =>
        _services.GetRequiredService<IDbContextFactory<WebAppDbContext>>().CreateDbContext();

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    /// <summary>A browser's cookies and old localStorage, and app.js's side of the hand-over.</summary>
    private sealed class Browser(BrowserSessionStore store) : IJSRuntime
    {
        public Dictionary<BrowserSessionKind, string> Cookies { get; } = [];

        public string? OldAccessToken { get; set; }

        public string? OldRefreshToken { get; set; }

        public BrowserSessionContext OpenTab()
        {
            var tab = new BrowserSessionContext(store, this, NullLogger<BrowserSessionContext>.Instance);
            tab.Attach(new ClaimsPrincipal(new ClaimsIdentity(
                Cookies.Select(cookie => new Claim($"browser-session:{cookie.Key}", cookie.Value)))));
            return tab;
        }

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            switch (identifier)
            {
                case "browserSession.open":
                    if (await store.RedeemAsync((string)args![0]!) is not { } session)
                    {
                        return (TValue)(object)false;
                    }

                    Cookies[session.Kind] = session.Id;
                    return (TValue)(object)true;

                case "browserSession.close":
                    Cookies.Remove((BrowserSessionKind)args![0]!);
                    return default!;

                case "browserSession.forgetOld":
                    (OldAccessToken, OldRefreshToken) = (null, null);
                    return default!;

                case "browserSession.readOld":
                    return OldAccessToken is null
                        ? default!
                        : (TValue)Activator.CreateInstance(typeof(TValue), OldAccessToken, OldRefreshToken)!;

                default:
                    throw new InvalidOperationException($"{identifier} was not expected to be called.");
            }
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
