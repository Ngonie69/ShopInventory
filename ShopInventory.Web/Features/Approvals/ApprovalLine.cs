namespace ShopInventory.Web.Features.Approvals;

public sealed record ApprovalLine(string Item, string Quantity, string? Last = null);
