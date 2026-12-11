using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs.Commands.PostStockWriteOff;

/// <summary>
/// Posts a recorded write-off to SAP by id, through the same <see cref="StockWriteOffPoster"/> as the
/// Web's one-step create, and records who in the office decided it.
/// </summary>
/// <remarks>
/// <para>
/// Posted on the date stored with the write-off — for a till request, the day the stock spoiled — so
/// the goods issue lands on the day the loss happened rather than the day the office got to it.
/// </para>
/// <para>
/// A second person posting, or posting a write-off somebody has just rejected, is a 409: the post lock
/// refuses a post still running, and the claim refuses a write-off no longer in a state a post may start
/// from. A write-off already posted is also a 409 rather than a replay, because whoever asked second
/// did not post it and should not be told they did.
/// </para>
/// </remarks>
public sealed class PostStockWriteOffHandler(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IStockValidationService stockValidation,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    IOptions<SAPSettings> sapSettings,
    IOptions<StockWriteOffSettings> writeOffSettings,
    ILogger<PostStockWriteOffHandler> logger,
    WebhookEventPublisher? webhookEventPublisher = null)
    : IRequestHandler<PostStockWriteOffCommand, ErrorOr<StockWriteOffResultDto>>
{
    public async Task<ErrorOr<StockWriteOffResultDto>> Handle(
        PostStockWriteOffCommand command,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
            return Errors.StockWriteOff.SapDisabled;

        var userName = await StockWriteOffActor.ResolveNameAsync(context, command.UserId, cancellationToken);
        if (userName is null)
            return Errors.StockWriteOff.UserNotFound;

        var writeOff = await context.StockWriteOffs
            .AsNoTracking()
            .Where(row => row.Id == command.WriteOffId)
            .Select(row => new { row.Status, row.DocDate })
            .FirstOrDefaultAsync(cancellationToken);

        if (writeOff is null)
            return Errors.StockWriteOff.NotFound(command.WriteOffId);

        if (!StockWriteOffStatuses.MayPostById(writeOff.Status))
            return Errors.StockWriteOff.NotActionable(writeOff.Status);

        var poster = new StockWriteOffPoster(
            context,
            sapClient,
            stockValidation,
            idempotencyRequestStore,
            auditService,
            writeOffSettings.Value,
            logger,
            webhookEventPublisher);

        var remarks = string.IsNullOrWhiteSpace(command.Remarks) ? null : command.Remarks.Trim();

        var result = await poster.PostAsync(
            command.WriteOffId,
            writeOff.DocDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            new StockWriteOffDecision(command.UserId, userName, remarks),
            cancellationToken);

        // The lock remembered a post that finished after this request read the record: somebody else
        // posted it, so this one did nothing.
        if (!result.IsError && result.Value.AlreadyPosted)
            return Errors.StockWriteOff.NotActionable(StockWriteOffStatuses.Posted);

        if (!result.IsError)
        {
            logger.LogInformation(
                "Stock write-off {WriteOffId} posted by {UserId} from {Status}",
                command.WriteOffId, command.UserId, writeOff.Status);
        }

        return result;
    }
}
