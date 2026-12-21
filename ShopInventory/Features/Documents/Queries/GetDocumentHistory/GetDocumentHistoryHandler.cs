using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Features.Documents.Queries.GetDocumentHistory;

public sealed class GetDocumentHistoryHandler(
    DocumentAttachmentAccessService accessService,
    IDocumentService documentService,
    ILogger<GetDocumentHistoryHandler> logger
) : IRequestHandler<GetDocumentHistoryQuery, ErrorOr<DocumentHistoryListResponseDto>>
{
    public async Task<ErrorOr<DocumentHistoryListResponseDto>> Handle(
        GetDocumentHistoryQuery query,
        CancellationToken cancellationToken)
    {
        // One document's history follows access to that document. Without a document named, this is every
        // document's history, which the access service leaves to administrators and managers.
        var access = string.IsNullOrWhiteSpace(query.DocumentType) || query.EntityId is null
            ? await accessService.AuthorizeEntityAccessAsync(
                "document history", 0, isWriteOperation: false, cancellationToken)
            : await accessService.AuthorizeEntityAccessAsync(
                query.DocumentType, query.EntityId.Value, isWriteOperation: false, cancellationToken);
        if (access.IsError)
        {
            return access.Errors;
        }

        try
        {
            var result = await documentService.GetDocumentHistoryAsync(
                query.DocumentType, query.EntityId, query.Page, query.PageSize, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting document history");
            return Errors.Document.GenerationFailed(ex.Message);
        }
    }
}
