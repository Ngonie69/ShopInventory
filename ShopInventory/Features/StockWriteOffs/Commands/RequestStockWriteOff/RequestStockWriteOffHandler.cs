using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs.Commands.RequestStockWriteOff;

/// <summary>
/// Records wastage a shop till reports, as a <see cref="StockWriteOffStatuses.Requested"/> write-off.
/// </summary>
/// <remarks>
/// <para>
/// Nothing reaches SAP from here, and nothing here needs SAP to be answering. The reason is checked
/// against SAP's list when SAP gives one and the configured list when it does not, exactly as the Web's
/// count is; the units are settled from the local item cache. The stock check and the goods issue are
/// the office's, when it posts the request by id.
/// </para>
/// <para>
/// The warehouse is the till's shop's, whatever the body says. A body naming another warehouse is
/// refused rather than rewritten, because a till asking for somebody else's stock is a bug or a probe
/// that somebody should see.
/// </para>
/// </remarks>
public sealed class RequestStockWriteOffHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IOptions<StockWriteOffSettings> writeOffSettings,
    IAuditService auditService,
    ILogger<RequestStockWriteOffHandler> logger)
    : IRequestHandler<RequestStockWriteOffCommand, ErrorOr<StockWriteOffRequestResultDto>>
{
    public async Task<ErrorOr<StockWriteOffRequestResultDto>> Handle(
        RequestStockWriteOffCommand command,
        CancellationToken cancellationToken)
    {
        var request = command.Request;

        var account = await StockWriteOffTillAccount.ResolveAsync(context, command.UserId, cancellationToken);
        if (account.IsError)
            return account.Errors;

        var till = account.Value;

        var named = request.WarehouseCode?.Trim();
        if (!string.IsNullOrEmpty(named)
            && !string.Equals(named, till.WarehouseCode, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.StockWriteOff.WarehouseOutsideShop(named, till.WarehouseCode);
        }

        var clientRequestId = request.ClientRequestId!.Trim();

        // A resend is answered with what was recorded, before the reason and units are judged again:
        // the list they are judged against may have changed since, and the report is already in.
        var existing = await context.StockWriteOffs
            .AsNoTracking()
            .Where(row => row.ClientRequestId == clientRequestId)
            .Select(row => new { row.Id, row.RaisedByUserId })
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return existing.RaisedByUserId == command.UserId
                ? await ReplayAsync(existing.Id, cancellationToken)
                : Errors.StockWriteOff.DuplicateRequestFromAnotherUser;
        }

        var reasonCheck = await StockWriteOffIntake.CheckReasonAsync(
            sapClient, writeOffSettings.Value, logger, request.Reason, cancellationToken);
        if (reasonCheck.IsError)
            return reasonCheck.Errors;

        var linesCheck = await StockWriteOffIntake.NormalizeLinesAsync(context, request.Lines, cancellationToken);
        if (linesCheck.IsError)
            return linesCheck.Errors;

        var recorded = await StockWriteOffIntake.FindOrCreateAsync(
            context,
            new StockWriteOffDraft(
                clientRequestId,
                till.UserId,
                till.UserName,
                till.WarehouseCode,
                request.Reason,
                request.Remarks,
                StockWriteOffIntake.ParseIsoDate(request.DocDate),
                StockWriteOffSources.Till,
                StockWriteOffStatuses.Requested,
                request.Lines),
            cancellationToken);
        if (recorded.IsError)
            return recorded.Errors;

        var (writeOff, existed) = recorded.Value;

        // Lost a race to a concurrent submit of the same report: that one is this one.
        if (existed)
            return await ReplayAsync(writeOff.Id, cancellationToken);

        logger.LogInformation(
            "Stock write-off {WriteOffId} requested from the till by {UserId} at {Shop} ({Warehouse}): {LineCount} line(s), {Quantity} unit(s), {Reason}",
            writeOff.Id, till.UserId, till.ShopName, till.WarehouseCode,
            writeOff.Lines.Count, writeOff.Lines.Sum(line => line.Quantity), writeOff.Reason);

        await AuditAsync(writeOff, till);

        var detail = await StockWriteOffIntake.ReadDetailAsync(context, writeOff.Id, cancellationToken);
        return new StockWriteOffRequestResultDto
        {
            Message = $"Write-off request #{writeOff.Id} sent. The office will post it to SAP or reject it.",
            AlreadyRequested = false,
            WriteOff = detail!
        };
    }

    private async Task<ErrorOr<StockWriteOffRequestResultDto>> ReplayAsync(int writeOffId, CancellationToken cancellationToken)
    {
        var detail = await StockWriteOffIntake.ReadDetailAsync(context, writeOffId, cancellationToken);
        if (detail is null)
            return Errors.StockWriteOff.NotFound(writeOffId);

        return new StockWriteOffRequestResultDto
        {
            Message = $"Write-off request #{writeOffId} was already received.",
            AlreadyRequested = true,
            WriteOff = detail
        };
    }

    private async Task AuditAsync(StockWriteOffEntity writeOff, StockWriteOffTillAccount till)
    {
        try
        {
            await auditService.LogAsync(
                AuditActions.RequestStockWriteOff, "StockWriteOff", writeOff.Id.ToString(),
                $"Write-off #{writeOff.Id} ({writeOff.Reason}) of {writeOff.Lines.Sum(line => line.Quantity)} unit(s) "
                + $"requested from the till at {till.ShopName} ({till.WarehouseCode}), dated {writeOff.DocDate:yyyy-MM-dd}",
                true);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not audit the till write-off request {WriteOffId}", writeOff.Id);
        }
    }
}
