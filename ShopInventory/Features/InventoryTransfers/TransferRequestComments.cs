namespace ShopInventory.Features.InventoryTransfers;

/// <summary>
/// The Comments of an SAP transfer request, which hold who asked for the stock as well as what they
/// wrote: <c>Requester: Tendai | Email: tendai@… | Weekend cover</c>.
/// </summary>
/// <remarks>
/// SAP has no requester fields on a transfer request, so the comments are the only place it is kept, and
/// the approval process reads it back from there to know who may not approve the request. A person edits
/// only their own words; the requester details are carried over untouched, and may not be typed in.
/// </remarks>
public static class TransferRequestComments
{
    /// <summary>OWTQ.Comments is a single 254-character column in SAP Business One.</summary>
    public const int MaxLength = InventoryTransferRemarks.MaxLength;

    private const string Separator = " | ";
    private const string RequesterLabel = "Requester:";
    private const string EmailLabel = "Email:";

    /// <summary>The comments a new request is created with, or null when there is nothing to write.</summary>
    public static string? Build(string? requesterName, string? requesterEmail, string? text)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(requesterName)) parts.Add($"{RequesterLabel} {requesterName}");
        if (!string.IsNullOrWhiteSpace(requesterEmail)) parts.Add($"{EmailLabel} {requesterEmail}");
        if (!string.IsNullOrWhiteSpace(text)) parts.Add(text);
        return parts.Count == 0 ? null : string.Join(Separator, parts);
    }

    /// <summary>What a person wrote, without the requester details. Empty when they wrote nothing.</summary>
    public static string TextOf(string? stored) => Split(stored).Text;

    /// <summary>
    /// <paramref name="stored"/> with its text replaced and its requester details kept. Empty when
    /// neither is left, which clears the comments in SAP.
    /// </summary>
    public static string WithText(string? stored, string? text)
    {
        var parts = Split(stored).Details;
        if (!string.IsNullOrWhiteSpace(text)) parts.Add(text.Trim());
        return string.Join(Separator, parts);
    }

    /// <summary>Why <paramref name="text"/> cannot replace the text in <paramref name="stored"/>, or null when it can.</summary>
    public static string? WhyNotAllowed(string? stored, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // Read back as the requester's own details, which decide who may approve the request.
        if (text.Split('|', StringSplitOptions.TrimEntries).Any(IsDetail))
            return $"Comments cannot name a requester: leave out \"{RequesterLabel}\" and \"{EmailLabel}\".";

        var over = WithText(stored, text).Length - MaxLength;
        return over <= 0
            ? null
            : $"The comments are {over} character{(over == 1 ? "" : "s")} too long. SAP keeps {MaxLength}, " +
              "including the requester's name and email.";
    }

    private static (List<string> Details, string Text) Split(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return ([], string.Empty);

        var parts = stored.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var details = parts.Where(IsDetail).ToList();
        // Left exactly as written when there is nothing to take out of it.
        return details.Count == 0
            ? (details, stored.Trim())
            : (details, string.Join(Separator, parts.Where(part => !IsDetail(part))));
    }

    private static bool IsDetail(string part) =>
        part.StartsWith(RequesterLabel, StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith(EmailLabel, StringComparison.OrdinalIgnoreCase);
}
