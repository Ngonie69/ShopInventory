using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>Whose sign-in a session is. One browser can hold both.</summary>
public enum BrowserSessionKind
{
    Staff,
    Customer
}

/// <summary>What a sign-in gave the browser.</summary>
public sealed record BrowserSessionTokens(
    string AccessToken,
    string? RefreshToken,
    DateTime? ExpiresAt = null,
    PasswordStandingInfo? PasswordStanding = null);

/// <summary>
/// Keeps signed-in browsers' tokens on the server.
/// </summary>
/// <remarks>
/// They were in localStorage, where any script that ran on the page could read them and use them from
/// anywhere for a week. Now the browser has a random id in an HttpOnly cookie. A page is a circuit and
/// cannot set a cookie itself, so a sign-in gives it a ticket, good for one use within a minute, that it
/// posts to <see cref="BrowserSessionCookies.OpenPath"/> to be given the cookie.
/// </remarks>
public sealed class BrowserSessionStore(
    IDbContextFactory<WebAppDbContext> dbContextFactory,
    IDataProtectionProvider dataProtection,
    TimeProvider clock)
{
    /// <summary>How long a session nobody uses is kept. Its refresh token gives out before this.</summary>
    private static readonly TimeSpan Life = TimeSpan.FromDays(30);

    private static readonly TimeSpan TicketLife = TimeSpan.FromMinutes(1);

    /// <summary>Shared out between sessions by id, so two tabs renewing one session take turns.</summary>
    private readonly SemaphoreSlim[] _locks = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    public static string NewId() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// The id a sign-in still held in localStorage is moved to. The same tokens give the same id, so two
    /// tabs moving them at once share one session instead of renewing each other out of it.
    /// </summary>
    public static string IdForOldSignIn(BrowserSessionKind kind, string refreshToken) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes($"moved:{kind}:{refreshToken}")));

    /// <summary>Keeps the tokens under the id, and returns the ticket its cookie is collected with.</summary>
    public async Task<string> CreateAsync(BrowserSessionKind kind, string id, BrowserSessionTokens tokens)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        var now = clock.GetUtcNow().UtcDateTime;
        await db.BrowserSessions.Where(session => session.ExpiresAt < now).ExecuteDeleteAsync();

        var secret = NewId();
        var key = KeyOf(kind, id);
        var row = await db.BrowserSessions.FirstOrDefaultAsync(session => session.IdHash == key);
        if (row is null)
        {
            row = new BrowserSession { IdHash = key, CreatedAt = now, Tokens = Protect(key, tokens) };
            db.BrowserSessions.Add(row);
        }

        // A row already there is another tab's move of the same sign-in, and its tokens may be newer.
        row.TicketHash = Hash(secret);
        row.ExpiresAt = now + Life;
        await db.SaveChangesAsync();

        return TicketProtector.Protect(JsonSerializer.Serialize(new Ticket(kind, id, secret)), clock.GetUtcNow() + TicketLife);
    }

    /// <summary>The session a ticket is for, the first time it is used. Null after that, or when it is late.</summary>
    public async Task<(BrowserSessionKind Kind, string Id)?> RedeemAsync(string ticket)
    {
        Ticket opened;
        try
        {
            opened = JsonSerializer.Deserialize<Ticket>(TicketProtector.Unprotect(ticket))!;
        }
        catch (CryptographicException)
        {
            return null;
        }

        await using var db = await dbContextFactory.CreateDbContextAsync();
        var key = KeyOf(opened.Kind, opened.Id);
        var secretHash = Hash(opened.Secret);
        var redeemed = await db.BrowserSessions
            .Where(session => session.IdHash == key && session.TicketHash == secretHash)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.TicketHash, (string?)null));

        return redeemed == 1 ? (opened.Kind, opened.Id) : null;
    }

    public async Task<BrowserSessionTokens?> ReadAsync(BrowserSessionKind kind, string id)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        var key = KeyOf(kind, id);
        var now = clock.GetUtcNow().UtcDateTime;
        var kept = await db.BrowserSessions.AsNoTracking()
            .Where(session => session.IdHash == key && session.ExpiresAt > now)
            .Select(session => session.Tokens)
            .FirstOrDefaultAsync();

        try
        {
            return kept is null
                ? null
                : JsonSerializer.Deserialize<BrowserSessionTokens>(TokenProtector(key).Unprotect(kept));
        }
        catch (CryptographicException)
        {
            // The key it was encrypted with is gone. The person signs in again.
            return null;
        }
    }

    /// <summary>Puts renewed tokens in place. Does nothing for a session that was signed out meanwhile.</summary>
    public async Task UpdateAsync(BrowserSessionKind kind, string id, BrowserSessionTokens tokens)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        var key = KeyOf(kind, id);
        var kept = Protect(key, tokens);
        var expiresAt = clock.GetUtcNow().UtcDateTime + Life;
        await db.BrowserSessions
            .Where(session => session.IdHash == key)
            .ExecuteUpdateAsync(set => set
                .SetProperty(session => session.Tokens, kept)
                .SetProperty(session => session.ExpiresAt, expiresAt));
    }

    public async Task RemoveAsync(BrowserSessionKind kind, string id)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        var key = KeyOf(kind, id);
        await db.BrowserSessions.Where(session => session.IdHash == key).ExecuteDeleteAsync();
    }

    /// <summary>Holds other circuits off renewing this session until the result is disposed.</summary>
    public async Task<IDisposable> LockAsync(BrowserSessionKind kind, string id)
    {
        var turn = _locks[Convert.ToInt32(KeyOf(kind, id)[..2], 16) % _locks.Length];
        await turn.WaitAsync();
        return new Turn(turn);
    }

    private ITimeLimitedDataProtector TicketProtector =>
        dataProtection.CreateProtector("BrowserSession.Ticket").ToTimeLimitedDataProtector();

    /// <summary>Bound to its row, so tokens copied to another row do not open there.</summary>
    private IDataProtector TokenProtector(string key) => dataProtection.CreateProtector("BrowserSession.Tokens", key);

    private string Protect(string key, BrowserSessionTokens tokens) =>
        TokenProtector(key).Protect(JsonSerializer.Serialize(tokens));

    /// <summary>The kind is part of it, so a customer's cookie value is no session under the staff name.</summary>
    private static string KeyOf(BrowserSessionKind kind, string id) => Hash($"{kind}:{id}");

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Ticket(BrowserSessionKind Kind, string Id, string Secret);

    private sealed class Turn(SemaphoreSlim held) : IDisposable
    {
        private SemaphoreSlim? _held = held;

        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }
}
