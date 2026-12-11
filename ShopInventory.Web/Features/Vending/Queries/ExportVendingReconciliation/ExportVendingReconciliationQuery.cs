using ErrorOr;
using MediatR;

namespace ShopInventory.Web.Features.Vending.Queries.ExportVendingReconciliation;

/// <summary>
/// The Reconciliation workbook for a range, read fresh from the API. <paramref name="WarehouseCode"/>
/// narrows it to one depot or shop warehouse; <paramref name="ScopeLabel"/> is what the title calls that
/// choice. <paramref name="Source"/> is <c>vending</c> (the default) or <c>shop</c>, the page's switch.
/// </summary>
public sealed record ExportVendingReconciliationQuery(DateTime From, DateTime To, string? WarehouseCode, string ScopeLabel, string? Source = null)
    : IRequest<ErrorOr<ExportVendingReconciliationResult>>;
