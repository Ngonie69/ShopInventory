using System.Security.Claims;
using Microsoft.JSInterop;

namespace ShopInventory.Web.Services;

/// <summary>The sessions of the browser this circuit serves.</summary>
public interface IBrowserSession
{
    /// <summary>Takes the session ids off the connection the circuit was opened on.</summary>
    void Attach(ClaimsPrincipal connection);

    /// <summary>The tokens of the signed-in session, or null when nobody is signed in.</summary>
    Task<BrowserSessionTokens?> ReadAsync(BrowserSessionKind kind);

    /// <summary>Starts a session for a sign-in, under a new id whatever the browser held before.</summary>
    Task BeginAsync(BrowserSessionKind kind, BrowserSessionTokens tokens);

    /// <summary>Keeps renewed tokens in the session already open.</summary>
    Task UpdateAsync(BrowserSessionKind kind, BrowserSessionTokens tokens);

    Task EndAsync(BrowserSessionKind kind);

    /// <summary>Holds this browser's other tabs off renewing the session until the result is disposed.</summary>
    Task<IDisposable?> LockAsync(BrowserSessionKind kind);
}

/// <inheritdoc cref="IBrowserSession"/>
public sealed class BrowserSessionContext(
    BrowserSessionStore store,
    IJSRuntime js,
    ILogger<BrowserSessionContext> logger) : IBrowserSession
{
    private readonly Dictionary<BrowserSessionKind, string> _ids = [];
    private readonly HashSet<BrowserSessionKind> _lookedForOldSignIn = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Attach(ClaimsPrincipal connection)
    {
        foreach (var kind in Enum.GetValues<BrowserSessionKind>())
        {
            if (BrowserSessionCookies.IdFrom(connection, kind) is { } id)
            {
                _ids[kind] = id;
            }
        }
    }

    public async Task<BrowserSessionTokens?> ReadAsync(BrowserSessionKind kind)
    {
        await _gate.WaitAsync();
        try
        {
            if (_ids.TryGetValue(kind, out var id) && await store.ReadAsync(kind, id) is { } tokens)
            {
                return tokens;
            }

            return await MoveOldSignInAsync(kind);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task BeginAsync(BrowserSessionKind kind, BrowserSessionTokens tokens)
    {
        await _gate.WaitAsync();
        try
        {
            if (_ids.TryGetValue(kind, out var previous))
            {
                await store.RemoveAsync(kind, previous);
            }

            await OpenAsync(kind, BrowserSessionStore.NewId(), tokens);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task UpdateAsync(BrowserSessionKind kind, BrowserSessionTokens tokens) =>
        _ids.TryGetValue(kind, out var id) ? store.UpdateAsync(kind, id, tokens) : Task.CompletedTask;

    public async Task EndAsync(BrowserSessionKind kind)
    {
        await _gate.WaitAsync();
        try
        {
            if (_ids.Remove(kind, out var id))
            {
                try
                {
                    await js.InvokeVoidAsync("browserSession.close", kind);
                }
                finally
                {
                    await store.RemoveAsync(kind, id);
                }
            }

            _lookedForOldSignIn.Add(kind);
            await js.InvokeVoidAsync("browserSession.forgetOld", kind);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IDisposable?> LockAsync(BrowserSessionKind kind) =>
        _ids.TryGetValue(kind, out var id) ? await store.LockAsync(kind, id) : null;

    private async Task<bool> OpenAsync(BrowserSessionKind kind, string id, BrowserSessionTokens tokens)
    {
        var ticket = await store.CreateAsync(kind, id, tokens);
        _ids[kind] = id;

        if (await js.InvokeAsync<bool>("browserSession.open", ticket))
        {
            return true;
        }

        logger.LogWarning("The browser did not collect its {Kind} session cookie; it is signed in until it reloads", kind);
        return false;
    }

    /// <summary>
    /// Moves a sign-in from before tokens were kept on the server, so nobody is signed out by the change.
    /// Those tokens last a week, so this can go once every browser has had one.
    /// </summary>
    private async Task<BrowserSessionTokens?> MoveOldSignInAsync(BrowserSessionKind kind)
    {
        if (_lookedForOldSignIn.Contains(kind))
        {
            return null;
        }

        var old = await js.InvokeAsync<OldSignIn?>("browserSession.readOld", kind);
        _lookedForOldSignIn.Add(kind);
        if (string.IsNullOrWhiteSpace(old?.AccessToken) || string.IsNullOrWhiteSpace(old.RefreshToken))
        {
            return null;
        }

        var id = BrowserSessionStore.IdForOldSignIn(kind, old.RefreshToken);
        if (await OpenAsync(kind, id, new BrowserSessionTokens(old.AccessToken, old.RefreshToken)))
        {
            await js.InvokeVoidAsync("browserSession.forgetOld", kind);
        }

        return await store.ReadAsync(kind, id);
    }

    private sealed record OldSignIn(string? AccessToken, string? RefreshToken);
}
