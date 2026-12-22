using ErrorOr;
using MediatR;
using ShopInventory.Web.Features.StockWriteOffs.Commands.PostStockWriteOff;
using ShopInventory.Web.Features.StockWriteOffs.Commands.RejectStockWriteOff;
using ShopInventory.Web.Features.StockWriteOffs.Queries.GetStockWriteOff;
using ShopInventory.Web.Features.StockWriteOffs.Queries.GetStockWriteOffs;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>
/// Write-offs a till asked for. Approving one posts the goods issue in SAP; one SAP refused has moved nothing and
/// is still somebody's to post again or turn down, so it stays here until they do.
/// </summary>
public sealed class WriteOffApprovalSource(IMediator mediator) : IApprovalSource
{
    private const string Requested = "Requested";
    private const string PostFailed = "PostFailed";
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.WriteOffs;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var items = new List<ApprovalItem>();
        var truncated = false;
        foreach (var status in new[] { Requested, PostFailed })
        {
            var read = await mediator.Send(new GetStockWriteOffsQuery(status, null, 1, PageSize), cancellationToken);
            if (read.IsError)
            {
                return read.Errors;
            }

            items.AddRange(read.Value.Items.Where(writeOff => Waits(writeOff.Status, writeOff.IsFromTill)).Select(ToItem));
            truncated |= read.Value.TotalCount > read.Value.Items.Count;
        }

        return new ApprovalQueue(items, truncated);
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        var read = await mediator.Send(new GetStockWriteOffQuery(int.Parse(item.Key)), cancellationToken);
        return read.IsError ? read.Errors : ToDetail(read.Value);
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var id = int.Parse(item.Key);
        var result = decision.Approve
            ? await mediator.Send(new PostStockWriteOffCommand(id, decision.Reason), cancellationToken)
            : await mediator.Send(new RejectStockWriteOffCommand(id, decision.Reason ?? string.Empty), cancellationToken);
        return result.IsError ? result.Errors : new ApprovalOutcome(result.Value.Message);
    }

    /// <summary>As Stock Write-offs decides who may be turned down: a failed post the office raised is not a request.</summary>
    private static bool Waits(string status, bool fromTill) => status == Requested || status == PostFailed && fromTill;

    internal static ApprovalItem ToItem(StockWriteOffSummary writeOff) => new()
    {
        Source = ApprovalSourceKind.WriteOffs,
        Category = ApprovalCategory.WriteOffs,
        Key = writeOff.Id.ToString(),
        Kind = "Stock write-off",
        Reference = writeOff.Id.ToString(),
        Name = writeOff.WarehouseCode,
        Figure = ApprovalText.Units(writeOff.TotalQuantity),
        Reason = ApprovalText.Clean(writeOff.Reason),
        RaisedBy = ApprovalText.Clean(writeOff.RaisedByName),
        RaisedOn = ApprovalText.Cat(writeOff.CreatedAtUtc),
        RaisedTimeKnown = true,
        CheckFirst = writeOff.Status == PostFailed
    };

    internal static ApprovalDetail ToDetail(StockWriteOffDetail writeOff)
    {
        var waiting = Waits(writeOff.Status, writeOff.IsFromTill);
        return new ApprovalDetail
        {
            Reason = string.Join(". ", new[] { ApprovalText.Clean(writeOff.Reason), ApprovalText.Clean(writeOff.Remarks) }.OfType<string>()),
            Warnings = writeOff.Status == PostFailed
                ? [new ApprovalWarning("Approved before, but SAP did not take it", ApprovalText.Or(writeOff.LastError, "Nothing was written off. Approving posts it again."))]
                : [],
            Facts =
            [
                new("Warehouse", writeOff.WarehouseCode),
                new("Lines", writeOff.Lines.Count.ToString()),
                new("Reported from", writeOff.IsFromTill ? "Shop till" : "The office"),
                new("Posting date", writeOff.DocDate is DateOnly day ? ApprovalText.Day(day.ToDateTime(TimeOnly.MinValue)) : "The day it is approved")
            ],
            Lines = writeOff.Lines
                .Select(line => new ApprovalLine(
                    ApprovalText.Item(line.ItemCode, line.ItemDescription),
                    ApprovalText.Quantity(line.Quantity),
                    ApprovalText.Clean(line.BatchNumber) ?? ApprovalText.Or(line.SerialNumber, "–")))
                .ToList(),
            LastColumn = "Batch",
            Path =
            [
                new(ApprovalText.Or(writeOff.RaisedByName, "Not recorded"), "reported it"),
                new("Office", waiting ? "needs one approval" : writeOff.Status.ToLowerInvariant(), waiting)
            ],
            CanApprove = waiting,
            CanTurnDown = waiting,
            BlockedNote = waiting ? null : "This write-off is no longer waiting for approval.",
            ApproveNote = "Approving takes the stock out of the warehouse in SAP. This cannot be undone.",
            ConfirmApprove = true
        };
    }
}
