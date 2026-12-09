using ErrorOr;
using MediatR;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.CreditNoteApprovals.Queries.GetCreditNoteApproval;

public sealed class GetCreditNoteApprovalHandler(
    ISAPServiceLayerClient sap,
    ISapApprovalLookups lookups,
    ICreditNoteApprovalStageScope stageScope,
    IPlatformCreditStanding platformCreditStanding,
    IOptions<SAPSettings> sapSettings,
    ILogger<GetCreditNoteApprovalHandler> logger)
    : IRequestHandler<GetCreditNoteApprovalQuery, ErrorOr<CreditNoteApprovalDetailDto>>
{
    public async Task<ErrorOr<CreditNoteApprovalDetailDto>> Handle(
        GetCreditNoteApprovalQuery query,
        CancellationToken cancellationToken)
    {
        if (!sapSettings.Value.Enabled)
        {
            return Errors.CreditNoteApproval.SapDisabled;
        }

        var scope = await stageScope.ResolveAsync(query.CallerUserId, cancellationToken);
        if (scope.IsError)
        {
            return scope.Errors;
        }

        var request = await sap.GetApprovalRequestAsync(query.Code, cancellationToken);
        if (request is null || !string.Equals(request.ObjectType, SapObjectTypes.CreditNote, StringComparison.Ordinal))
        {
            return Errors.CreditNoteApproval.NotFound(query.Code);
        }

        if (!scope.Value.Admits(request.CurrentStage))
        {
            return Errors.CreditNoteApproval.OutsideStageScope(query.Code, scope.Value.Describe());
        }

        SAPCreditNote? draft = null;
        if (request.DraftEntry is int draftEntry)
        {
            draft = await sap.GetCreditNoteDraftAsync(draftEntry, cancellationToken);
            if (draft is not null
                && !string.Equals(draft.DocObjectCode, SapDocObjectCodes.CreditNotes, StringComparison.OrdinalIgnoreCase))
            {
                return Errors.CreditNoteApproval.NotACreditNoteDraft(draftEntry);
            }
        }

        // Started before the labels, which need nothing from them, so the checks cost no wait of their own.
        // The attachment list needs only the draft too. It used to be read last, after the invoice room,
        // which made it one more SAP round trip in a row on every drawer with files.
        var alreadyCreditedTask = TryFindAlreadyCreditedAsync(request, draft, cancellationToken);
        var invoiceRoomTask = TryReadInvoiceRoomAsync(request, draft, cancellationToken);
        var attachmentsTask = TryReadAttachmentsAsync(request.Code, draft, cancellationToken);

        var serviceApprover = await TryLookupAsync(() => lookups.GetServiceApproverAsync(cancellationToken), "the service approver");
        var originator = request.OriginatorID is int originatorId
            ? await TryLookupAsync(() => lookups.GetUserAsync(originatorId, cancellationToken), $"SAP user {originatorId}")
            : null;
        var template = request.ApprovalTemplatesID is int templateCode
            ? await TryLookupAsync(() => lookups.GetTemplateAsync(templateCode, cancellationToken), $"approval template {templateCode}")
            : null;
        var stage = request.CurrentStage is int stageCode
            ? await TryLookupAsync(() => lookups.GetStageAsync(stageCode, cancellationToken), $"approval stage {stageCode}")
            : null;

        var alreadyDecided = CreditNoteApprovalProjection.ServiceApproverAlreadyDecided(request, serviceApprover);

        // An approved request whose draft SAP left Pending: name the request the draft still waits on.
        var otherHolds = CreditNoteDraftHolds.LeftBehind(request, draft)
            ? CreditNoteDraftHolds.For(
                await CreditNoteDraftHolds.TryReadAsync(sap, lookups, [draft!.DocEntry], logger, cancellationToken),
                draft.DocEntry)
            : null;

        // The drawer names who keyed the credit note, which the list leaves out to keep its reads down.
        var alreadyCredited = await alreadyCreditedTask;
        var alreadyCreditedBy = alreadyCredited?.UserSign is int userSign
            ? await TryLookupAsync(() => lookups.GetUserAsync(userSign, cancellationToken), $"SAP user {userSign}")
            : null;

        var detail = new CreditNoteApprovalDetailDto
        {
            Request = CreditNoteApprovalProjection.ToListItem(
                request, draft, originator, template, stage, serviceApprover, lookups.ServiceApproverUserCode, alreadyDecided,
                alreadyCredited, alreadyCreditedBy, otherHolds),
            Lines = draft?.DocumentLines?.Select(CreditNoteApprovalProjection.ToLine).ToList() ?? [],
            Decisions = await BuildDecisionsAsync(request, cancellationToken),
            Stage = await BuildStageAsync(request, stage, serviceApprover, alreadyDecided, cancellationToken)
        };

        (detail.InvoiceRoom, detail.InvoiceRoomMessage) = await invoiceRoomTask;

        if (await attachmentsTask is { } attachments)
        {
            (detail.Attachments, detail.AttachmentsUnavailable, detail.AttachmentsMessage) = attachments;
        }

        return detail;
    }

    /// <summary>
    /// The files on the draft, or null when it has none. A failed read leaves the rest of the detail good:
    /// the page says the files could not be listed.
    /// </summary>
    private async Task<(List<CreditNoteDraftAttachmentDto> Files, bool Unavailable, string? Message)?> TryReadAttachmentsAsync(
        int code,
        SAPCreditNote? draft,
        CancellationToken cancellationToken)
    {
        if (draft?.AttachmentEntry is not int attachmentEntry || attachmentEntry <= 0)
        {
            return null;
        }

        try
        {
            var attachment = await sap.GetAttachmentAsync(attachmentEntry, cancellationToken);
            var files = attachment?.Attachments2_Lines?
                .OrderBy(line => line.LineNum)
                .Select(line => CreditNoteDraftAttachments.ToDto(code, line))
                .ToList() ?? [];
            return (files, false, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read attachment {AttachmentEntry} for approval request {Code}", attachmentEntry, code);
            return ([], true, exception is SapRequestRejectedException rejected ? rejected.SapMessage : exception.Message);
        }
    }

    private async Task<List<CreditNoteApprovalDecisionLineDto>> BuildDecisionsAsync(
        SAPApprovalRequest request,
        CancellationToken cancellationToken)
    {
        var lines = new List<CreditNoteApprovalDecisionLineDto>();
        foreach (var line in request.ApprovalRequestLines ?? [])
        {
            var user = line.UserID is int userId
                ? await TryLookupAsync(() => lookups.GetUserAsync(userId, cancellationToken), $"SAP user {userId}")
                : null;
            var stage = line.StageCode is int stageCode
                ? await TryLookupAsync(() => lookups.GetStageAsync(stageCode, cancellationToken), $"approval stage {stageCode}")
                : null;

            lines.Add(new CreditNoteApprovalDecisionLineDto
            {
                StageCode = line.StageCode,
                StageName = stage?.Name,
                UserId = line.UserID,
                UserCode = user?.UserCode,
                UserName = user?.UserName,
                Status = SapApprovalDecisions.ToDisplay(line.Status),
                Remarks = line.Remarks,
                DecidedDate = CreditNoteApprovalProjection.ParseSapDate(line.UpdateDate),
                DecidedTime = line.UpdateTime
            });
        }

        return lines;
    }

    private async Task<CreditNoteApprovalStageDto?> BuildStageAsync(
        SAPApprovalRequest request,
        SAPApprovalStage? stage,
        SAPUser? serviceApprover,
        bool alreadyDecided,
        CancellationToken cancellationToken)
    {
        if (request.CurrentStage is null)
        {
            return null;
        }

        var approverCodes = new List<string>();
        foreach (var approver in stage?.ApprovalStageApprovers ?? [])
        {
            if (approver.UserID is not int userId)
            {
                continue;
            }

            var user = await TryLookupAsync(() => lookups.GetUserAsync(userId, cancellationToken), $"SAP user {userId}");
            approverCodes.Add(user?.UserCode ?? $"#{userId}");
        }

        return new CreditNoteApprovalStageDto
        {
            Code = request.CurrentStage,
            Name = stage?.Name,
            ApproversRequired = stage?.NoOfApproversRequired,
            ApproverUserCodes = approverCodes,
            ServiceApproverUserCode = lookups.ServiceApproverUserCode,
            ServiceApproverListed = CreditNoteApprovalProjection.ServiceApproverListed(stage, serviceApprover),
            ServiceApproverAlreadyDecided = alreadyDecided
        };
    }

    /// <summary>
    /// The credit note that already credits this draft, or null. A failed read leaves the drawer
    /// unflagged rather than unreadable; the approve and add handlers check again and refuse.
    /// </summary>
    private async Task<SAPCreditNote?> TryFindAlreadyCreditedAsync(
        SAPApprovalRequest request,
        SAPCreditNote? draft,
        CancellationToken cancellationToken)
    {
        if (draft is null || !CreditNoteAlreadyCredited.AppliesTo(request) || CreditNoteAlreadyCredited.KeyOf(draft) is null)
        {
            return null;
        }

        try
        {
            var matched = await CreditNoteAlreadyCredited.FindAsync(sap, [draft], cancellationToken);
            return matched.GetValueOrDefault(draft.DocEntry);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not check whether draft {DraftEntry} was already credited; the detail shows it unflagged", draft.DocEntry);
            return null;
        }
    }

    /// <summary>
    /// What is left on the invoice the open draft reverses, weighed as the add weighs it, so an over-credit
    /// is seen while the request is still being decided rather than only when Add is pressed. A draft can
    /// go over while it waits: another credit note against the same invoice, added after it was raised,
    /// takes what it would have used. A failed read leaves the drawer saying so; the add checks again.
    /// </summary>
    private async Task<(CreditNoteApprovalInvoiceRoomDto? Room, string? Message)> TryReadInvoiceRoomAsync(
        SAPApprovalRequest request,
        SAPCreditNote? draft,
        CancellationToken cancellationToken)
    {
        if (draft is null || !CreditNoteApprovalProjection.IsOpen(draft))
        {
            return (null, null);
        }

        try
        {
            var room = await CreditNoteInvoiceRoom.ReadAsync(sap, platformCreditStanding, draft, logger, cancellationToken);
            return room is null
                ? (null, null)
                : (new CreditNoteApprovalInvoiceRoomDto
                {
                    InvoiceDocEntry = room.Invoice.DocEntry,
                    InvoiceDocNum = room.Invoice.DocNum,
                    Currency = room.Currency,
                    InvoiceTotal = room.InvoiceTotal,
                    AlreadyCredited = room.AlreadyCredited,
                    CreditedOnPlatform = room.CreditedOnPlatform,
                    Left = room.Left,
                    DraftTotal = CreditNoteInvoiceRoom.AmountOf(draft),
                    Credits = CreditNoteInvoiceRoom.CreditLabels(room).ToList(),
                    PlatformOrigin = room.Platform?.Origin,
                    PlatformNote = room.PlatformNote,
                    NamedOverCopiedLines = room.NamedOverCopiedLines,
                    Exceeds = !room.Admits(draft),
                    Summary = CreditNoteInvoiceRoom.Standing(room)
                }, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read what is left on the invoice behind draft {DraftEntry} for approval request {Code}", draft.DocEntry, request.Code);
            return (null, "What is left to credit on the invoice could not be read from SAP. Adding checks it again.");
        }
    }

    private async Task<T?> TryLookupAsync<T>(Func<Task<T?>> lookup, string what) where T : class
    {
        try
        {
            return await lookup();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read {What} from SAP; the approval detail shows the code instead", what);
            return null;
        }
    }
}
