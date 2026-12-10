using ErrorOr;
using MediatR;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

/// <summary>Whether tills may choose a sale's SAP posting date, as last saved from Settings.</summary>
/// <param name="CallerUserId">
/// The account asking. Its till's business partner decides <see cref="PostingDatePolicy.AllowCustomPostingDate"/>;
/// null answers for a caller that sells as nobody.
/// </param>
public sealed record GetPostingDatePolicyQuery(Guid? CallerUserId = null) : IRequest<ErrorOr<PostingDatePolicy>>;
