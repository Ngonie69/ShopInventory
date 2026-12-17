using System.Text.RegularExpressions;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetSetup;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.RepBudgets.Commands.SaveRepBudgetChain;

/// <summary>
/// Creates a chain, or changes one, and replaces its store list and its budgets for <paramref name="Month"/>.
/// </summary>
/// <remarks>
/// The stores are listed in the order they are reported in. A store the chain had that is not listed is
/// dropped from the list but keeps its past budgets; one listed without a budget has none for the month.
/// Other months' budgets are never touched.
/// </remarks>
/// <param name="ChainId">The chain to change; a new chain when null.</param>
/// <param name="RepUserId">The rep who owns the chain; none to leave it unassigned.</param>
/// <param name="IsActive">False retires the chain: it leaves the report and keeps its history.</param>
public sealed record SaveRepBudgetChainCommand(
    int? ChainId,
    string Name,
    Guid? RepUserId,
    int? SortOrder,
    bool IsActive,
    DateTime Month,
    List<RepBudgetStoreInput> Stores,
    string? ActingName) : IRequest<ErrorOr<RepBudgetSetup>>;

/// <param name="Id">The store to change; a new store when null.</param>
/// <param name="Label">The store as the budget workbook names it.</param>
/// <param name="CardCode">The SAP customer it is invoiced as; none until it is matched.</param>
/// <param name="Budget">The month's budget in dollars before VAT; none for no budget this month.</param>
public sealed record RepBudgetStoreInput(int? Id, string Label, string? CardCode, decimal? Budget);

/// <summary>The body of <c>PUT api/rep-budgets/chains</c>.</summary>
public sealed record SaveRepBudgetChainRequest(
    int? ChainId,
    string? Name,
    Guid? RepUserId,
    int? SortOrder,
    bool? IsActive,
    DateTime Month,
    List<RepBudgetStoreInput>? Stores);

public sealed class SaveRepBudgetChainHandler(
    ApplicationDbContext db,
    IRepBudgetSales sales,
    IAuditService auditService,
    ILogger<SaveRepBudgetChainHandler> logger)
    : IRequestHandler<SaveRepBudgetChainCommand, ErrorOr<RepBudgetSetup>>
{
    public async Task<ErrorOr<RepBudgetSetup>> Handle(SaveRepBudgetChainCommand request, CancellationToken cancellationToken)
    {
        var name = Tidy(request.Name);
        if (name.Length == 0)
        {
            return Errors.RepBudgets.ChainNameRequired;
        }

        var month = new DateTime(request.Month.Year, request.Month.Month, 1);
        var inputs = request.Stores
            .Select(store => store with { Label = Tidy(store.Label), CardCode = RepBudgetSales.Key(store.CardCode) is { Length: > 0 } code ? code : null })
            .ToList();
        if (Validate(inputs) is { } invalid)
        {
            return invalid;
        }

        if (await db.RepBudgetChains.AnyAsync(chain => chain.Name.ToLower() == name.ToLower() && chain.Id != request.ChainId, cancellationToken))
        {
            return Errors.RepBudgets.ChainNameTaken(name);
        }

        if (request.RepUserId is { } repId && !await db.Users.AnyAsync(user => user.Id == repId && user.IsActive, cancellationToken))
        {
            return Errors.RepBudgets.RepNotFound(repId);
        }

        RepBudgetChainEntity chain;
        if (request.ChainId is { } id)
        {
            var found = await db.RepBudgetChains
                .Include(candidate => candidate.Stores)
                .ThenInclude(store => store.Budgets.Where(budget => budget.Month == month))
                .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
            if (found is null)
            {
                return Errors.RepBudgets.ChainNotFound(id);
            }

            chain = found;
        }
        else
        {
            chain = new RepBudgetChainEntity
            {
                SortOrder = request.SortOrder ?? (await db.RepBudgetChains.MaxAsync(candidate => (int?)candidate.SortOrder, cancellationToken) ?? 0) + 1
            };
            db.RepBudgetChains.Add(chain);
        }

        if (inputs.FirstOrDefault(input => input.Id is { } storeId && chain.Stores.All(store => store.Id != storeId)) is { Id: { } stranger })
        {
            return Errors.RepBudgets.StoreNotInChain(stranger);
        }

        if (await CustomerTakenAsync(inputs, chain.Id, cancellationToken) is { } taken)
        {
            return taken;
        }

        var now = DateTime.UtcNow;
        chain.Name = name;
        chain.RepUserId = request.RepUserId;
        chain.SortOrder = request.SortOrder ?? chain.SortOrder;
        chain.IsActive = request.IsActive;
        chain.UpdatedByName = request.ActingName;
        chain.UpdatedAt = now;

        // A label can come back to a dropped store: a re-imported workbook lists it again.
        // Never a store another row names by its id: that row may have renamed it away from this label.
        var named = inputs.Select(input => input.Id).OfType<int>().ToHashSet();
        var byLabel = chain.Stores
            .Where(store => !named.Contains(store.Id))
            .GroupBy(store => Normalise(store.Label), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var listed = new HashSet<RepBudgetStoreEntity>();
        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            var store = input.Id is { } storeId
                ? chain.Stores.First(candidate => candidate.Id == storeId)
                : byLabel.GetValueOrDefault(Normalise(input.Label));
            if (store is null)
            {
                store = new RepBudgetStoreEntity { Chain = chain };
                chain.Stores.Add(store);
            }

            listed.Add(store);
            store.Label = input.Label;
            store.CardCode = input.CardCode;
            store.SortOrder = index + 1;
            store.IsActive = true;
            store.UpdatedAt = now;

            var budget = store.Budgets.FirstOrDefault(candidate => candidate.Month == month);
            if (input.Budget is { } amount)
            {
                if (budget is null)
                {
                    budget = new RepBudgetMonthEntity { Store = store, Month = month };
                    store.Budgets.Add(budget);
                }

                budget.Budget = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
                budget.UpdatedByName = request.ActingName;
                budget.UpdatedAt = now;
            }
            else if (budget is not null)
            {
                db.RepBudgetMonths.Remove(budget);
            }
        }

        foreach (var dropped in chain.Stores.Where(store => !listed.Contains(store)))
        {
            dropped.IsActive = false;
            dropped.UpdatedAt = now;
            foreach (var budget in dropped.Budgets.Where(budget => budget.Month == month).ToList())
            {
                db.RepBudgetMonths.Remove(budget);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(chain, month, inputs, request.ActingName);

        IReadOnlyDictionary<string, string>? names = null;
        try
        {
            names = (await sales.CustomersAsync(cancellationToken)).ToDictionary(customer => customer.CardCode, customer => customer.CardName, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Saved chain {Chain}; SAP's customer names could not be read back", chain.Name);
        }

        return await GetRepBudgetSetupHandler.LoadAsync(db, month, names, cancellationToken);
    }

    internal static Error? Validate(IReadOnlyList<RepBudgetStoreInput> stores)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var customers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var store in stores)
        {
            if (store.Label.Length == 0)
            {
                return Errors.RepBudgets.StoreLabelRequired;
            }

            if (!labels.Add(Normalise(store.Label)))
            {
                return Errors.RepBudgets.StoreRepeated(store.Label);
            }

            if (store.Budget is { } budget && (budget < 0 || budget > Errors.RepBudgets.MaximumMonthBudget))
            {
                return Errors.RepBudgets.BudgetOutOfRange(store.Label);
            }

            if (store.CardCode is { } code)
            {
                if (customers.TryGetValue(code, out var other))
                {
                    return Errors.RepBudgets.CustomerRepeated(code, other, store.Label);
                }

                customers[code] = store.Label;
            }
        }

        return null;
    }

    /// <summary>A customer already counted for a store of another chain, which would count its sales twice.</summary>
    private async Task<Error?> CustomerTakenAsync(IReadOnlyList<RepBudgetStoreInput> stores, int chainId, CancellationToken cancellationToken)
    {
        var codes = stores.Select(store => store.CardCode).OfType<string>().ToList();
        if (codes.Count == 0)
        {
            return null;
        }

        var taken = await db.RepBudgetStores
            .AsNoTracking()
            .Where(store => store.IsActive && store.Chain.IsActive && store.ChainId != chainId && store.CardCode != null && codes.Contains(store.CardCode))
            .Select(store => new { store.CardCode, store.Label, Chain = store.Chain.Name })
            .FirstOrDefaultAsync(cancellationToken);

        return taken is null
            ? null
            : Errors.RepBudgets.CustomerRepeated(
                taken.CardCode!,
                stores.First(store => store.CardCode == taken.CardCode).Label,
                $"{taken.Label} ({taken.Chain})");
    }

    private async Task AuditAsync(RepBudgetChainEntity chain, DateTime month, IReadOnlyList<RepBudgetStoreInput> stores, string? actingName)
    {
        try
        {
            var budgeted = stores.Where(store => store.Budget is not null).ToList();
            await auditService.LogAsync(
                AuditActions.SaveRepBudgetChain,
                "RepBudgetChain",
                chain.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"{chain.Name}: {stores.Count} stores, {budgeted.Count} budgeted for {month:MMMM yyyy} at {budgeted.Sum(store => store.Budget!.Value):N2}"
                    + (chain.IsActive ? string.Empty : "; chain retired")
                    + $", by {actingName ?? "an admin"}",
                true,
                null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the rep budget save for {Chain}", chain.Name);
        }
    }

    /// <summary>Spaces, non-breaking ones included, run together and trimmed: the workbooks pad their names.</summary>
    internal static string Tidy(string? text) =>
        Regex.Replace((text ?? string.Empty).Replace('\u00A0', ' '), @"\s+", " ").Trim();

    /// <summary>A name for matching: letters and digits only, lower-cased.</summary>
    internal static string Normalise(string? text) =>
        Regex.Replace(Tidy(text).ToLowerInvariant(), "[^a-z0-9]", string.Empty);
}
