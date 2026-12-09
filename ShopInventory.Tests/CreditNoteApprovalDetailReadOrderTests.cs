using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Features.CreditNoteApprovals.Queries.GetCreditNoteApproval;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Opening a credit note approval. The drawer's reads were a chain: the request, the draft, then the
/// invoice room (the invoice, the customer's credit notes since it, the invoices they name), and only
/// after all that the draft's attachment list. The attachment list needs only the draft, so it no longer
/// waits for the invoice room.
/// </summary>
public sealed class CreditNoteApprovalDetailReadOrderTests
{
    private const int Code = 3110;
    private const int DraftEntry = 801;
    private const int AttachmentEntry = 55;

    /// <summary>
    /// The invoice room's first read holds until the attachment list has been asked for. Read in a chain,
    /// it would wait out its timeout and the drawer would say the room could not be read.
    /// </summary>
    [Fact]
    public async Task The_attachment_list_is_read_while_the_invoice_room_is_still_being_read()
    {
        var attachmentAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetApprovalRequestAsync) => Task.FromResult<SAPApprovalRequest?>(Request()),
            nameof(ISAPServiceLayerClient.GetCreditNoteDraftAsync) => Task.FromResult<SAPCreditNote?>(Draft()),
            nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerTotalsAsync) => Task.FromResult(new List<SAPCreditNote>()),
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync) => InvoicesOnceAttachmentAsked(attachmentAsked.Task),
            nameof(ISAPServiceLayerClient.GetAttachmentAsync) => Attachment(attachmentAsked),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        });

        var handler = new GetCreditNoteApprovalHandler(
            sap,
            new FakeSapApprovalLookups(),
            FixedStageScope.EveryStage,
            StubProxy.Unused<IPlatformCreditStanding>(),
            Options.Create(new SAPSettings { Enabled = true }),
            NullLogger<GetCreditNoteApprovalHandler>.Instance);

        var result = await handler.Handle(new GetCreditNoteApprovalQuery(Code), CancellationToken.None);

        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : string.Empty);
        Assert.Null(result.Value.InvoiceRoomMessage);
        Assert.False(result.Value.AttachmentsUnavailable);
        Assert.Equal("signed-return.pdf", Assert.Single(result.Value.Attachments).FileName);
    }

    /// <summary>A failed attachment read still leaves the rest of the drawer good, and says so.</summary>
    [Fact]
    public async Task A_failed_attachment_read_marks_the_files_unavailable_and_keeps_the_rest()
    {
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, args) => method.Name switch
        {
            nameof(ISAPServiceLayerClient.GetApprovalRequestAsync) => Task.FromResult<SAPApprovalRequest?>(Request()),
            nameof(ISAPServiceLayerClient.GetCreditNoteDraftAsync) => Task.FromResult<SAPCreditNote?>(Draft()),
            nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerTotalsAsync) => Task.FromResult(new List<SAPCreditNote>()),
            nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync) => Task.FromResult(new List<Invoice>()),
            nameof(ISAPServiceLayerClient.GetAttachmentAsync) => Task.FromException<SAPAttachment?>(new HttpRequestException("Service Layer is not answering")),
            _ => throw new InvalidOperationException($"{method.Name} was not expected.")
        });

        var handler = new GetCreditNoteApprovalHandler(
            sap,
            new FakeSapApprovalLookups(),
            FixedStageScope.EveryStage,
            StubProxy.Unused<IPlatformCreditStanding>(),
            Options.Create(new SAPSettings { Enabled = true }),
            NullLogger<GetCreditNoteApprovalHandler>.Instance);

        var result = await handler.Handle(new GetCreditNoteApprovalQuery(Code), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(result.Value.AttachmentsUnavailable);
        Assert.Equal("Service Layer is not answering", result.Value.AttachmentsMessage);
        Assert.Empty(result.Value.Attachments);
        Assert.Equal(DraftEntry, result.Value.Request.DraftEntry);
    }

    private static async Task<List<Invoice>> InvoicesOnceAttachmentAsked(Task attachmentAsked)
    {
        await attachmentAsked.WaitAsync(TimeSpan.FromSeconds(5));
        return [];
    }

    private static Task<SAPAttachment?> Attachment(TaskCompletionSource asked)
    {
        asked.TrySetResult();
        return Task.FromResult<SAPAttachment?>(new SAPAttachment
        {
            Attachments2_Lines = [new SAPAttachmentLine { LineNum = 1, FileName = "signed-return", FileExtension = "pdf" }]
        });
    }

    private static SAPApprovalRequest Request() => new()
    {
        Code = Code,
        ObjectType = SapObjectTypes.CreditNote,
        Status = SapApprovalRequestStatuses.Pending,
        DraftEntry = DraftEntry,
        CreationDate = "2026-08-15T00:00:00Z"
    };

    private static SAPCreditNote Draft() => new()
    {
        DocEntry = DraftEntry,
        DocNum = 60801,
        CardCode = "C00477",
        NumAtCard = "800123",
        DocTotal = 412.65m,
        CreationDate = "2026-08-15T00:00:00Z",
        DocumentStatus = SapDocumentStatuses.Open,
        Cancelled = SapYesNo.No,
        AuthorizationStatus = SapDocumentAuthorizationStatuses.Pending,
        DocObjectCode = SapDocObjectCodes.CreditNotes,
        AttachmentEntry = AttachmentEntry
    };
}
