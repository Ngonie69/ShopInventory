using ErrorOr;
using MediatR;
using ShopInventory.DTOs;

namespace ShopInventory.Features.UserActivity.Queries.GetActivityFigures;

public sealed record GetActivityFiguresQuery(
    UserActivityFiguresRequest Request
) : IRequest<ErrorOr<UserActivityFiguresDto>>;
