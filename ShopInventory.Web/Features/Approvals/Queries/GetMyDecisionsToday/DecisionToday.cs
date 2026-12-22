namespace ShopInventory.Web.Features.Approvals.Queries.GetMyDecisionsToday;

public sealed record DecisionToday(string Kind, string Reference, string Text, DateTime At);
