using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.Documents.Queries.GetAttachments;

public sealed class GetAttachmentsHandler(
    DocumentAttachmentAccessService accessService,
    IDocumentService documentService,
    ILogger<GetAttachmentsHandler> logger
) : IRequestHandler<GetAttachmentsQuery, ErrorOr<DocumentAttachmentListResponseDto>>
{
    public async Task<ErrorOr<DocumentAttachmentListResponseDto>> Handle(
        GetAttachmentsQuery query,
        CancellationToken cancellationToken)
    {
        // The list names files and people, so it is held to the same access as the document itself.
        var access = await accessService.AuthorizeEntityAccessAsync(
            query.EntityType, query.EntityId, isWriteOperation: false, cancellationToken);
        if (access.IsError)
        {
            return access.Errors;
        }

        try
        {
            var result = await documentService.GetAttachmentsAsync(query.EntityType, query.EntityId, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting attachments for {EntityType}/{EntityId}", query.EntityType, query.EntityId);
            return Errors.Document.GenerationFailed(ex.Message);
        }
    }
}
