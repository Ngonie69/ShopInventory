using System.Globalization;
using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>
/// Vending and shop cash-ups waiting for an administrator who did not key them. Turning one down sends it back
/// with a query, which is what the reconciliation page calls it.
/// </summary>
public sealed class CashUpApprovalSource(IVendingService vending) : IApprovalSource
{
    /// <summary>The API answers at most 92 days.</summary>
    private const int DaysBack = 90;

    public ApprovalSourceKind Kind => ApprovalSourceKind.CashUps;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var today = ApprovalText.Cat(DateTime.UtcNow).Date;
        var items = new List<ApprovalItem>();
        foreach (var source in new[] { VendingCashUpSource.FilterVending, VendingCashUpSource.FilterShop })
        {
            var (read, error) = await vending.GetReconciliationAsync(today.AddDays(-DaysBack), today, null, cancellationToken, source);
            if (read is null)
            {
                return Errors.Approval.LoadFailed(error ?? "The cash-ups could not be read.");
            }

            items.AddRange(read.Rows
                .Where(row => row.CashUpId is not null && row.Status == VendingCashUpStatus.Submitted)
                .Select(ToItem));
        }

        return new ApprovalQueue(items.DistinctBy(item => item.Id).ToList());
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var key = CashUpKey.Parse(item.Key);
        var (sheet, error) = await vending.GetCashUpSheetAsync(key.CashierUserId, key.Warehouse, key.Day, cancellationToken);
        return sheet is null ? Errors.Approval.LoadFailed(error ?? "This cash-up could not be read.") : ToDetail(sheet);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        if (!int.TryParse(decision.Token, out var revision))
        {
            return Errors.Approval.NoLongerWaiting($"{item.Name}'s cash-up");
        }

        var (sheet, error) = await vending.DecideCashUpAsync(
            CashUpKey.Parse(item.Key).CashUpId, revision, decision.Approve, decision.Approve ? null : decision.Reason, cancellationToken);
        return sheet is null
            ? Errors.Approval.DecisionFailed(error ?? "The cash-up could not be decided.")
            : new ApprovalOutcome(decision.Approve
                ? $"{item.Name}'s cash-up {item.Reference} approved."
                : $"{item.Name}'s cash-up {item.Reference} sent back with your reason.");
    }

    internal static ApprovalItem ToItem(VendingReconciliationRowModel row) => new()
    {
        Source = ApprovalSourceKind.CashUps,
        Category = ApprovalCategory.CashUps,
        Key = new CashUpKey(row.CashUpId!.Value, row.CashierUserId, row.WarehouseCode, row.BusinessDate).ToString(),
        Kind = row.Source == VendingCashUpSource.Shop ? "Shop cash-up" : "Vending cash-up",
        Reference = $"for {ApprovalText.Day(row.BusinessDate)}",
        Name = ApprovalText.Clean(row.CashierName) ?? row.CashierUsername,
        Figure = Variances(row.Currencies.Select(currency => (currency.Currency, currency.Variance))),
        Reason = ApprovalText.Clean(row.VarianceReason),
        RaisedBy = ApprovalText.Clean(row.CapturedByName),
        RaisedOn = row.CapturedAt is DateTime captured ? ApprovalText.Cat(captured) : row.BusinessDate,
        RaisedTimeKnown = row.CapturedAt is not null,
        CheckFirst = row.SalesChangedSinceCount || row.NeedsReason
    };

    internal static ApprovalDetail ToDetail(VendingCashUpSheetModel sheet)
    {
        var waiting = sheet is { CashUpId: not null, Status: VendingCashUpStatus.Submitted };
        var warnings = new List<ApprovalWarning>();
        if (waiting && sheet.SalesChangedSinceCount)
        {
            warnings.Add(new ApprovalWarning("Sales changed since the count", "It has to be counted and saved again before it can be approved."));
        }

        if (waiting && sheet.NeedsReason)
        {
            warnings.Add(new ApprovalWarning("The count is off and has no reason", "Turn it down and ask the cashier for one."));
        }

        var blocked = !waiting ? "This cash-up is no longer waiting for approval."
            : sheet.SavedByCaller ? "You keyed or edited this count, so another administrator has to approve it."
            : null;

        return new ApprovalDetail
        {
            Reason = string.Join(". ", new[] { ApprovalText.Clean(sheet.VarianceReason), ApprovalText.Clean(sheet.Note) }.OfType<string>()),
            Warnings = warnings,
            Facts =
            [
                new("Depot", ApprovalText.Clean(sheet.DepotName) ?? sheet.WarehouseCode),
                new("Trading day", ApprovalText.Day(sheet.BusinessDate)),
                new("Variance", Variances(sheet.Currencies.Select(currency => (currency.Currency, currency.Variance)))),
                new("Sales changed since the count", sheet.SalesChangedSinceCount ? "Yes" : "No")
            ],
            Lines = sheet.Currencies
                .Select(currency => new ApprovalLine(
                    $"Cash, {currency.Currency}",
                    ApprovalText.Money(currency.ExpectedCash, null),
                    currency.CountedCash is decimal counted ? ApprovalText.Money(counted, null) : "Not counted"))
                .Concat(sheet.Tenders.Select(tender => new ApprovalLine(
                    $"{tender.Tender}, {tender.Currency}",
                    ApprovalText.Money(tender.Expected, null),
                    tender.Declared is decimal declared ? ApprovalText.Money(declared, null) : "Not counted")))
                .ToList(),
            FirstColumns = ("Tender", "Expected"),
            LastColumn = "Counted",
            Path =
            [
                new(ApprovalText.Or(sheet.CapturedByName, "Not recorded"), "counted it"),
                new("Administrator", waiting ? "needs one approval" : sheet.Status.ToLowerInvariant(), waiting)
            ],
            CanApprove = waiting && blocked is null && warnings.Count == 0,
            CanTurnDown = waiting,
            BlockedNote = blocked,
            ApproveNote = "Turning it down sends the count back to the cashier with your reason.",
            Token = sheet.Revision.ToString()
        };
    }

    /// <summary>"6.00 USD short", "Balanced", or both currencies when both are out.</summary>
    internal static string Variances(IEnumerable<(string Currency, decimal? Variance)> currencies)
    {
        var known = currencies.Where(currency => currency.Variance is not null).ToList();
        if (known.Count == 0)
        {
            return "Not counted";
        }

        var off = known.Where(currency => currency.Variance != 0).ToList();
        return off.Count == 0
            ? "Balanced"
            : string.Join(", ", off.Select(currency =>
                $"{ApprovalText.Money(Math.Abs(currency.Variance!.Value), currency.Currency)} {(currency.Variance < 0 ? "short" : "over")}"));
    }

    /// <summary>What names a cash-up to the API: its id to decide it, and the cashier's day to read it.</summary>
    internal sealed record CashUpKey(int CashUpId, Guid CashierUserId, string Warehouse, DateTime Day)
    {
        public override string ToString() =>
            string.Join('|', CashUpId, CashierUserId, Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Warehouse);

        public static CashUpKey Parse(string key)
        {
            var parts = key.Split('|', 4);
            return new CashUpKey(
                int.Parse(parts[0]), Guid.Parse(parts[1]), parts[3],
                DateTime.ParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
    }
}
