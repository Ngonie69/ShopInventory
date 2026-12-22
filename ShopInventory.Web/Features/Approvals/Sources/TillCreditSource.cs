using ErrorOr;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Features.DesktopCreditNotes;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>Credits a till asked for against its own sale. Approving one files it with ZIMRA there and then.</summary>
public sealed class TillCreditSource(IDesktopIntegrationService desktop, ILogger<TillCreditSource> logger) : IApprovalSource
{
    private const int PageSize = 100;

    public ApprovalSourceKind Kind => ApprovalSourceKind.TillCredits;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            var response = await desktop.ListCreditNotesAsync(new DesktopCreditNoteListQuery(
                Status: DesktopCreditRequestStatuses.PendingApproval, PageSize: PageSize));
            return new ApprovalQueue(response.Items.Select(ToItem).ToList(), response.TotalCount > response.Items.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The approvals inbox could not read the till credit requests");
            return Errors.Approval.LoadFailed(exception.Message);
        }
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            // The list carries everything about a request, and there is no read of one by its id.
            var response = await desktop.ListCreditNotesAsync(new DesktopCreditNoteListQuery(
                Status: DesktopCreditRequestStatuses.PendingApproval, PageSize: PageSize));
            var row = response.Items.FirstOrDefault(request => request.Id == Guid.Parse(item.Key));
            return row is null ? Errors.Approval.NoLongerWaiting($"{item.Kind} {item.Reference}") : ToDetail(row);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The approvals inbox could not read till credit request {Id}", item.Key);
            return Errors.Approval.LoadFailed(exception.Message);
        }
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        var id = Guid.Parse(item.Key);
        try
        {
            if (!decision.Approve)
            {
                await desktop.DeclineCreditRequestAsync(id, decision.Reason ?? string.Empty);
                return new ApprovalOutcome($"{item.Name}: {item.Reference} turned down. Its lines are free again and the till has been told.");
            }

            var result = await desktop.ApproveCreditRequestAsync(id, decision.Reason);
            return string.Equals(result.Status, "Fiscalised", StringComparison.OrdinalIgnoreCase)
                ? new ApprovalOutcome($"{item.Name}: {item.Reference} approved and filed with ZIMRA. The till has been told.")
                : new ApprovalOutcome($"{item.Name}: {item.Reference} approved. {DesktopCreditLabels.Outcome(result.Status)}: {result.Message}", NeedsAttention: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The approvals inbox could not decide till credit request {Id}", id);
            return Errors.Approval.DecisionFailed(exception.Message);
        }
    }

    internal static ApprovalItem ToItem(DesktopCreditNoteListRow request) => new()
    {
        Source = ApprovalSourceKind.TillCredits,
        Category = ApprovalCategory.CreditNotes,
        Key = request.Id.ToString(),
        Kind = "Till credit",
        Reference = request.DisplayNumber,
        Name = ApprovalText.Clean(request.SaleCustomerName) ?? ApprovalText.Clean(request.SaleCardName) ?? $"Sale {request.SaleNumber}",
        Figure = ApprovalText.Money(request.Amount, request.Currency),
        Reason = ApprovalText.Clean(request.Reason),
        RaisedBy = ApprovalText.Clean(request.RequestedByName),
        RaisedOn = ApprovalText.Cat(request.CreatedAtUtc),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(DesktopCreditNoteListRow request) => new()
    {
        Reason = string.Join(". ", new[] { ApprovalText.Clean(request.Reason), ApprovalText.Clean(request.Note) }.OfType<string>()),
        Facts =
        [
            new("Sale", request.SaleNumber),
            new("Shop", request.SaleWarehouseCode),
            new("Customer", ApprovalText.Clean(request.SaleCustomerName) ?? ApprovalText.Or(request.SaleCardName, "Walk-in")),
            new("Fiscal receipt", ApprovalText.Or(request.SaleFiscalReceiptNumber, "Not known"))
        ],
        Lines = (request.Lines ?? [])
            .Select(line => new ApprovalLine(ApprovalText.Item(line.ItemCode, line.Name), ApprovalText.Quantity(line.Quantity), ApprovalText.Money(line.LineTotal, null)))
            .ToList(),
        LastColumn = "Total incl. VAT",
        Path =
        [
            new(ApprovalText.Or(request.RequestedByName, "The till"), "asked for it"),
            new("Administrator", "needs one approval", Waiting: true)
        ],
        CanApprove = true,
        CanTurnDown = true,
        ApproveLabel = $"Approve {ApprovalText.Money(request.Amount, request.Currency)}",
        ApproveNote = "Approving files the credit with ZIMRA at once. This cannot be undone.",
        ConfirmApprove = true
    };
}
