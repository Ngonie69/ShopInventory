using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace ShopInventory.Models;

/// <summary>
/// User entity for authentication
/// </summary>
public class User
{
    /// <summary>
    /// Unique identifier for the user
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Username (unique, used for login)
    /// </summary>
    [Required]
    [MaxLength(50)]
    public required string Username { get; set; }

    /// <summary>
    /// Email address (unique)
    /// </summary>
    [MaxLength(255)]
    public string? Email { get; set; }

    /// <summary>
    /// BCrypt hashed password
    /// </summary>
    [Required]
    [MaxLength(255)]
    public required string PasswordHash { get; set; }

    /// <summary>
    /// When the current password was set, which is what the three-month renewal counts from.
    /// </summary>
    /// <remarks>
    /// Null only on a row written by something that predates the column; those are aged from
    /// <see cref="CreatedAt"/>. Every account that existed when the policy came in was stamped with
    /// that moment by the migration, so nobody's first renewal fell due on day one.
    /// </remarks>
    public DateTime? PasswordChangedAt { get; set; }

    /// <summary>
    /// Whether the owner has to choose a new password before doing anything else.
    /// </summary>
    /// <remarks>
    /// Set when somebody other than the owner chose the password, and by an administrator who
    /// suspects it is known to someone it should not be. Cleared only by the owner changing it.
    /// </remarks>
    public bool MustChangePassword { get; set; }

    /// <summary>
    /// Whether the password in use is known to meet every rule, the character mix included.
    /// </summary>
    /// <remarks>
    /// False means not known, which is where every password set before the column existed starts:
    /// only a hash of it is kept. It becomes true when a password that meets the rules is set or
    /// signed in with.
    /// </remarks>
    public bool PasswordMeetsPolicy { get; set; }

    /// <summary>
    /// User role (Admin, User, ApiUser)
    /// </summary>
    [Required]
    [MaxLength(50)]
    public required string Role { get; set; }

    /// <summary>
    /// JSON array of roles the account holds on top of <see cref="Role"/> (e.g. ["Cashier"]).
    /// </summary>
    /// <remarks>
    /// <see cref="Role"/> stays the main role. It decides everything an account is scoped by: what the
    /// till signs in as, which customers it sells to, which warehouse's takings it reads. An extra role
    /// only widens access. It goes on the token as another role claim, so role-gated endpoints and Web
    /// pages admit it, and its default permissions are added to the account's.
    ///
    /// Only the pairs <see cref="ApplicationRoles.AllowedAdditionalRoles"/> lists can be held.
    /// </remarks>
    public string? AdditionalRoles { get; set; }

    /// <summary>
    /// Deserialize the extra roles from JSON.
    /// </summary>
    public List<string> GetAdditionalRoles() => ParseAdditionalRoles(AdditionalRoles);

    /// <summary>
    /// Reads an <see cref="AdditionalRoles"/> value, for queries that project the column without
    /// loading the whole user.
    /// </summary>
    public static List<string> ParseAdditionalRoles(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new();
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new(); }
        catch { return new(); }
    }

    /// <summary>
    /// Serialize the extra roles to JSON. An empty list is stored as null.
    /// </summary>
    public void SetAdditionalRoles(IReadOnlyCollection<string>? roles)
    {
        AdditionalRoles = roles == null || roles.Count == 0 ? null : JsonSerializer.Serialize(roles);
    }

    /// <summary>
    /// The main role followed by any extra roles, with no duplicates.
    /// </summary>
    public List<string> GetAllRoles()
        => new[] { Role }
            .Concat(GetAdditionalRoles())
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// First name
    /// </summary>
    [MaxLength(100)]
    public string? FirstName { get; set; }

    /// <summary>
    /// Last name
    /// </summary>
    [MaxLength(100)]
    public string? LastName { get; set; }

    /// <summary>
    /// Whether the user account is active
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Whether the user's email has been verified
    /// </summary>
    public bool EmailVerified { get; set; } = false;

    /// <summary>
    /// Number of failed login attempts
    /// </summary>
    public int FailedLoginAttempts { get; set; } = 0;

    /// <summary>
    /// Account lockout end time (null if not locked)
    /// </summary>
    public DateTime? LockoutEnd { get; set; }

    /// <summary>
    /// Date and time the user was created
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date and time the user was last updated
    /// </summary>
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// Date and time of last login
    /// </summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// Whether two-factor authentication is enabled
    /// </summary>
    public bool TwoFactorEnabled { get; set; } = false;

    /// <summary>
    /// TOTP secret key for 2FA (encrypted)
    /// </summary>
    [MaxLength(256)]
    public string? TwoFactorSecret { get; set; }

    /// <summary>
    /// Backup codes for 2FA recovery (JSON array, encrypted)
    /// </summary>
    public string? TwoFactorBackupCodes { get; set; }

    /// <summary>
    /// Last accepted TOTP time step to prevent code reuse within the verification window.
    /// </summary>
    public long? TwoFactorLastUsedTimeStep { get; set; }

    /// <summary>
    /// Phone number for SMS 2FA (future use)
    /// </summary>
    [MaxLength(20)]
    public string? PhoneNumber { get; set; }

    /// <summary>
    /// Whether phone number has been verified
    /// </summary>
    public bool PhoneNumberVerified { get; set; } = false;

    /// <summary>
    /// JSON array of assigned warehouse codes (e.g. ["WH01","WH02"])
    /// </summary>
    public string? AssignedWarehouseCodes { get; set; }

    /// <summary>
    /// Backward-compatible helper — returns first assigned warehouse code.
    /// </summary>
    [NotMapped]
    public string? AssignedWarehouseCode
    {
        get => GetWarehouseCodes().FirstOrDefault();
        set
        {
            if (string.IsNullOrEmpty(value))
                AssignedWarehouseCodes = null;
            else
                AssignedWarehouseCodes = JsonSerializer.Serialize(new[] { value });
        }
    }

    /// <summary>
    /// Deserialize warehouse codes from JSON.
    /// </summary>
    public List<string> GetWarehouseCodes()
    {
        if (string.IsNullOrEmpty(AssignedWarehouseCodes)) return new();
        try { return JsonSerializer.Deserialize<List<string>>(AssignedWarehouseCodes) ?? new(); }
        catch { return new(); }
    }

    /// <summary>
    /// Serialize warehouse codes to JSON.
    /// </summary>
    public void SetWarehouseCodes(List<string>? codes)
    {
        AssignedWarehouseCodes = codes == null || codes.Count == 0 ? null : JsonSerializer.Serialize(codes);
    }

    /// <summary>
    /// JSON array of assigned customer codes (e.g. ["C001","C002"]) for merchandisers
    /// </summary>
    public string? AssignedCustomerCodes { get; set; }

    /// <summary>
    /// Deserialize customer codes from JSON.
    /// </summary>
    public List<string> GetCustomerCodes()
    {
        if (string.IsNullOrEmpty(AssignedCustomerCodes)) return new();
        try { return JsonSerializer.Deserialize<List<string>>(AssignedCustomerCodes) ?? new(); }
        catch { return new(); }
    }

    /// <summary>
    /// Serialize customer codes to JSON.
    /// </summary>
    public void SetCustomerCodes(List<string>? codes)
    {
        AssignedCustomerCodes = codes == null || codes.Count == 0 ? null : JsonSerializer.Serialize(codes);
    }

    /// <summary>
    /// JSON serialized list of granular permissions
    /// </summary>
    public string? Permissions { get; set; }

    /// <summary>
    /// Assigned section for Driver role (e.g. Cheeseman, Factory, Graniteside, Machipisa, Bulawayo)
    /// </summary>
    [MaxLength(50)]
    public string? AssignedSection { get; set; }

    /// <summary>
    /// Assigned business partner code used by ADR and Sales users for van sales processing.
    /// </summary>
    [MaxLength(100)]
    public string? AssignedBusinessPartnerCode { get; set; }

    /// <summary>
    /// Assigned cost centre code used by ADR and Sales users for van sales processing.
    /// </summary>
    [MaxLength(50)]
    public string? AssignedCostCentreCode { get; set; }

    /// <summary>
    /// The business partner whose sales a ShopStock account may read, and the only one.
    /// </summary>
    /// <remarks>
    /// Its own column rather than <see cref="AssignedBusinessPartnerCode"/>, which is what an account
    /// sells under: <see cref="Common.Sales.SellingAccountResolver"/> reads that one for any role, so a
    /// stock user given it alongside their warehouse would have become able to ring up sales on a till.
    /// This one grants a read and nothing else, and only
    /// <see cref="Common.Sales.DesktopSalesReadScopeResolver.ResolveForPartnerReads"/> looks at it.
    /// Null for every role but <see cref="ApplicationRoles.ShopStock"/>.
    /// </remarks>
    [MaxLength(100)]
    public string? SalesBusinessPartnerCode { get; set; }

    /// <summary>
    /// The shop this account works the till at, which is where its business partner, warehouse and
    /// cost centre come from.
    /// </summary>
    /// <remarks>
    /// Null for everyone who is not a till operator. When it is set it takes precedence over
    /// <see cref="AssignedBusinessPartnerCode"/>, <see cref="AssignedCostCentreCode"/> and
    /// <see cref="AssignedWarehouseCodes"/> — see <see cref="Common.Sales.SellingAccountResolver"/>,
    /// which is the one place all three are read for a sale.
    ///
    /// One shop, not several: those three values have to resolve to exactly one answer each before a
    /// sale can be rung up, so an account spanning shops would have to be asked which one it meant on
    /// every transaction. Relief staff covering a second shop get a second account.
    /// </remarks>
    public int? ShopId { get; set; }

    public Entities.ShopEntity? Shop { get; set; }

    /// <summary>
    /// The selling route this van runs, which is where its territory and truck registration come from.
    /// </summary>
    /// <remarks>
    /// Null for everyone who is not on a van, which is almost everyone. Distinct from
    /// <see cref="AssignedSection"/>: that names the depot the account belongs to, and a single depot
    /// sends vans out on many routes.
    /// </remarks>
    public int? RouteId { get; set; }

    public Entities.RouteEntity? Route { get; set; }

    /// <summary>
    /// The warehouse a van draws its stock from — the source of its inventory transfer requests.
    /// </summary>
    /// <remarks>
    /// Not the same thing as <see cref="AssignedWarehouseCodes"/>, which is the van itself (VAN010) and
    /// so the *destination* of those requests. A van is loaded from one depot and one only: the Bulawayo
    /// vans from KEFBYC, the Harare ones from KEFGRC. The handset cannot be trusted to pick it — it used
    /// to send a warehouse *name* typed into a hardcoded list — so it is assigned here, once, per van.
    /// </remarks>
    [MaxLength(50)]
    public string? SupplyingWarehouseCode { get; set; }

    /// <summary>
    /// The ZIMRA fiscal device this user's handset is registered as, for offline trading.
    ///
    /// Null for everyone who does not stamp their own receipts, which is almost everyone — the desktop
    /// and SAP paths fiscalise through the platform's own devices and never need this.
    ///
    /// It must be unique per handset and never shared. A device's receipt chain has exactly one writer;
    /// two handsets on one device id would each sign a different receipt as number N, and ZIMRA refuses
    /// the whole fiscal day when the file is uploaded.
    /// </summary>
    public int? FiscalDeviceId { get; set; }

    /// <summary>
    /// Navigation property for refresh tokens
    /// </summary>
    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();

    /// <summary>
    /// Navigation property for password reset tokens
    /// </summary>
    public ICollection<PasswordResetToken> PasswordResetTokens { get; set; } = new List<PasswordResetToken>();

    /// <summary>
    /// Navigation property for registered passkeys
    /// </summary>
    public ICollection<PasskeyCredential> Passkeys { get; set; } = new List<PasskeyCredential>();
}

/// <summary>
/// Password reset token entity
/// </summary>
public class PasswordResetToken
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// The reset token value (hashed)
    /// </summary>
    [Required]
    [MaxLength(256)]
    public required string TokenHash { get; set; }

    /// <summary>
    /// User ID this token belongs to
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Navigation property to User
    /// </summary>
    public User? User { get; set; }

    /// <summary>
    /// When the token was created
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the token expires
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// Whether the token has been used
    /// </summary>
    public bool IsUsed { get; set; } = false;

    /// <summary>
    /// When the token was used (if applicable)
    /// </summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>
    /// IP address that requested this token
    /// </summary>
    [MaxLength(45)]
    public string? RequestedByIp { get; set; }

    /// <summary>
    /// Check if the token is valid
    /// </summary>
    public bool IsValid => !IsUsed && DateTime.UtcNow < ExpiresAt;
}

/// <summary>
/// Refresh token entity for token management
/// </summary>
public class RefreshToken
{
    /// <summary>
    /// Unique identifier
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Hash of the refresh token value
    /// </summary>
    [Required]
    [MaxLength(128)]
    public required string TokenHash { get; set; }

    /// <summary>
    /// User ID this token belongs to
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Navigation property to User
    /// </summary>
    public User? User { get; set; }

    /// <summary>
    /// When the token was created
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the token expires
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// Whether the token has been revoked
    /// </summary>
    public bool IsRevoked { get; set; } = false;

    /// <summary>
    /// When the token was revoked (if applicable)
    /// </summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>
    /// IP address that created this token
    /// </summary>
    [MaxLength(45)]
    public string? CreatedByIp { get; set; }

    /// <summary>
    /// IP address that revoked this token (if applicable)
    /// </summary>
    [MaxLength(45)]
    public string? RevokedByIp { get; set; }

    /// <summary>
    /// Reason the token was revoked
    /// </summary>
    [MaxLength(200)]
    public string? ReasonRevoked { get; set; }

    /// <summary>
    /// Hash of the token that replaced this one (if rotated)
    /// </summary>
    [MaxLength(128)]
    public string? ReplacedByTokenHash { get; set; }

    /// <summary>
    /// Check if the token is expired
    /// </summary>
    public bool IsExpired => DateTime.UtcNow >= ExpiresAt;

    /// <summary>
    /// Check if the token is active (not revoked and not expired)
    /// </summary>
    public bool IsActive => !IsRevoked && !IsExpired;
}
