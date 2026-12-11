using ErrorOr;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs.Commands.CreateStockWriteOff;

/// <summary>
/// Records a write-off and issues the stock out of SAP in one go.
/// </summary>
/// <remarks>
/// <para>
/// Single-step by design: the person counting is the person committing, and the record is written
/// before the goods issue so that a post which fails, or whose reply is lost, leaves something to act
/// on rather than nothing at all.
/// </para>
/// <para>
/// Three guards, each covering what the others cannot. <see cref="StockWriteOffEntity.ClientRequestId"/>
/// makes a resent submit find the write-off it already raised. The post lock
/// (<see cref="IIdempotencyRequestStore"/>, keyed on the record alone and never on the caller) stops
/// two people posting one write-off. And the <see cref="StockWriteOffStatuses.Posted"/> check is the
/// lasting guard, because the lock row expires within the hour while the record does not. The last two
/// live in <see cref="StockWriteOffPoster"/>, shared with the office posting a till request by id.
/// </para>
/// <para>
/// Once the record is claimed the request's token is dropped: from there the goods issue is an
/// obligation, and a closed browser tab must not leave stock half written off.
/// </para>
/// </remarks>
public sealed class CreateStockWriteOffHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IStockValidationService stockValidation,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    IOptions<SAPSettings> sapSettings,
    IOptions<StockWriteOffSettings> writeOffSettings,
    ILogger<CreateStockWriteOffHandler> logger,
    // Optional so the tests that build this handler directly are unaffected; null publishes nothing.
    WebhookEventPublisher? webhookEventPublisher = null)
    : IRequestHandler<CreateStockWriteOffCommand, ErrorOr<StockWriteOffResultDto>>
{
    public const string IdempotencyScope = StockWriteOffPoster.IdempotencyScope;

    public async Task<ErrorOr<StockWriteOffResultDto>> Handle(
        CreateStockWriteOffCommand command,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
            return Errors.StockWriteOff.SapDisabled;

        var request = command.Request;

        var warehouse = request.WarehouseCode?.Trim();
        if (string.IsNullOrWhiteSpace(warehouse))
            return Errors.StockWriteOff.WarehouseRequired;

        if (request.Lines is null || request.Lines.Count == 0)
            return Errors.StockWriteOff.NothingToWriteOff;

        var userName = await StockWriteOffActor.ResolveNameAsync(context, command.UserId, cancellationToken);
        if (userName is null)
            return Errors.StockWriteOff.UserNotFound;

        var reasonCheck = await StockWriteOffIntake.CheckReasonAsync(
            sapClient, writeOffSettings.Value, logger, request.Reason, cancellationToken);
        if (reasonCheck.IsError)
            return reasonCheck.Errors;

        var warehouseCheck = await CheckWarehouseAsync(warehouse, cancellationToken);
        if (warehouseCheck.IsError)
            return warehouseCheck.Errors;

        // Quantities and units settled before anything is persisted, so a record is never written for
        // a document that could never have been built.
        var linesCheck = await StockWriteOffIntake.NormalizeLinesAsync(context, request.Lines, cancellationToken);
        if (linesCheck.IsError)
            return linesCheck.Errors;

        // Kept on the record from now on, so a write-off says which day it was posted on. A request
        // naming none posts on SAP's business day, which is today in Harare — the day stored here.
        var docDate = StockWriteOffIntake.ParseIsoDate(request.DocDate) ?? StockWriteOffIntake.BusinessToday();

        var existing = await StockWriteOffIntake.FindOrCreateAsync(
            context,
            new StockWriteOffDraft(
                request.ClientRequestId,
                command.UserId,
                userName,
                warehouse,
                request.Reason,
                request.Remarks,
                docDate,
                StockWriteOffSources.Web,
                StockWriteOffStatuses.Pending,
                request.Lines),
            cancellationToken);
        if (existing.IsError)
            return existing.Errors;

        var writeOff = existing.Value.WriteOff;
        var poster = CreatePoster();

        if (writeOff.Status == StockWriteOffStatuses.Posted)
            return await poster.AlreadyPostedAsync(writeOff.Id);

        // A till request found under this id is the office's to post, by id, where the decision is kept.
        if (writeOff.Status == StockWriteOffStatuses.Requested)
            return Errors.StockWriteOff.AwaitingOffice;

        if (!StockWriteOffStatuses.MayPost(writeOff.Status))
            return Errors.StockWriteOff.NotActionable(writeOff.Status);

        // The date this request names, as before: a retry under the same id posts on the date the
        // retry asked for, not on the one stored by the first attempt.
        return await poster.PostAsync(writeOff.Id, request.DocDate, decision: null, cancellationToken);
    }

    private StockWriteOffPoster CreatePoster() => new(
        context,
        sapClient,
        stockValidation,
        idempotencyRequestStore,
        auditService,
        writeOffSettings.Value,
        logger,
        webhookEventPublisher);

    private async Task<ErrorOr<Success>> CheckWarehouseAsync(string warehouse, CancellationToken cancellationToken)
    {
        try
        {
            var warehouses = await sapClient.GetWarehousesAsync(cancellationToken);
            if (warehouses.Count == 0)
                return Result.Success;

            return warehouses.Any(row => string.Equals(row.WarehouseCode, warehouse, StringComparison.OrdinalIgnoreCase))
                ? Result.Success
                : Errors.StockWriteOff.UnknownWarehouse(warehouse);
        }
        catch (Exception exception)
        {
            // A warehouse this system cannot list is still a warehouse SAP will judge for itself when
            // the document is posted, so an unreadable list does not stop the write-off here.
            logger.LogWarning(exception, "Could not read the SAP warehouses to check {Warehouse}", warehouse);
            return Result.Success;
        }
    }
}
