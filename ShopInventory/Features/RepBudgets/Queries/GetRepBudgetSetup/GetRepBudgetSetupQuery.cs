using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

namespace ShopInventory.Features.RepBudgets.Queries.GetRepBudgetSetup;

/// <summary>Every chain, its stores and their budgets for <paramref name="Month"/>, with the users who can own a chain.</summary>
public sealed record GetRepBudgetSetupQuery(DateTime Month) : IRequest<ErrorOr<RepBudgetSetup>>;

/// <summary>The budget grid: every chain with its stores, the month's budgets and the month before's.</summary>
/// <param name="CustomersAvailable">False when SAP's customer list could not be read, so no store shows its customer's name.</param>
public sealed record RepBudgetSetup(
    DateTime Month,
    int DaysInMonth,
    List<RepBudgetSetupChain> Chains,
    List<RepBudgetRepOption> Reps,
    bool CustomersAvailable);

/// <param name="RepUserId">The rep who owns the chain; none while it is unassigned.</param>
/// <param name="IsActive">False for a retired chain, which is in no report.</param>
public sealed record RepBudgetSetupChain(
    int Id,
    string Name,
    Guid? RepUserId,
    string? RepName,
    int SortOrder,
    bool IsActive,
    List<RepBudgetSetupStore> Stores,
    string? UpdatedByName,
    DateTime? UpdatedAtUtc);

/// <param name="CardName">The SAP customer's name, when SAP's customer list could be read and holds the code.</param>
/// <param name="Budget">The month's budget, before VAT; none when it has none.</param>
/// <param name="PreviousBudget">The month before's budget, for carrying a budget forward.</param>
public sealed record RepBudgetSetupStore(
    int Id,
    string Label,
    string? CardCode,
    string? CardName,
    int SortOrder,
    bool IsActive,
    decimal? Budget,
    decimal? PreviousBudget);

/// <summary>A user who can own a chain.</summary>
public sealed record RepBudgetRepOption(Guid UserId, string Name, string Role, string? Email);

public sealed class GetRepBudgetSetupHandler(
    ApplicationDbContext db,
    IRepBudgetSales sales,
    ILogger<GetRepBudgetSetupHandler> logger)
    : IRequestHandler<GetRepBudgetSetupQuery, ErrorOr<RepBudgetSetup>>
{
    /// <summary>The roles whose users can own a chain.</summary>
    public static readonly string[] RepRoles = ["SalesRep", "Sales", "Manager"];

    public async Task<ErrorOr<RepBudgetSetup>> Handle(GetRepBudgetSetupQuery request, CancellationToken cancellationToken)
    {
        if (request.Month < GetRepBudgetReportHandler.EarliestDay || request.Month > GetRepBudgetReportHandler.LatestDay)
        {
            return Errors.RepBudgets.DayOutOfRange;
        }

        var month = new DateTime(request.Month.Year, request.Month.Month, 1);
        IReadOnlyDictionary<string, string>? names = null;
        try
        {
            names = (await sales.CustomersAsync(cancellationToken))
                .ToDictionary(customer => customer.CardCode, customer => customer.CardName, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Rep budget setup could not read SAP's customer list; showing codes only");
        }

        return await LoadAsync(db, month, names, cancellationToken);
    }

    internal static async Task<RepBudgetSetup> LoadAsync(
        ApplicationDbContext db, DateTime month, IReadOnlyDictionary<string, string>? customerNames, CancellationToken cancellationToken)
    {
        var previous = month.AddMonths(-1);
        var chains = await db.RepBudgetChains
            .AsNoTracking()
            .Select(chain => new
            {
                chain.Id,
                chain.Name,
                chain.RepUserId,
                chain.SortOrder,
                chain.IsActive,
                chain.UpdatedByName,
                chain.UpdatedAt,
                Stores = chain.Stores
                    .Select(store => new
                    {
                        store.Id,
                        store.Label,
                        store.CardCode,
                        store.SortOrder,
                        store.IsActive,
                        Budget = store.Budgets.Where(budget => budget.Month == month).Select(budget => (decimal?)budget.Budget).FirstOrDefault(),
                        PreviousBudget = store.Budgets.Where(budget => budget.Month == previous).Select(budget => (decimal?)budget.Budget).FirstOrDefault()
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        var reps = await RepOptionsAsync(db, chains.Select(chain => chain.RepUserId), cancellationToken);
        var repNames = reps.ToDictionary(rep => rep.UserId, rep => rep.Name);

        return new RepBudgetSetup(
            month,
            DateTime.DaysInMonth(month.Year, month.Month),
            chains
                .OrderBy(chain => !chain.IsActive)
                .ThenBy(chain => chain.SortOrder)
                .ThenBy(chain => chain.Name, StringComparer.OrdinalIgnoreCase)
                .Select(chain => new RepBudgetSetupChain(
                    chain.Id,
                    chain.Name,
                    chain.RepUserId,
                    chain.RepUserId is { } rep ? repNames.GetValueOrDefault(rep) : null,
                    chain.SortOrder,
                    chain.IsActive,
                    chain.Stores
                        .Where(store => store.IsActive || store.Budget is not null)
                        .OrderBy(store => store.SortOrder)
                        .ThenBy(store => store.Label, StringComparer.OrdinalIgnoreCase)
                        .Select(store => new RepBudgetSetupStore(
                            store.Id,
                            store.Label,
                            store.CardCode,
                            store.CardCode is { } code ? customerNames?.GetValueOrDefault(code) : null,
                            store.SortOrder,
                            store.IsActive,
                            store.Budget,
                            store.PreviousBudget))
                        .ToList(),
                    chain.UpdatedByName,
                    chain.UpdatedAt))
                .ToList(),
            reps.Where(rep => rep.Role.Length > 0).ToList(),
            customerNames is not null);
    }

    /// <summary>
    /// Every active user in one of <see cref="RepRoles"/>, and any chain's present owner even if they no longer
    /// are, so the grid can still name them. The latter come back with an empty role.
    /// </summary>
    private static async Task<List<RepBudgetRepOption>> RepOptionsAsync(
        ApplicationDbContext db, IEnumerable<Guid?> owners, CancellationToken cancellationToken)
    {
        var ownerIds = owners.OfType<Guid>().Distinct().ToList();
        var users = await db.Users
            .AsNoTracking()
            .Where(user => user.IsActive || ownerIds.Contains(user.Id))
            .Select(user => new { user.Id, user.Username, user.FirstName, user.LastName, user.Email, user.Role, user.AdditionalRoles, user.IsActive })
            .ToListAsync(cancellationToken);

        return users
            .Select(user =>
            {
                var roles = new[] { user.Role }.Concat(Models.User.ParseAdditionalRoles(user.AdditionalRoles));
                var role = user.IsActive ? RepRoles.FirstOrDefault(candidate => roles.Contains(candidate, StringComparer.OrdinalIgnoreCase)) : null;
                return new RepBudgetRepOption(user.Id, RepBudgetNames.Of(user.FirstName, user.LastName, user.Username), role ?? string.Empty, user.Email);
            })
            .Where(user => user.Role.Length > 0 || ownerIds.Contains(user.UserId))
            .OrderBy(user => user.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
