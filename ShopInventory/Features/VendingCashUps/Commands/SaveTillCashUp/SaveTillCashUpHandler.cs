using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.VendingCashUps.Commands.SaveVendingCashUp;

namespace ShopInventory.Features.VendingCashUps.Commands.SaveTillCashUp;

/// <summary>
/// Pins a till's count to its own drawer, then saves it the way the office saves one.
/// </summary>
/// <remarks>
/// Sent on through the mediator rather than saved here, so the count goes through the same validation,
/// revision check and approval rules as one keyed in the portal — and the save handler checks again
/// that a till counts only its own drawer, whichever way the count arrived.
/// </remarks>
public sealed class SaveTillCashUpHandler(ApplicationDbContext db, ISender sender)
    : IRequestHandler<SaveTillCashUpCommand, ErrorOr<VendingCashUpSheetDto>>
{
    public async Task<ErrorOr<VendingCashUpSheetDto>> Handle(
        SaveTillCashUpCommand command,
        CancellationToken cancellationToken)
    {
        if (command.CallerUserId is not { } callerId)
        {
            return Errors.VendingCashUp.SignedInUserRequired;
        }

        var till = await TillCashUpAccounts.LoadAsync(db, callerId, cancellationToken);
        if (till is null)
        {
            return Errors.VendingCashUp.SignedInUserRequired;
        }

        var drawer = TillCashUpAccounts.Resolve(till);
        if (drawer.IsError)
        {
            return drawer.Errors;
        }

        var warehouse = drawer.Value.WarehouseCode;

        if (command.CashierUserId is { } named && named != Guid.Empty && named != till.Id)
        {
            return Errors.VendingCashUp.NotYourDrawer("the count names another cashier.");
        }

        if (!string.IsNullOrWhiteSpace(command.WarehouseCode)
            && !string.Equals(VendingCashUpSheets.NormalizeWarehouse(command.WarehouseCode), warehouse, StringComparison.OrdinalIgnoreCase))
        {
            return Errors.VendingCashUp.NotYourDrawer(
                $"{command.WarehouseCode.Trim()} is not this till's warehouse ({warehouse}).");
        }

        return await sender.Send(
            new SaveVendingCashUpCommand(
                till.Id,
                warehouse,
                command.BusinessDate!.Value,
                command.ExpectedRevision,
                command.Currencies,
                command.Tenders,
                command.VarianceReason,
                command.Note,
                till.Id),
            cancellationToken);
    }
}
