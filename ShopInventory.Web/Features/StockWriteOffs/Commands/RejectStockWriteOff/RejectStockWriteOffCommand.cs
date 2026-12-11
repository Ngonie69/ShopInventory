using ErrorOr;
using MediatR;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Features.StockWriteOffs.Commands.RejectStockWriteOff;

/// <summary>Turns a till request (or a failed post) down. Nothing is written off.</summary>
public sealed record RejectStockWriteOffCommand(int WriteOffId, string Remarks)
    : IRequest<ErrorOr<StockWriteOffResult>>;
