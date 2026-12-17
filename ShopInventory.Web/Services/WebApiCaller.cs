using Microsoft.AspNetCore.Components;

namespace ShopInventory.Web.Services;

/// <summary>
/// Whether a Blazor circuit may call the API as the Web app itself, with the key and no person's
/// token. One per circuit.
/// </summary>
/// <remarks>
/// Every API client this app keys carries the Web's <c>X-API-Key</c>, and that key holds the Admin
/// and ApiUser roles so the Web's own work (Quartz jobs, hosted services, the customer portal) can run
/// without a person's token. The API answers a request carrying the key and no bearer token as the
/// key. A signed-in member of staff sends their token beside it and is judged as themselves. A send
/// from a circuit that carries no token — nobody signed in, a token the auth state provider cleared,
/// or a service that sent on a client it never put the user's token on — was answered with the key's
/// Admin roles, whoever was using the page.
/// <para>
/// <see cref="CircuitApiKeyHandler"/> asks this, through <see cref="Current"/>, before a request
/// leaves: a request carrying no bearer token from a circuit goes without the key, unless the circuit
/// is the customer portal's and has proved its customer. The portal never sends its customer's token
/// to the API (the API does not hold the portal's signing secret), so its calls are the key's by
/// design. Staff pages always have a token to send, and one they send without it reaches the API as
/// anonymous. Work outside any circuit — Quartz jobs, hosted services — has no <see cref="Current"/>
/// and keeps the key, as does work inside <see cref="AsTheWebApp"/>.
/// </para>
/// <para>
/// The circuit is published by <see cref="WebApiCallerCircuitHandler"/> around each inbound activity
/// (render, event, JS interop), as an <see cref="AsyncLocal{T}"/>. A handler built by
/// <see cref="IHttpClientFactory"/> lives in the factory's own DI scope and cannot resolve the
/// circuit's services (see <see cref="ClientAuditHeaders"/>), but it runs in the caller's execution
/// context and so sees the caller's <see cref="AsyncLocal{T}"/>. A timer, a hub callback or a
/// <c>Task.Run</c> started inside an activity — a cache sweep under
/// <see cref="SapBackgroundPriority.Run"/> — captures it too.
/// </para>
/// <para>
/// The answer is read from the portal's session service, lazily, so a circuit that never sends without
/// a token never builds it. A circuit's services remain readable after the circuit is disposed; one
/// first asked after disposal answers as no circuit, which is how a send outside any circuit is treated.
/// </para>
/// </remarks>
public sealed class WebApiCaller(IServiceProvider circuitServices)
{
    private static readonly AsyncLocal<WebApiCaller?> Ambient = new();
    private static readonly AsyncLocal<string?> AmbientAppSurface = new();

    private ICustomerPortalSessionService? _portal;
    private NavigationManager? _navigation;

    /// <summary>The circuit the current code runs for, or null outside any circuit.</summary>
    public static WebApiCaller? Current => Ambient.Value;

    /// <summary>
    /// The part of the Web a call inside <see cref="AsTheWebApp(string?)"/> is made for, or null
    /// outside one, or when the scope named none. Read by <see cref="WebSurfaceHandler"/> when there is
    /// no <see cref="Current"/> circuit.
    /// </summary>
    public static string? AppSurface => AmbientAppSurface.Value;

    /// <summary>
    /// Whether the Web's key may go out from this circuit without a bearer token beside it: only for a
    /// portal customer whose session was proved.
    /// </summary>
    public bool MaySendTheKeyAlone
    {
        get
        {
            try
            {
                _portal ??= circuitServices.GetRequiredService<ICustomerPortalSessionService>();
                return _portal.HasVerifiedCustomer;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Which part of the Web this circuit is on: <see cref="WebApiClientIdentity.CustomerPortalSurface"/>
    /// while it shows a <c>/customer-portal</c> page, <see cref="WebApiClientIdentity.StaffSurface"/>
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// Read off the circuit's own address, the same rule App.razor uses to leave the staff stylesheets
    /// off a portal page, so a portal page that has not signed anybody in yet (sign-in, registration)
    /// still counts as the portal. A circuit whose address cannot be read — disposed, or not yet given
    /// one — answers staff.
    /// </remarks>
    public string Surface
    {
        get
        {
            try
            {
                _navigation ??= circuitServices.GetRequiredService<NavigationManager>();
                var path = _navigation.ToBaseRelativePath(_navigation.Uri);
                return IsCustomerPortalPath(path)
                    ? WebApiClientIdentity.CustomerPortalSurface
                    : WebApiClientIdentity.StaffSurface;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return WebApiClientIdentity.StaffSurface;
            }
        }
    }

    /// <summary>Whether a base-relative path is a portal page: <c>customer-portal</c> or below it.</summary>
    internal static bool IsCustomerPortalPath(string relativePath)
    {
        const string Portal = "customer-portal";
        return relativePath.StartsWith(Portal, StringComparison.OrdinalIgnoreCase)
               && (relativePath.Length == Portal.Length || relativePath[Portal.Length] is '/' or '?' or '#');
    }

    /// <summary>
    /// Runs the API requests made until the returned scope is disposed as the Web app itself, with
    /// the key, whoever the circuit is signed in as.
    /// </summary>
    /// <remarks>
    /// For a call the Web makes for its own purposes on a path nobody has signed in on yet, and whose
    /// answer the Web uses rather than shows: the business partner lookup behind a portal sign-in or
    /// registration. Not for sending something a page asked for: a member of staff's request carries
    /// their token (<see cref="ApiTokenAuthentication"/>), so the API judges it by them.
    /// <para>
    /// <paramref name="surface"/> names the part of the Web the call is made for (one of the
    /// <see cref="WebApiClientIdentity"/> surfaces), so the API's call timings count it there rather
    /// than as background work. It changes nothing else: the key still goes, whoever is signed in.
    /// </para>
    /// </remarks>
    public static IDisposable AsTheWebApp(string? surface = null)
    {
        var previous = Ambient.Value;
        var previousSurface = AmbientAppSurface.Value;
        Ambient.Value = null;
        AmbientAppSurface.Value = surface;
        return new Scope(previous, previousSurface);
    }

    /// <summary>Publishes <paramref name="caller"/> for the rest of the current execution context.</summary>
    internal static void Enter(WebApiCaller caller) => Ambient.Value = caller;

    private sealed class Scope(WebApiCaller? previous, string? previousSurface) : IDisposable
    {
        public void Dispose()
        {
            Ambient.Value = previous;
            AmbientAppSurface.Value = previousSurface;
        }
    }
}
