using System.Security.Claims;

namespace ShopInventory.Common.Security;

/// <summary>
/// The name a SAP remark or an audit row gives the person behind a request, read from their account.
/// </summary>
/// <remarks>
/// Never <c>User.Identity.Name</c>. ShopInventory.Web sends its integration key and the signed-in
/// user's token on the same request, and the key's identity comes first, so that name is the key's
/// ("MainIntegration") for every Web user. It matters most where SAP is told: SAP records an approval
/// decided here against ShopInventory's own SAP user, so the remark is the only place SAP keeps the
/// person's name. Approval requests 97300, 97400, 98500 and 99580 (November 2026) were all recorded
/// as "Approved in ShopInventory by MainIntegration", and SAP could not say who approved them.
/// </remarks>
public static class CallerAuditName
{
    /// <summary>The key calling on its own, with no user behind it.</summary>
    public const string ServiceCaller = "an integration key";

    /// <summary>When the request names a user this application cannot resolve to an active account.</summary>
    public const string Unknown = "an unidentified caller";

    /// <summary>
    /// The account's username; <see cref="ServiceCaller"/> when the request names no user;
    /// <see cref="Unknown"/> when it names one whose account is gone or disabled.
    /// </summary>
    public static async Task<string> ResolveAsync(
        ICallerAccountReader callerAccounts,
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        var caller = await callerAccounts.ReadAsync(principal, cancellationToken);

        if (caller.IsError)
        {
            return Unknown;
        }

        if (caller.Value.IsServiceCaller)
        {
            return ServiceCaller;
        }

        return string.IsNullOrWhiteSpace(caller.Value.Username)
            ? Unknown
            : caller.Value.Username.Trim();
    }
}
