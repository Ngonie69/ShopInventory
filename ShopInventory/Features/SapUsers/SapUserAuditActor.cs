using Microsoft.AspNetCore.Http;
using ShopInventory.Common.Security;

namespace ShopInventory.Features.SapUsers;

/// <summary>
/// Who an audit row for a SAP user change should name.
/// </summary>
/// <remarks>
/// Read from the account rather than from <c>User.Identity.Name</c>. ShopInventory.Web sends its
/// integration key and the signed-in user's token on the same request, and the key's identity comes
/// first — so the name claim on the merged principal is the key's, and every one of these rows
/// would be signed "MainIntegration" instead of the person who pressed the button. That is the one
/// fact an audit of an unlock exists to record. The rule itself lives in <see cref="CallerAuditName"/>,
/// which the approval decisions use for their SAP remarks too.
/// </remarks>
internal static class SapUserAuditActor
{
    /// <summary>The key calling on its own, with no user behind it.</summary>
    public const string ServiceCaller = CallerAuditName.ServiceCaller;

    /// <summary>When the request names a user this application cannot resolve to an account.</summary>
    public const string Unknown = CallerAuditName.Unknown;

    public static Task<string> ResolveAsync(
        ICallerAccountReader callerAccounts,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
        => CallerAuditName.ResolveAsync(callerAccounts, httpContextAccessor.HttpContext?.User, cancellationToken);
}
