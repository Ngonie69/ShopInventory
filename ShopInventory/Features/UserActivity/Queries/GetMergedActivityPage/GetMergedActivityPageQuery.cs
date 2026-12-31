using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.UserActivity.Queries.GetMergedActivityPage;

public sealed record GetMergedActivityPageQuery(
    UserActivityPageRequest Request
) : IRequest<ErrorOr<UserActivityPageDto>>;
