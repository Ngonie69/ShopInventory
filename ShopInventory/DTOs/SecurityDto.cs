using System.ComponentModel.DataAnnotations;

namespace ShopInventory.DTOs;

#region Two-Factor Authentication DTOs

/// <summary>
/// Response when enabling 2FA - contains setup information
/// </summary>
public class TwoFactorSetupResponse
{
    /// <summary>
    /// Base32 encoded secret key
    /// </summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>
    /// QR code data URI for scanning with authenticator app
    /// </summary>
    public string QrCodeUri { get; set; } = string.Empty;

    /// <summary>
    /// Manual entry key for authenticator apps
    /// </summary>
    public string ManualEntryKey { get; set; } = string.Empty;

    /// <summary>
    /// Backup codes for account recovery
    /// </summary>
    public List<string> BackupCodes { get; set; } = new();
}

/// <summary>
/// Request to verify and enable 2FA
/// </summary>
public class TwoFactorEnableRequest
{
    /// <summary>
    /// The 6-digit TOTP code from authenticator app
    /// </summary>
    [Required]
    [StringLength(6, MinimumLength = 6)]
    public string Code { get; set; } = string.Empty;
}

/// <summary>
/// Request to verify 2FA during login
/// </summary>
public class TwoFactorVerifyRequest
{
    /// <summary>
    /// The 6-digit TOTP code or backup code
    /// </summary>
    [Required]
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Whether this is a backup code
    /// </summary>
    public bool IsBackupCode { get; set; } = false;
}

/// <summary>
/// Request to complete the 2FA login challenge and receive a JWT.
/// </summary>
public class TwoFactorChallengeRequest
{
    /// <summary>
    /// The short-lived challenge token returned by POST /api/auth/login when 2FA is required.
    /// </summary>
    [Required]
    public string TwoFactorToken { get; set; } = string.Empty;

    /// <summary>
    /// The 6-digit TOTP code or backup code
    /// </summary>
    [Required]
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Whether this is a backup code
    /// </summary>
    public bool IsBackupCode { get; set; } = false;
}

/// <summary>
/// Response requiring 2FA verification
/// </summary>
public class TwoFactorRequiredResponse
{
    public bool RequiresTwoFactor { get; set; } = true;
    public string TwoFactorToken { get; set; } = string.Empty;
    public string Message { get; set; } = "Two-factor authentication required";
}

/// <summary>
/// Request to disable 2FA
/// </summary>
public class TwoFactorDisableRequest
{
    /// <summary>
    /// Current password for verification
    /// </summary>
    [Required]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// The 6-digit TOTP code for verification
    /// </summary>
    [Required]
    [StringLength(6, MinimumLength = 6)]
    public string Code { get; set; } = string.Empty;
}

/// <summary>
/// 2FA status response
/// </summary>
public class TwoFactorStatusResponse
{
    public bool IsEnabled { get; set; }
    public int BackupCodesRemaining { get; set; }
    public DateTime? EnabledAt { get; set; }
}

#endregion

#region Password Reset DTOs

/// <summary>
/// Request to initiate password reset
/// </summary>
public class PasswordResetRequest
{
    /// <summary>
    /// Email address associated with the account
    /// </summary>
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;
}

/// <summary>
/// Request to complete password reset
/// </summary>
public class PasswordResetCompleteRequest
{
    /// <summary>
    /// Reset token from email
    /// </summary>
    [Required]
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// New password
    /// </summary>
    [Required]
    [MinLength(8)]
    public string NewPassword { get; set; } = string.Empty;

    /// <summary>
    /// Confirm new password
    /// </summary>
    [Required]
    [Compare(nameof(NewPassword))]
    public string ConfirmPassword { get; set; } = string.Empty;
}

/// <summary>
/// Request to change password (when logged in)
/// </summary>
public class ChangePasswordRequest
{
    /// <summary>
    /// Ignored. The account is always the signed-in caller's; kept so existing clients that still
    /// send it are not refused.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Current password
    /// </summary>
    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    /// <summary>
    /// New password
    /// </summary>
    [Required]
    [MinLength(8)]
    public string NewPassword { get; set; } = string.Empty;

    /// <summary>
    /// Confirm new password
    /// </summary>
    [Required]
    [Compare(nameof(NewPassword))]
    public string ConfirmPassword { get; set; } = string.Empty;
}

/// <summary>
/// Request to update own login credentials (username/email)
/// </summary>
public class UpdateCredentialsRequest
{
    /// <summary>
    /// New username (optional, leave null to keep current)
    /// </summary>
    [StringLength(50, MinimumLength = 3)]
    public string? Username { get; set; }

    /// <summary>
    /// New email (optional, leave null to keep current)
    /// </summary>
    [EmailAddress]
    [MaxLength(255)]
    public string? Email { get; set; }

    /// <summary>
    /// Current password for verification
    /// </summary>
    [Required]
    public string CurrentPassword { get; set; } = string.Empty;
}

/// <summary>
/// Response after updating credentials
/// </summary>
public class UpdateCredentialsResponse
{
    public string Username { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>When the password in use was set.</summary>
    public DateTime? PasswordChangedAt { get; set; }

    /// <summary>When it has to be renewed, in UTC; null for an account whose password does not age.</summary>
    public DateTime? PasswordExpiresAt { get; set; }

    /// <summary>Whole days until then, rounded up; 0 once overdue.</summary>
    public int? PasswordExpiresInDays { get; set; }

    /// <summary>Whether a change is owed now.</summary>
    public bool PasswordChangeRequired { get; set; }

    /// <summary><c>Expired</c>, <c>Required</c> or <c>RulesChanged</c> when a change is owed.</summary>
    public string? PasswordChangeReason { get; set; }

    /// <summary>Whether the renewal date is close enough to remind the user.</summary>
    public bool PasswordExpiringSoon { get; set; }

    /// <summary>
    /// When the Web asks for a new password, in UTC, because this one is not known to meet the rules;
    /// null when it does, or the account is exempt.
    /// </summary>
    public DateTime? PasswordRulesChangeFrom { get; set; }
}

#endregion

#region Enhanced User Management DTOs

/// <summary>
/// Detailed user DTO with permissions and 2FA status
/// </summary>
public class UserDetailDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string Role { get; set; } = string.Empty;

    /// <summary>Roles held on top of <see cref="Role"/>, which stays the main role.</summary>
    public List<string> AdditionalRoles { get; set; } = new();

    public bool IsActive { get; set; }
    public bool EmailVerified { get; set; }
    public bool TwoFactorEnabled { get; set; }
    public bool IsLockedOut { get; set; }
    public DateTime? LockoutEnd { get; set; }
    public List<string> Permissions { get; set; } = new();
    public List<string> AssignedWarehouseCodes { get; set; } = new();
    /// <summary>Backward compat — first warehouse code</summary>
    public string? AssignedWarehouseCode => AssignedWarehouseCodes.FirstOrDefault();
    public List<string> AssignedCustomerCodes { get; set; } = new();
    public string? AssignedSection { get; set; }
    public string? AssignedBusinessPartnerCode { get; set; }
    public string? AssignedCostCentreCode { get; set; }

    /// <summary>
    /// The business partner whose sales a ShopStock account reads at /shop-sales. Read-only: nothing
    /// sells under it, unlike <see cref="AssignedBusinessPartnerCode"/>.
    /// </summary>
    public string? SalesBusinessPartnerCode { get; set; }

    /// <summary>The depot a van loads from — the source of its transfer requests.</summary>
    public string? SupplyingWarehouseCode { get; set; }

    /// <summary>The shop a till operator works at, or null for everyone else.</summary>
    public int? ShopId { get; set; }

    /// <summary>The shop's code, carried so a list can show it without a second lookup.</summary>
    public string? ShopCode { get; set; }

    /// <summary>The shop's name, as an administrator would recognise it.</summary>
    public string? ShopName { get; set; }

    /// <summary>The selling route a van runs — the source of its territory and truck registration.</summary>
    public int? RouteId { get; set; }

    /// <summary>The ZIMRA fiscal device this van's handset signs as, or null if it stamps nothing itself.</summary>
    public int? FiscalDeviceId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>When the password in use was set; the three-month renewal counts from here.</summary>
    public DateTime? PasswordChangedAt { get; set; }

    /// <summary>Whether the holder has to choose a new password at their next sign-in.</summary>
    public bool MustChangePassword { get; set; }
}

/// <summary>
/// Request to create a new user with permissions
/// </summary>
public class CreateUserDetailRequest
{
    [Required]
    [StringLength(50, MinimumLength = 3)]
    public string Username { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MinLength(8)]
    public string Password { get; set; } = string.Empty;

    [StringLength(100)]
    public string? FirstName { get; set; }

    [StringLength(100)]
    public string? LastName { get; set; }

    [Required]
    public string Role { get; set; } = "User";

    /// <summary>
    /// Roles to hold on top of <see cref="Role"/>. Only the pairs ApplicationRoles.AllowedAdditionalRoles
    /// lists are accepted, e.g. Cashier on a CartVendor.
    /// </summary>
    public List<string>? AdditionalRoles { get; set; }

    /// <summary>
    /// Custom permissions (if null, defaults to role permissions)
    /// </summary>
    public List<string>? Permissions { get; set; }

    /// <summary>
    /// Assigned warehouse codes (required for StockController/DepotController roles)
    /// </summary>
    public List<string>? AssignedWarehouseCodes { get; set; }

    /// <summary>
    /// Assigned section for Driver role (e.g. Cheeseman, Factory, Graniteside, Machipisa, Bulawayo)
    /// </summary>
    public string? AssignedSection { get; set; }

    /// <summary>
    /// Assigned customer/business partner codes for Merchandiser role
    /// </summary>
    public List<string>? AssignedCustomerCodes { get; set; }

    /// <summary>
    /// Assigned business partner code for ADR/Sales van sales processing.
    /// </summary>
    public string? AssignedBusinessPartnerCode { get; set; }

    /// <summary>
    /// Assigned cost centre code for ADR/Sales van sales processing.
    /// </summary>
    public string? AssignedCostCentreCode { get; set; }

    /// <summary>
    /// The business partner whose sales a ShopStock account reads at /shop-sales. Read-only: nothing
    /// sells under it, unlike <see cref="AssignedBusinessPartnerCode"/>.
    /// </summary>
    public string? SalesBusinessPartnerCode { get; set; }

    /// <summary>
    /// The warehouse an ADR/Sales van is loaded from, and so the source of its transfer requests.
    /// </summary>
    public string? SupplyingWarehouseCode { get; set; }

    /// <summary>
    /// The shop a till operator works at, and where its business partner, warehouse and cost centre
    /// come from.
    /// </summary>
    /// <remarks>
    /// An alternative to the three assignment fields above rather than an addition to them:
    /// SellingAccountResolver prefers the shop outright, so an account carrying both would sell on the
    /// shop's values and silently ignore the others. Required for TillOperator, refused for the rest.
    /// </remarks>
    public int? ShopId { get; set; }

    /// <summary>
    /// The selling route this van runs, or null to clear it. Optional, unlike the assignments above:
    /// a van with no route still sells, it just has no territory or truck for its compliance sheet.
    /// </summary>
    public int? RouteId { get; set; }

    /// <summary>
    /// The ZIMRA fiscal device this van's handset is registered as, or null if it never stamps its own
    /// receipts. Optional, and rejected if another account already carries it — a device's receipt
    /// chain has exactly one writer.
    /// </summary>
    public int? FiscalDeviceId { get; set; }

    /// <summary>
    /// Whether to send welcome email
    /// </summary>
    public bool SendWelcomeEmail { get; set; } = true;
}

/// <summary>
/// Request to update a user
/// </summary>
public class UpdateUserDetailRequest
{
    [StringLength(50, MinimumLength = 3)]
    public string? Username { get; set; }

    [EmailAddress]
    public string? Email { get; set; }

    [StringLength(100)]
    public string? FirstName { get; set; }

    [StringLength(100)]
    public string? LastName { get; set; }

    public string? Role { get; set; }

    /// <summary>
    /// Roles to hold on top of <see cref="Role"/>: null keeps the current ones, empty clears them.
    /// Extras the main role no longer allows are dropped when the main role changes.
    /// </summary>
    public List<string>? AdditionalRoles { get; set; }

    public bool? IsActive { get; set; }

    /// <summary>
    /// Custom permissions (null to keep existing, empty list to use role defaults)
    /// </summary>
    public List<string>? Permissions { get; set; }

    /// <summary>
    /// Assigned warehouse codes (for StockController/DepotController roles)
    /// </summary>
    public List<string>? AssignedWarehouseCodes { get; set; }

    /// <summary>
    /// Assigned section for Driver role (e.g. Cheeseman, Factory, Graniteside, Machipisa, Bulawayo)
    /// </summary>
    public string? AssignedSection { get; set; }

    /// <summary>
    /// Assigned customer/business partner codes for Merchandiser role
    /// </summary>
    public List<string>? AssignedCustomerCodes { get; set; }

    /// <summary>
    /// Assigned business partner code for ADR/Sales van sales processing.
    /// </summary>
    public string? AssignedBusinessPartnerCode { get; set; }

    /// <summary>
    /// Assigned cost centre code for ADR/Sales van sales processing.
    /// </summary>
    public string? AssignedCostCentreCode { get; set; }

    /// <summary>
    /// The business partner whose sales a ShopStock account reads at /shop-sales. Read-only: nothing
    /// sells under it, unlike <see cref="AssignedBusinessPartnerCode"/>.
    /// </summary>
    public string? SalesBusinessPartnerCode { get; set; }

    /// <summary>
    /// The warehouse an ADR/Sales van is loaded from, and so the source of its transfer requests.
    /// </summary>
    public string? SupplyingWarehouseCode { get; set; }

    /// <summary>
    /// The shop a till operator works at, and where its business partner, warehouse and cost centre
    /// come from.
    /// </summary>
    /// <remarks>
    /// An alternative to the three assignment fields above rather than an addition to them:
    /// SellingAccountResolver prefers the shop outright, so an account carrying both would sell on the
    /// shop's values and silently ignore the others. Required for TillOperator, refused for the rest.
    /// </remarks>
    public int? ShopId { get; set; }

    /// <summary>
    /// The selling route this van runs, or null to clear it. Optional, unlike the assignments above:
    /// a van with no route still sells, it just has no territory or truck for its compliance sheet.
    /// </summary>
    public int? RouteId { get; set; }

    /// <summary>
    /// The ZIMRA fiscal device this van's handset is registered as, or null to clear it. Rejected if
    /// another account already carries it — a device's receipt chain has exactly one writer.
    /// </summary>
    public int? FiscalDeviceId { get; set; }
}

/// <summary>
/// Request to update user permissions
/// </summary>
public class UpdatePermissionsRequest
{
    /// <summary>
    /// List of permission codes to grant
    /// </summary>
    [Required]
    public List<string> Permissions { get; set; } = new();

    /// <summary>
    /// Whether to merge with existing or replace
    /// </summary>
    public bool ReplaceAll { get; set; } = true;
}

/// <summary>
/// User permissions response
/// </summary>
public class UserPermissionsResponse
{
    public Guid UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = new();
    public List<string> EffectivePermissions { get; set; } = new();
    public bool UsesRoleDefaults { get; set; }
}

/// <summary>
/// All available permissions grouped by category
/// </summary>
public class AvailablePermissionsResponse
{
    public Dictionary<string, List<PermissionDto>> PermissionsByCategory { get; set; } = new();
}

/// <summary>
/// Permission DTO
/// </summary>
public class PermissionDto
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

#endregion

#region User Activity DTOs

/// <summary>
/// User activity summary
/// </summary>
public class UserActivitySummary
{
    public Guid UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public int TotalActions { get; set; }
    public int ActionsToday { get; set; }
    public int ActionsThisWeek { get; set; }
    public DateTime? LastActivityAt { get; set; }
    public string? LastAction { get; set; }
    public List<UserActivityItem> RecentActivities { get; set; } = new();
}

/// <summary>
/// Individual activity item
/// </summary>
public class UserActivityItem
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? UserRole { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? Details { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? PageUrl { get; set; }
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public string? AppVersion { get; set; }
    public string? DeviceModel { get; set; }
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// User activity dashboard data
/// </summary>
public class UserActivityDashboard
{
    public int TotalUsersActive { get; set; }
    public int TotalActionsToday { get; set; }
    public List<UserActivitySummary> MostActiveUsers { get; set; } = new();
    public List<ActionTypeCount> ActionBreakdown { get; set; } = new();
    public List<HourlyActivityCount> HourlyActivity { get; set; } = new();
}

/// <summary>
/// Action type count
/// </summary>
public class ActionTypeCount
{
    public string Action { get; set; } = string.Empty;
    public int Count { get; set; }
}

/// <summary>
/// Hourly activity count
/// </summary>
public class HourlyActivityCount
{
    public int Hour { get; set; }
    public int Count { get; set; }
}

#endregion
