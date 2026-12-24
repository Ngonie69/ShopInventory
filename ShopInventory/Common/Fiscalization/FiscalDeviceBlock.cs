using System.Text.RegularExpressions;

namespace ShopInventory.Common.Fiscalization;

/// <summary>
/// Recognises the platform refusing a receipt because none of its devices may take one just now, whatever the
/// receipt is.
/// </summary>
/// <remarks>
/// <para>
/// A device whose last receipt got no answer from ZIMRA takes nothing more until that is settled, usually 10 to
/// 12 minutes later. On 2026-12-23 both devices were blocked twice, and 41 sales used up their attempts on it
/// and waited for a person.
/// </para>
/// <para>
/// Read out of the detail because the error code does not say: when every device refuses, the platform answers
/// 400 <c>DownstreamRequestFailed</c>, with one "Device N: CODE: ..." per device joined by " | ". Every device
/// has to have refused for one of these reasons. A device that failed in any other way may have been offered the
/// receipt, or may be saying something about the sale itself.
/// </para>
/// </remarks>
internal static partial class FiscalDeviceBlock
{
    private const string AllDevicesFailedPrefix = "All configured devices failed to fiscalise: ";

    /// <summary>
    /// The refusals that are about the device alone and are made before anything is numbered or sent. The
    /// platform's <c>SIGNED_RECEIPT_MISMATCH_BLOCKED</c> is left out: that one is about the receipt.
    /// </summary>
    private static readonly string[] BlockedCodes =
    [
        "UNCONFIRMED_SUBMISSION_BLOCKED:",
        "FDMS_SEQUENCE_AHEAD_BLOCKED:",
        "AWAITING_FDMS_ONLINE_BLOCKED:",
        "FDMS_UNREACHABLE_NOT_SIGNED:"
    ];

    /// <summary>Whether every device refused because it was blocked, so nothing was sent to ZIMRA.</summary>
    public static bool IsBlocked(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        var refusals = detail.StartsWith(AllDevicesFailedPrefix, StringComparison.Ordinal)
            ? detail[AllDevicesFailedPrefix.Length..]
            : detail;

        return refusals
            .Split(" | ")
            .All(refusal => DeviceRefusal().Match(refusal) is { Success: true } match
                && BlockedCodes.Any(code =>
                    match.Groups["reason"].Value.StartsWith(code, StringComparison.Ordinal)));
    }

    [GeneratedRegex(@"^Device \d+: (?<reason>.+)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex DeviceRefusal();
}
