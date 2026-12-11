using ErrorOr;
using MediatR;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.PostStockWriteOff;

/// <summary>Posts a till request (or a failed post) to SAP by id, on the date stored with it.</summary>
public sealed record PostStockWriteOffCommand(int WriteOffId, string? Remarks)
    : IRequest<ErrorOr<StockWriteOffResult>>;
