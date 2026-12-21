namespace ShopInventory.Configuration;

/// <summary>
/// Security configuration settings
/// </summary>
public class SecuritySettings
{
    /// <summary>
    /// API keys for service-to-service authentication
    /// </summary>
    public List<ApiKeyConfig> ApiKeys { get; set; } = new();

    /// <summary>
    /// The only routes a key may be used on, by the key's name. A key with no entry here is held to its
    /// roles alone. By name, not on the key's own entry, because a rotation runs two keys under one name
    /// at different positions in <see cref="ApiKeys"/>.
    /// </summary>
    public Dictionary<string, List<string>> ApiKeyRoutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the key named <paramref name="keyName"/> may be used on <paramref name="path"/>.
    /// </summary>
    public bool KeyMayCall(string keyName, string? path)
    {
        var routes = ApiKeyRoutes
            .Where(entry => string.Equals(entry.Key, keyName, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .FirstOrDefault();

        return routes is not { Count: > 0 } || routes.Any(route =>
            string.Equals(route.Trim().Trim('/'), path?.Trim('/'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Allowed origins for CORS
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = new();

    /// <summary>
    /// Enable HTTPS redirection
    /// </summary>
    public bool EnforceHttps { get; set; } = true;

    /// <summary>
    /// Enable HSTS (HTTP Strict Transport Security)
    /// </summary>
    public bool EnableHsts { get; set; } = true;

    /// <summary>
    /// Maximum failed login attempts before account lockout
    /// </summary>
    public int MaxFailedLoginAttempts { get; set; } = 5;

    /// <summary>
    /// Failed sign-ins from one address, across every account name, before the address is locked.
    /// </summary>
    /// <remarks>
    /// Every till in a shop shares the shop's public address, so this has to sit well above what a
    /// shop's honest mistakes add up to in <see cref="LockoutDurationMinutes"/>; one account's
    /// mistakes are held by <see cref="MaxFailedLoginAttempts"/>. See <see cref="Services.SignInThrottle"/>.
    /// </remarks>
    public int MaxFailedLoginAttemptsPerIpAddress { get; set; } = 25;

    /// <summary>
    /// Account lockout duration in minutes
    /// </summary>
    public int LockoutDurationMinutes { get; set; } = 15;

    /// <summary>
    /// Maximum allowed file upload size in MB
    /// </summary>
    public int MaxFileUploadSizeMB { get; set; } = 25;

    /// <summary>
    /// Allowed file extensions for uploads (comma-separated)
    /// </summary>
    public string AllowedFileExtensions { get; set; } = ".pdf,.doc,.docx,.xls,.xlsx,.csv,.jpg,.jpeg,.png,.gif,.txt,.zip";

    /// <summary>
    /// Enable idempotency key checking for write operations
    /// </summary>
    public bool EnableIdempotencyKeys { get; set; } = true;

    /// <summary>
    /// Idempotency key expiration in minutes (how long duplicate requests are blocked)
    /// </summary>
    public int IdempotencyKeyExpirationMinutes { get; set; } = 60;

    /// <summary>
    /// How long a claim whose post was issued and never completed is left alone before a retry may
    /// post again.
    /// </summary>
    /// <remarks>
    /// A claim is left open when the outcome of the post is genuinely unknown — a timeout, a dropped
    /// connection, a reply that could not be read. SAP may hold the document already, and a second
    /// invoice is a second fiscal receipt that cannot be withdrawn from ZIMRA, so within this window a
    /// retry that SAP cannot show the invoice for waits rather than posts.
    ///
    /// It only ever costs a wait when the post genuinely vanished: whenever SAP does hold the
    /// invoice, the probe finds it and the caller is handed the document immediately. Matches the
    /// window the background posting services use for the same decision. Set to 0 to switch it off.
    /// </remarks>
    public int IdempotencyUnresolvedPostGraceMinutes { get; set; } = 15;
}

/// <summary>
/// API Key configuration
/// </summary>
public class ApiKeyConfig
{
    /// <summary>
    /// The API key value
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Name/identifier for the API key owner
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Roles assigned to this API key
    /// </summary>
    public List<string> Roles { get; set; } = new();

    /// <summary>
    /// Whether this API key is active
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Expiration date for the API key (null = never expires)
    /// </summary>
    public DateTime? ExpiresAt { get; set; }
}
