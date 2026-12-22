namespace ShopInventory.Web.Features.Approvals;

/// <summary>What one source holds for the caller. <see cref="Truncated"/> says the source had more than was read.</summary>
public sealed record ApprovalQueue(IReadOnlyList<ApprovalItem> Items, bool Truncated = false)
{
    public static ApprovalQueue Empty { get; } = new([]);
}
