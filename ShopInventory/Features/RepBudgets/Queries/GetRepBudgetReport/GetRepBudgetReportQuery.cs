using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;

namespace ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

/// <summary>The budget report for the month to <paramref name="AsOf"/>.</summary>
/// <param name="OnlyRepUserId">Only this rep's chains, for a rep reading their own; every chain when null.</param>
public sealed record GetRepBudgetReportQuery(DateTime AsOf, Guid? OnlyRepUserId = null) : IRequest<ErrorOr<RepBudgetReport>>;

/// <summary>
/// Reads the month's chains, stores and budgets, and SAP's invoices less credit notes for the month to
/// date, the day itself and the month before, and works the report out from them.
/// </summary>
/// <remarks>
/// A store is in the report when it is on its chain's list, or when it was dropped from the list but still
/// has a budget for the month, so a month's figures never lose a budget that was set. A retired chain is in
/// no report.
/// </remarks>
public sealed class GetRepBudgetReportHandler(
    ApplicationDbContext db,
    IRepBudgetSales sales,
    ILogger<GetRepBudgetReportHandler> logger,
    TimeProvider? clock = null)
    : IRequestHandler<GetRepBudgetReportQuery, ErrorOr<RepBudgetReport>>
{
    public static readonly DateTime EarliestDay = new(2020, 1, 1);
    public static readonly DateTime LatestDay = new(2100, 12, 31);

    public async Task<ErrorOr<RepBudgetReport>> Handle(GetRepBudgetReportQuery request, CancellationToken cancellationToken)
    {
        var day = request.AsOf.Date;
        if (day < EarliestDay || day > LatestDay)
        {
            return Errors.RepBudgets.DayOutOfRange;
        }

        var month = new DateTime(day.Year, day.Month, 1);
        var chains = await ChainsAsync(db, month, request.OnlyRepUserId, cancellationToken);
        var reps = await RepsAsync(db, chains.Select(chain => chain.RepUserId), cancellationToken);

        IReadOnlyDictionary<string, RepBudgetCustomerSales> toDate, onDay, lastMonth;
        try
        {
            toDate = await sales.SalesAsync(month, day, cancellationToken);
            onDay = await sales.SalesAsync(day, day, cancellationToken);
            lastMonth = await sales.SalesAsync(month.AddMonths(-1), month.AddDays(-1), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning("Rep budget report for {AsOf:yyyy-MM-dd} gave up on SAP: {Reason}", day, ex.Message);
            return Errors.RepBudgets.SapNotAnswering;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Rep budget report for {AsOf:yyyy-MM-dd} could not read SAP", day);
            return Errors.RepBudgets.SapFailed(ex.Message);
        }

        return RepBudgetReportBuilder.Build(
            day, chains, reps, toDate, onDay, lastMonth, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
    }

    internal static async Task<List<RepBudgetChainFact>> ChainsAsync(
        ApplicationDbContext db, DateTime month, Guid? onlyRep, CancellationToken cancellationToken)
    {
        var chains = await db.RepBudgetChains
            .AsNoTracking()
            .Where(chain => chain.IsActive && (onlyRep == null || chain.RepUserId == onlyRep))
            .Select(chain => new
            {
                chain.Id,
                chain.Name,
                chain.SortOrder,
                chain.RepUserId,
                Stores = chain.Stores
                    .Select(store => new
                    {
                        store.Id,
                        store.Label,
                        store.CardCode,
                        store.SortOrder,
                        store.IsActive,
                        Budget = store.Budgets.Where(budget => budget.Month == month).Select(budget => (decimal?)budget.Budget).FirstOrDefault()
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        return chains
            .Select(chain => new RepBudgetChainFact(
                chain.Id,
                chain.Name,
                chain.SortOrder,
                chain.RepUserId,
                chain.Stores
                    .Where(store => store.IsActive || store.Budget is not null)
                    .Select(store => new RepBudgetStoreFact(store.Id, store.Label, store.CardCode, store.SortOrder, store.Budget))
                    .ToList()))
            .ToList();
    }

    internal static async Task<Dictionary<Guid, RepBudgetRepFact>> RepsAsync(
        ApplicationDbContext db, IEnumerable<Guid?> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var users = await db.Users
            .AsNoTracking()
            .Where(user => ids.Contains(user.Id))
            .Select(user => new { user.Id, user.Username, user.FirstName, user.LastName, user.Email, user.IsActive })
            .ToListAsync(cancellationToken);

        return users.ToDictionary(
            user => user.Id,
            user => new RepBudgetRepFact(
                user.Id,
                RepBudgetNames.Of(user.FirstName, user.LastName, user.Username),
                user.IsActive && !string.IsNullOrWhiteSpace(user.Email) ? user.Email.Trim() : null));
    }
}

/// <summary>How a rep is named on the report and in the setup.</summary>
internal static class RepBudgetNames
{
    public static string Of(string? firstName, string? lastName, string username)
    {
        var name = $"{firstName} {lastName}".Trim();
        return name.Length > 0 ? name : username;
    }
}
