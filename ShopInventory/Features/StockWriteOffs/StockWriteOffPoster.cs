using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Idempotency;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.StockWriteOffs;

/// <summary>
/// Issues a recorded write-off out of SAP as a goods issue. The one place that happens, for the Web's
/// one-step count-and-post and for the office posting a till request by id alike.
/// </summary>
/// <remarks>
/// <para>
/// Two guards, each covering what the other cannot. The post lock (<see cref="IIdempotencyRequestStore"/>,
/// scope <see cref="IdempotencyScope"/>, keyed on the record alone and never on the caller) stops two
/// people posting one write-off. The claim — one conditional update from a <see cref="StockWriteOffStatuses.Claimable"/>
/// state to <see cref="StockWriteOffStatuses.Posting"/> — is the lasting guard, because the lock row
/// expires within the hour while the record does not, and it is also what a reject racing a post
/// collides with.
/// </para>
/// <para>
/// Once the record is claimed the request's token is dropped: from there the goods issue is an
/// obligation, and a closed browser tab must not leave stock half written off.
/// </para>
/// <para>
/// Built by the handlers that need it from their own dependencies rather than registered, so the
/// tests that build <c>CreateStockWriteOffHandler</c> directly keep doing so unchanged.
/// </para>
/// </remarks>
public sealed class StockWriteOffPoster(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    IStockValidationService stockValidation,
    IIdempotencyRequestStore idempotencyRequestStore,
    IAuditService auditService,
    StockWriteOffSettings writeOffSettings,
    ILogger logger,
    WebhookEventPublisher? webhookEventPublisher = null)
{
    public const string IdempotencyScope = "stock-write-off-post";

    /// <summary>
    /// Takes the post lock, claims the write-off, and issues it.
    /// </summary>
    /// <param name="writeOffId">The record to post.</param>
    /// <param name="docDate">The goods issue's date, <c>yyyy-MM-dd</c>; null posts on SAP's business day.</param>
    /// <param name="decision">
    /// The office account posting a till request, written onto the record in the same update that
    /// claims it. Null for the Web's one-step create, where the raiser is the poster.
    /// </param>
    /// <param name="cancellationToken">Honoured up to the claim, and dropped from there.</param>
    /// <returns>
    /// The posted write-off; or, when the lock remembers a post that already finished, the record with
    /// <see cref="StockWriteOffResultDto.AlreadyPosted"/> set.
    /// </returns>
    public async Task<ErrorOr<StockWriteOffResultDto>> PostAsync(
        int writeOffId,
        string? docDate,
        StockWriteOffDecision? decision,
        CancellationToken cancellationToken)
    {
        var acquired = await idempotencyRequestStore.TryAcquireAsync<StockWriteOffPostReceipt>(
            IdempotencyScope,
            writeOffId.ToString(),
            new { WriteOffId = writeOffId },
            cancellationToken);

        switch (acquired.Outcome)
        {
            case IdempotencyAcquireOutcome.ReplayAvailable:
                return await AlreadyPostedAsync(writeOffId);
            case IdempotencyAcquireOutcome.InProgress:
                return Errors.StockWriteOff.PostInProgress;
            case IdempotencyAcquireOutcome.RequestMismatch:
                return Errors.Idempotency.RequestMismatch("stock write-off");
        }

        var requestId = acquired.RequestId!.Value;
        var release = true;
        try
        {
            var result = await ClaimAndPostAsync(writeOffId, docDate, decision, cancellationToken);
            if (!result.IsError && result.Value.WriteOff.SapDocEntry is int docEntry)
            {
                await idempotencyRequestStore.CompleteAsync(
                    requestId,
                    new StockWriteOffPostReceipt(docEntry, result.Value.WriteOff.SapDocNum),
                    CancellationToken.None);
                release = false;
            }

            return result;
        }
        finally
        {
            if (release)
            {
                try { await idempotencyRequestStore.ReleaseAsync(requestId, CancellationToken.None); }
                catch (Exception exception)
                {
                    logger.LogWarning(exception,
                        "Failed to release the post lock for stock write-off {WriteOffId}", writeOffId);
                }
            }
        }
    }

    /// <summary>The record as it stands, answered as a post that already happened.</summary>
    public async Task<ErrorOr<StockWriteOffResultDto>> AlreadyPostedAsync(int writeOffId)
    {
        var detail = await StockWriteOffIntake.ReadDetailAsync(context, writeOffId, CancellationToken.None);
        if (detail is null)
            return Errors.StockWriteOff.NotFound(writeOffId);

        return new StockWriteOffResultDto
        {
            AlreadyPosted = true,
            Message = detail.SapDocNum is int docNum
                ? $"Already written off by goods issue #{docNum}."
                : "Already written off.",
            WriteOff = detail
        };
    }

    private async Task<ErrorOr<StockWriteOffResultDto>> ClaimAndPostAsync(
        int writeOffId,
        string? docDate,
        StockWriteOffDecision? decision,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var claimable = StockWriteOffStatuses.Claimable.ToList();

        var claimed = await context.StockWriteOffs
            .Where(row => row.Id == writeOffId && claimable.Contains(row.Status))
            .ExecuteUpdateAsync(setters =>
            {
                setters
                    .SetProperty(row => row.Status, StockWriteOffStatuses.Posting)
                    .SetProperty(row => row.LastAttemptedAtUtc, now);

                // In the claim itself, so whoever claimed is whoever is recorded: two people pressing
                // "Post" at once cannot leave one's name on the other's goods issue.
                if (decision is not null)
                {
                    setters
                        .SetProperty(row => row.DecidedByUserId, decision.UserId)
                        .SetProperty(row => row.DecidedByName, decision.UserName)
                        .SetProperty(row => row.DecidedAtUtc, now)
                        .SetProperty(row => row.DecisionRemarks, decision.Remarks);
                }
            },
            cancellationToken);

        if (claimed == 0)
        {
            var moved = await StockWriteOffIntake.ReadDetailAsync(context, writeOffId, cancellationToken);
            return moved is null
                ? Errors.StockWriteOff.NotFound(writeOffId)
                : Errors.StockWriteOff.NotActionable(moved.Status);
        }

        // Past the claim: nothing downstream may be cancelled by the caller going away.
        var token = CancellationToken.None;

        // Loaded after the claim, so the tracked copy is the claimed row rather than a stale one the
        // conditional update wrote around.
        var writeOff = await context.StockWriteOffs
            .AsTracking()
            .Include(row => row.Lines)
            .SingleAsync(row => row.Id == writeOffId, token);

        // A tracked copy loaded earlier in this context (the create path holds the one it inserted)
        // keeps its old values over what the conditional update wrote; read the claimed row's.
        await context.Entry(writeOff).ReloadAsync(token);

        var payload = BuildGoodsIssueRequest(writeOff, docDate);

        try
        {
            // The stock check the transfer path uses, asked about one side. It reads only the source
            // warehouse of the request it is given, so a write-off is a transfer with no destination
            // as far as it is concerned, and it comes back having read exactly what a goods issue
            // needs to know.
            var stock = await stockValidation.ValidateInventoryTransferStockAsync(
                AsSourceOnlyTransfer(writeOff),
                token);

            if (!stock.IsValid)
            {
                var message = $"Warehouse {writeOff.WarehouseCode} does not hold enough stock in SAP: "
                    + string.Join("; ", stock.Errors.Select(error => error.Message));
                await FailAsync(writeOff, message);
                return Errors.StockWriteOff.InsufficientStock(message);
            }

            if (!stock.StockWasFullyRead)
            {
                // Unread is not the same as short, and the difference decides whether stock may be
                // destroyed. Fail closed.
                var message = "Could not read stock from SAP for warehouse(s) "
                    + string.Join(", ", stock.UnreadableWarehouses)
                    + ". Nothing was written off; post again once SAP is answering.";
                await FailAsync(writeOff, message);
                return Errors.StockWriteOff.PostFailed(message);
            }

            var issued = await sapClient.CreateGoodsIssueAsync(payload, token);

            writeOff.Status = StockWriteOffStatuses.Posted;
            writeOff.SapDocEntry = issued.DocEntry;
            writeOff.SapDocNum = issued.DocNum;
            writeOff.SapReference = payload.SapReference;
            writeOff.PostedAtUtc = DateTime.UtcNow;
            writeOff.LastError = null;
            await context.SaveChangesAsync(token);

            logger.LogInformation(
                "Stock write-off {WriteOffId} issued out of {Warehouse}. DocEntry {DocEntry}, DocNum {DocNum}",
                writeOff.Id, writeOff.WarehouseCode, issued.DocEntry, issued.DocNum);

            await AuditAsync(writeOff, issued.DocNum);

            // Through the publisher, which never throws, and not IWebhookService directly. Anything
            // thrown from here lands in the catch below, which marks this write-off PostFailed — and a
            // posted write-off marked failed invites the second post that writes the stock off twice.
            //
            // Only here, on the path that actually issued. A resend answers from AlreadyPostedAsync and
            // never reaches this line, so a replayed request does not announce the adjustment again.
            if (webhookEventPublisher != null)
            {
                await webhookEventPublisher.PublishAsync(
                    WebhookEventTypes.InventoryAdjusted,
                    new
                    {
                        writeOffId = writeOff.Id,
                        docEntry = issued.DocEntry,
                        docNum = issued.DocNum,
                        warehouseCode = writeOff.WarehouseCode,
                        reason = writeOff.Reason,
                        direction = "out",
                        lines = writeOff.Lines
                            .OrderBy(line => line.LineNum)
                            .Select(line => new { line.ItemCode, line.Quantity, line.UoMCode, line.BatchNumber })
                            .ToList(),
                        postedAtUtc = writeOff.PostedAtUtc
                    });
            }

            return new StockWriteOffResultDto
            {
                Message = $"Written off. Goods issue #{issued.DocNum} took {writeOff.Lines.Count} line(s) "
                    + $"out of {writeOff.WarehouseCode}.",
                WriteOff = (await StockWriteOffIntake.ReadDetailAsync(context, writeOff.Id, token))!
            };
        }
        catch (OperationCanceledException exception)
        {
            // Nothing cancels this token, so this is the SAP client's own timeout: the request reached
            // SAP and no answer came back. The goods issue may exist, so the record says so rather
            // than inviting a retry that would write the stock off twice.
            logger.LogError(exception,
                "The SAP goods issue for stock write-off {WriteOffId} timed out; the outcome is unknown",
                writeOff.Id);
            const string message = "SAP did not answer in time, so it is not known whether the stock was written "
                + "off. Check SAP for this goods issue before posting again — posting again will issue it again.";
            await FailAsync(writeOff, message);
            return Errors.StockWriteOff.PostFailed(message);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to post stock write-off {WriteOffId} to SAP", writeOff.Id);
            await FailAsync(writeOff, exception.Message);
            return Errors.StockWriteOff.PostFailed($"SAP refused the write-off: {exception.Message}");
        }
    }

    private CreateGoodsIssueRequest BuildGoodsIssueRequest(StockWriteOffEntity writeOff, string? docDate)
    {
        return new CreateGoodsIssueRequest
        {
            WarehouseCode = writeOff.WarehouseCode,
            DocDate = docDate,
            Comments = BuildComments(writeOff),
            JournalMemo = writeOffSettings.JournalMemo,
            ClientRequestId = writeOff.ClientRequestId,
            SapReference = $"write-off-{writeOff.Id}",
            Lines = writeOff.Lines
                .OrderBy(line => line.LineNum)
                .Select(line => new CreateGoodsIssueLineRequest
                {
                    ItemCode = line.ItemCode,
                    Quantity = line.Quantity,
                    UoMCode = line.UoMCode,
                    // The reason is the header's, on every line, because SAP keeps it on the line —
                    // the same reason a cancellation credit note writes it to all of them.
                    Reason = writeOff.Reason,
                    // One batch per line, because a line is one thing counted. SAP takes a list, and
                    // the list adding up to the line quantity is what it checks.
                    BatchNumbers = line.BatchNumber is null
                        ? null
                        : [new TransferBatchRequest { BatchNumber = line.BatchNumber, Quantity = line.Quantity }],
                    SerialNumbers = line.SerialNumber is null
                        ? null
                        : [new TransferSerialRequest { InternalSerialNumber = line.SerialNumber, Quantity = 1 }]
                })
                .ToList()
        };
    }

    /// <summary>
    /// The write-off as a one-sided transfer, purely so the existing stock check can read it.
    /// </summary>
    /// <remarks>
    /// <c>ToWarehouse</c> is left null on purpose:
    /// <see cref="IStockValidationService.ValidateInventoryTransferStockAsync"/> reads only the source
    /// side of what it is given, and naming a destination here would invent one. If that method ever
    /// starts reading a destination, <c>StockWriteOffTests</c> is where it will be caught.
    /// </remarks>
    private static CreateInventoryTransferRequest AsSourceOnlyTransfer(StockWriteOffEntity writeOff)
    {
        return new CreateInventoryTransferRequest
        {
            FromWarehouse = writeOff.WarehouseCode,
            ClientRequestId = writeOff.ClientRequestId,
            Lines = writeOff.Lines
                .OrderBy(line => line.LineNum)
                .Select(line => new CreateInventoryTransferLineRequest
                {
                    ItemCode = line.ItemCode,
                    Quantity = line.Quantity,
                    UoMCode = line.UoMCode,
                    FromWarehouseCode = writeOff.WarehouseCode,
                    BatchNumbers = line.BatchNumber is null
                        ? null
                        : [new TransferBatchRequest { BatchNumber = line.BatchNumber, Quantity = line.Quantity }],
                    SerialNumbers = line.SerialNumber is null
                        ? null
                        : [new TransferSerialRequest { InternalSerialNumber = line.SerialNumber, Quantity = 1 }]
                })
                .ToList()
        };
    }

    private static string BuildComments(StockWriteOffEntity writeOff)
    {
        var comments = $"Write-off #{writeOff.Id} out of {writeOff.WarehouseCode} — {writeOff.Reason}. "
            + $"Raised by {writeOff.RaisedByName}.";

        // A till request names who in the office decided it, so the goods issue says both.
        if (writeOff.Source == StockWriteOffSources.Till && !string.IsNullOrWhiteSpace(writeOff.DecidedByName))
            comments += $" Reported at the till, posted by {writeOff.DecidedByName}.";

        if (!string.IsNullOrWhiteSpace(writeOff.Remarks))
            comments += $" {writeOff.Remarks.Trim()}";

        return comments.Length <= SapCommentsLength ? comments : comments[..SapCommentsLength];
    }

    /// <summary>SAP's Comments column on a document.</summary>
    private const int SapCommentsLength = 254;

    private async Task FailAsync(StockWriteOffEntity writeOff, string message)
    {
        writeOff.Status = StockWriteOffStatuses.PostFailed;
        writeOff.LastError = message.Length > 2000 ? message[..2000] : message;
        await context.SaveChangesAsync(CancellationToken.None);
    }

    private async Task AuditAsync(StockWriteOffEntity writeOff, int docNum)
    {
        try
        {
            await auditService.LogAsync(
                AuditActions.CreateStockWriteOff, "StockWriteOff", writeOff.Id.ToString(),
                $"Write-off #{writeOff.Id} ({writeOff.Reason}) issued {writeOff.Lines.Sum(line => line.Quantity)} "
                + $"unit(s) out of {writeOff.WarehouseCode} as goods issue #{docNum}"
                + (writeOff.Source == StockWriteOffSources.Till && writeOff.DecidedByName is not null
                    ? $", reported at the till by {writeOff.RaisedByName} and posted by {writeOff.DecidedByName}"
                    : string.Empty),
                true);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not audit stock write-off {WriteOffId}", writeOff.Id);
        }
    }
}

/// <summary>The office account deciding a till request, and what it said.</summary>
public sealed record StockWriteOffDecision(Guid UserId, string UserName, string? Remarks);

/// <summary>
/// What a completed post is remembered by, so a replay can answer without going back to SAP.
/// </summary>
public sealed record StockWriteOffPostReceipt(int DocEntry, int? DocNum);
