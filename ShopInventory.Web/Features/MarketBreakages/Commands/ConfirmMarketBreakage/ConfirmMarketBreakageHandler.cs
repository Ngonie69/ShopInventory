using ErrorOr;
using MediatR;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;
using ShopInventory.Web.Models;
using ShopInventory.Web.Services;

namespace ShopInventory.Web.Features.MarketBreakages.Commands.ConfirmMarketBreakage;

public sealed class ConfirmMarketBreakageHandler(
    IMarketBreakageService breakageService,
    IAuditService auditService,
    ILogger<ConfirmMarketBreakageHandler> logger)
    : IRequestHandler<ConfirmMarketBreakageCommand, ErrorOr<MarketBreakageDecisionResultDto>>
{
    public async Task<ErrorOr<MarketBreakageDecisionResultDto>> Handle(
        ConfirmMarketBreakageCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (success, message, value) = await breakageService.ConfirmAsync(request.Id, new ConfirmMarketBreakageRequestDto
            {
                Lines = request.Lines.ToList(),
                AddedLines = request.AddedLines.ToList(),
                Remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim()
            });

            await TryAuditAsync(request, success, message, value?.Breakage.SapDocNum);

            return success && value is not null ? value : Errors.MarketBreakage.DecisionFailed(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error confirming market breakage {Id}", request.Id);
            await TryAuditAsync(request, false, ex.Message, null);
            return Errors.MarketBreakage.DecisionFailed("The breakage could not be confirmed.");
        }
    }

    private async Task TryAuditAsync(ConfirmMarketBreakageCommand request, bool success, string message, int? docNum)
    {
        try
        {
            var counted = request.Lines.Sum(line => line.ConfirmedQuantity)
                + request.AddedLines.Sum(line => line.ConfirmedQuantity);
            var added = request.AddedLines.Count == 0
                ? string.Empty
                : $", adding {string.Join(", ", request.AddedLines.Select(line => $"{line.ItemCode} x {line.ConfirmedQuantity:0.##}"))} the rep did not report";
            await auditService.LogAsync(
                AuditActions.ConfirmMarketBreakage,
                "MarketBreakage",
                request.Id.ToString(),
                $"Confirmed breakage report {request.Id}: {counted:0.##} unit(s) counted{added}"
                    + (docNum is int number ? $", transfer #{number} to returns." : ".")
                    + $" {message}",
                success,
                success ? null : message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to audit the confirmation of market breakage {Id}", request.Id);
        }
    }
}
