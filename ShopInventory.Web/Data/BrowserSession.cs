namespace ShopInventory.Web.Data;

/// <summary>
/// A signed-in browser's tokens, kept here so that the browser never holds them. The browser has only a
/// cookie naming the session, which no script can read. See <see cref="Services.BrowserSessionStore"/>.
/// </summary>
public class BrowserSession
{
    /// <summary>SHA-256 of the id in the cookie: this table alone cannot be used to sign in.</summary>
    public string IdHash { get; set; } = string.Empty;

    /// <summary>The tokens, encrypted with the site's data-protection keys.</summary>
    public string Tokens { get; set; } = string.Empty;

    /// <summary>Set until the browser has collected its cookie, which it can do once.</summary>
    public string? TicketHash { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }
}
