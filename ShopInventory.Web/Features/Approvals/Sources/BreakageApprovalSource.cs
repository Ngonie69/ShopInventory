using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Features.MarketBreakages.Commands.RejectMarketBreakage;
using ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakage;
using ShopInventory.Web.Features.MarketBreakages.Queries.GetMarketBreakages;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>
/// Broken stock a van brought back. It can be turned down here, but not approved: confirming is typing what was
/// counted for every line, which Market Breakages asks for and never fills in from the rep's own figures.
/// </summary>
public sealed class BreakageApprovalSource(IMediator mediator) : IApprovalSource
{
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.Breakages;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var read = await mediator.Send(new GetMarketBreakagesQuery(MarketBreakageStatus.Pending, null, 1, PageSize), cancellationToken);
        return read.IsError
            ? read.Errors
            : new ApprovalQueue(read.Value.Items.Select(ToItem).ToList(), read.Value.TotalCount > read.Value.Items.Count);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var read = await mediator.Send(new GetMarketBreakageQuery(int.Parse(item.Key)), cancellationToken);
        return read.IsError ? read.Errors : ToDetail(read.Value);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        if (decision.Approve)
        {
            return Errors.Approval.DecisionFailed("Broken stock is confirmed by counting it on Market Breakages.");
        }

        var result = await mediator.Send(new RejectMarketBreakageCommand(int.Parse(item.Key), decision.Reason ?? string.Empty), cancellationToken);
        return result.IsError ? result.Errors : new ApprovalOutcome(result.Value.Message);
    }

    internal static ApprovalItem ToItem(MarketBreakageSummaryDto report) => new()
    {
        Source = ApprovalSourceKind.Breakages,
        Category = ApprovalCategory.WriteOffs,
        Key = report.Id.ToString(),
        Kind = "Market breakage",
        Reference = report.Id.ToString(),
        Name = ApprovalText.Clean(report.CardName) ?? report.VanWarehouseCode,
        Figure = ApprovalText.Units(report.TotalReportedQuantity),
        Reason = report.Reasons.Count > 0 ? string.Join(", ", report.Reasons) : null,
        RaisedBy = ApprovalText.Clean(report.ReportedByName),
        RaisedOn = ApprovalText.Cat(report.CapturedAtUtc),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(MarketBreakageDetailDto report)
    {
        var waiting = MarketBreakageStatus.MayReject(report.Status);
        return new ApprovalDetail
        {
            Reason = ApprovalText.Clean(report.Remarks),
            Facts =
            [
                new("Van", report.VanWarehouseCode),
                new("Customer", ApprovalText.Or(report.CardCode, "Not given")),
                new("Lines", report.Lines.Count.ToString()),
                new("Status", MarketBreakageStatus.Describe(report.Status))
            ],
            Lines = report.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.ReportedQuantity),
                    ApprovalText.Or(line.Reason, "–")))
                .ToList(),
            LastColumn = "Reason",
            Path =
            [
                new(ApprovalText.Or(report.ReportedByName, "Not recorded"), "reported it"),
                new("Office", waiting ? "counts it, then confirms" : MarketBreakageStatus.Describe(report.Status).ToLowerInvariant(), waiting)
            ],
            CanTurnDown = waiting,
            BlockedNote = waiting
                ? "Broken stock is confirmed by counting every line, so that is done on Market Breakages."
                : "This report is no longer waiting."
        };
    }
}
