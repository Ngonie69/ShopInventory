using System.Globalization;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals;

/// <summary>How the sources word figures, dates and approval paths, so every kind of request reads alike.</summary>
internal static class ApprovalText
{
    private const string Pending = "Pending";

    public static string Money(decimal amount, string? currency) =>
        string.IsNullOrWhiteSpace(currency)
            ? amount.ToString("N2", CultureInfo.InvariantCulture)
            : $"{amount.ToString("N2", CultureInfo.InvariantCulture)} {currency.Trim()}";

    public static string Quantity(decimal quantity) => quantity.ToString("#,##0.###", CultureInfo.InvariantCulture);

    public static string Units(decimal quantity) => $"{Quantity(quantity)} {(quantity == 1 ? "unit" : "units")}";

    public static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    public static string Route(string? from, string? to) => $"{Or(from, "?")} to {Or(to, "?")}";

    public static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static DateTime Cat(DateTime utc) => IAuditService.ToCAT(utc);

    public static string Day(DateTime date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string Item(string? code, string? description) =>
        (Clean(code), Clean(description)) switch
        {
            (null, null) => "Unnamed item",
            (string only, null) => only,
            (null, string name) => name,
            (string both, string name) => $"{name} ({both})"
        };

    /// <summary>The app's own approval process, stage by stage, after whoever raised the request.</summary>
    public static List<ApprovalStep> Path(string? raisedBy, IEnumerable<ApprovalStageProgressModel> stages)
    {
        var path = new List<ApprovalStep> { new(Or(raisedBy, "Not recorded"), "raised it") };
        foreach (var stage in stages)
        {
            var waiting = string.Equals(stage.Status, Pending, StringComparison.OrdinalIgnoreCase);
            var names = stage.Decisions.Select(decision => decision.AuthorizerName).Where(name => name.Length > 0).Distinct().ToList();
            path.Add(new ApprovalStep(
                Or(stage.StageName, "Approval"),
                waiting
                    ? $"{stage.ApprovalCount} of {Count(stage.ApprovalsRequired, "approval", "approvals")}"
                    : names.Count > 0 ? $"{stage.Status.ToLowerInvariant()} by {string.Join(", ", names)}" : stage.Status.ToLowerInvariant(),
                waiting));
        }

        return path;
    }
}
