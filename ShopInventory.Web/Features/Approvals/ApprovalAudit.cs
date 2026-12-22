namespace ShopInventory.Web.Features.Approvals;

/// <summary>The one line the audit log keeps of a decision, which is also what "Decided today" shows.</summary>
internal static class ApprovalAudit
{
    /// <summary>The audit log's own limit on details.</summary>
    private const int MaxLength = 1000;

    public static string Details(string verb, ApprovalItem item, string? reason)
    {
        var text = string.Join(", ", new[] { $"{verb}: {item.Name}", item.Figure }.Where(part => part.Length > 0));
        text = string.IsNullOrWhiteSpace(reason) ? $"{text}." : $"{text}. Reason: {reason.Trim()}";
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }
}
