using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.RepBudgets.Commands.SaveRepBudgetChain;

namespace ShopInventory.Features.RepBudgets.Commands.ReadRepBudgetWorkbook;

/// <summary>
/// Reads a month's store budgets out of an uploaded budget workbook and matches each store to the chain's
/// stores and to SAP's customers. Nothing is saved: the result fills the budget grid, which saves it.
/// </summary>
/// <param name="ChainId">The chain the workbook is for; when null, the chain whose name the workbook's heading carries, if any.</param>
public sealed record ReadRepBudgetWorkbookCommand(byte[] Content, DateTime Month, int? ChainId) : IRequest<ErrorOr<RepBudgetWorkbookImport>>;

/// <summary>The body of <c>POST api/rep-budgets/workbook</c>: the file as base64.</summary>
public sealed record ReadRepBudgetWorkbookRequest(string? FileName, string? ContentBase64, DateTime Month, int? ChainId);

/// <summary>A budget workbook's stores, matched.</summary>
/// <param name="ChainId">The chain matched, when there is one.</param>
/// <param name="ChainName">The heading over the store names, which names a new chain.</param>
/// <param name="CustomersAvailable">False when SAP's customer list could not be read, so no customer was suggested.</param>
public sealed record RepBudgetWorkbookImport(
    string SheetName,
    int? ChainId,
    string ChainName,
    string BudgetHeading,
    string? ActualHeading,
    List<RepBudgetWorkbookRow> Rows,
    bool CustomersAvailable);

/// <summary>One store of the workbook.</summary>
/// <param name="StoreId">The chain's store of the same name, when it has one.</param>
/// <param name="CardCode">The store's customer: the chain's store's own, else the clear match among SAP's customers.</param>
/// <param name="Match"><c>store</c> when the customer is the chain's store's, <c>suggested</c> when it is SAP's clear match, <c>none</c> when there is neither.</param>
/// <param name="Candidates">The customers the store's name may be, best first.</param>
public sealed record RepBudgetWorkbookRow(
    int SheetRow,
    string Label,
    decimal? Budget,
    decimal? SheetActual,
    int? StoreId,
    string? CardCode,
    string? CardName,
    string Match,
    List<RepBudgetCustomerCandidate> Candidates);

public sealed class ReadRepBudgetWorkbookHandler(
    ApplicationDbContext db,
    IRepBudgetSales sales,
    ILogger<ReadRepBudgetWorkbookHandler> logger)
    : IRequestHandler<ReadRepBudgetWorkbookCommand, ErrorOr<RepBudgetWorkbookImport>>
{
    public const string MatchedStore = "store";
    public const string MatchedSuggested = "suggested";
    public const string MatchedNone = "none";

    public async Task<ErrorOr<RepBudgetWorkbookImport>> Handle(ReadRepBudgetWorkbookCommand request, CancellationToken cancellationToken)
    {
        if (request.Content.Length == 0)
        {
            return Errors.RepBudgets.WorkbookEmpty;
        }

        if (request.Content.Length > Errors.RepBudgets.MaximumWorkbookBytes)
        {
            return Errors.RepBudgets.WorkbookTooLarge;
        }

        using var stream = new MemoryStream(request.Content, writable: false);
        var read = RepBudgetWorkbookReader.Read(stream, request.Month);
        if (read.IsError)
        {
            return read.Errors;
        }

        var sheet = read.Value;
        var chains = await db.RepBudgetChains
            .AsNoTracking()
            .Select(chain => new
            {
                chain.Id,
                chain.Name,
                Stores = chain.Stores.Select(store => new { store.Id, store.Label, store.CardCode, store.IsActive }).ToList()
            })
            .ToListAsync(cancellationToken);

        var chain = request.ChainId is { } id
            ? chains.FirstOrDefault(candidate => candidate.Id == id)
            : chains.FirstOrDefault(candidate => SaveRepBudgetChainHandler.Normalise(candidate.Name) == SaveRepBudgetChainHandler.Normalise(sheet.ChainName));
        if (request.ChainId is { } missing && chain is null)
        {
            return Errors.RepBudgets.ChainNotFound(missing);
        }

        var stores = (chain?.Stores ?? [])
            .OrderByDescending(store => store.IsActive)
            .GroupBy(store => SaveRepBudgetChainHandler.Normalise(store.Label), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        IReadOnlyList<RepBudgetCustomer>? customers = null;
        try
        {
            customers = await sales.CustomersAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Budget workbook read without SAP's customer list: no customer is suggested");
        }

        var names = customers?.ToDictionary(customer => customer.CardCode, customer => customer.CardName, StringComparer.Ordinal);
        var chainName = chain?.Name ?? sheet.ChainName;

        var rows = sheet.Lines
            .Select(line =>
            {
                var store = stores.GetValueOrDefault(SaveRepBudgetChainHandler.Normalise(line.Label));
                var candidates = customers is null ? [] : RepBudgetCustomerMatcher.Candidates(line.Label, chainName, customers);
                if (store?.CardCode is { Length: > 0 } code)
                {
                    return new RepBudgetWorkbookRow(
                        line.SheetRow, line.Label, line.Budget, line.SheetActual, store.Id, code, names?.GetValueOrDefault(code), MatchedStore, candidates);
                }

                var suggestion = RepBudgetCustomerMatcher.Suggestion(candidates);
                return new RepBudgetWorkbookRow(
                    line.SheetRow,
                    line.Label,
                    line.Budget,
                    line.SheetActual,
                    store?.Id,
                    suggestion?.CardCode,
                    suggestion?.CardName,
                    suggestion is null ? MatchedNone : MatchedSuggested,
                    candidates);
            })
            .ToList();

        return new RepBudgetWorkbookImport(sheet.SheetName, chain?.Id, chainName, sheet.BudgetHeading, sheet.ActualHeading, rows, customers is not null);
    }
}
