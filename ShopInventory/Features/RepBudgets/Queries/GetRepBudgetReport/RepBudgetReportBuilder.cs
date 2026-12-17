namespace ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

/// <summary>A chain as the report reads it: its rep and its stores in order.</summary>
public sealed record RepBudgetChainFact(int Id, string Name, int SortOrder, Guid? RepUserId, List<RepBudgetStoreFact> Stores);

/// <summary>A store, its SAP customer and its budget for the month, if it has one.</summary>
public sealed record RepBudgetStoreFact(int Id, string Label, string? CardCode, int SortOrder, decimal? Budget);

/// <summary>A rep's name and address.</summary>
public sealed record RepBudgetRepFact(Guid UserId, string Name, string? Email);

/// <summary>Works the rep budget report out from the chains, their budgets and SAP's sales.</summary>
public static class RepBudgetReportBuilder
{
    public const string UnassignedName = "Unassigned";

    public static RepBudgetReport Build(
        DateTime asOf,
        IReadOnlyList<RepBudgetChainFact> chains,
        IReadOnlyDictionary<Guid, RepBudgetRepFact> reps,
        IReadOnlyDictionary<string, RepBudgetCustomerSales> monthToDate,
        IReadOnlyDictionary<string, RepBudgetCustomerSales> onDay,
        IReadOnlyDictionary<string, RepBudgetCustomerSales> lastMonth,
        DateTime generatedAtUtc)
    {
        var day = asOf.Date;
        var month = new DateTime(day.Year, day.Month, 1);
        var daysInMonth = DateTime.DaysInMonth(day.Year, day.Month);
        var elapsed = day.Day;
        var remaining = daysInMonth - elapsed;

        RepBudgetFigures Store(RepBudgetStoreFact store)
        {
            var code = store.CardCode is { Length: > 0 } c ? RepBudgetSales.Key(c) : null;
            var toDate = code is null ? null : monthToDate.GetValueOrDefault(code);
            return Figures(
                store.Budget,
                toDate?.Net ?? 0m,
                code is null ? 0m : onDay.GetValueOrDefault(code)?.Net ?? 0m,
                toDate?.Credited ?? 0m,
                code is null ? 0m : lastMonth.GetValueOrDefault(code)?.Net ?? 0m,
                daysInMonth, elapsed, remaining);
        }

        var chainRows = chains
            .OrderBy(chain => chain.SortOrder).ThenBy(chain => chain.Name, StringComparer.OrdinalIgnoreCase)
            .Select(chain =>
            {
                var stores = chain.Stores
                    .OrderBy(store => store.SortOrder).ThenBy(store => store.Label, StringComparer.OrdinalIgnoreCase)
                    .Select(store => new RepBudgetStoreRow(store.Id, store.Label, store.CardCode, Store(store)))
                    .ToList();
                return (chain.RepUserId, Row: new RepBudgetChainRow(chain.Id, chain.Name, stores, Sum(stores.Select(store => store.Figures), daysInMonth, elapsed, remaining)));
            })
            .ToList();

        var repRows = chainRows
            .GroupBy(chain => chain.RepUserId is { } id && reps.ContainsKey(id) ? id : (Guid?)null)
            .Select(group =>
            {
                var rep = group.Key is { } id ? reps[id] : null;
                var owned = group.Select(chain => chain.Row).ToList();
                return new RepBudgetRepRow(
                    rep?.UserId,
                    rep?.Name ?? UnassignedName,
                    rep?.Email,
                    owned,
                    Sum(owned.Select(chain => chain.Total), daysInMonth, elapsed, remaining));
            })
            .OrderBy(rep => rep.UserId is null)
            .ThenBy(rep => rep.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new RepBudgetReport(
            month,
            day,
            daysInMonth,
            elapsed,
            remaining,
            remaining == 0,
            month.AddMonths(-1),
            repRows,
            Sum(repRows.Select(rep => rep.Total), daysInMonth, elapsed, remaining),
            chainRows.Sum(chain => chain.Row.Stores.Count(store => string.IsNullOrWhiteSpace(store.CardCode))),
            generatedAtUtc);
    }

    /// <summary>Figures added up: the budgets that are set, and every actual.</summary>
    internal static RepBudgetFigures Sum(IEnumerable<RepBudgetFigures> parts, int daysInMonth, int elapsed, int remaining)
    {
        var list = parts.ToList();
        var budgets = list.Where(part => part.Budget is not null).ToList();
        return Figures(
            budgets.Count == 0 ? null : budgets.Sum(part => part.Budget!.Value),
            list.Sum(part => part.ActualToDate),
            list.Sum(part => part.ActualOnDay),
            list.Sum(part => part.CreditedToDate),
            list.Sum(part => part.LastMonthActual),
            daysInMonth, elapsed, remaining);
    }

    internal static RepBudgetFigures Figures(
        decimal? budget, decimal actual, decimal onDay, decimal credited, decimal lastMonth, int daysInMonth, int elapsed, int remaining)
    {
        decimal? toDate = budget is { } b ? Round(b / daysInMonth * elapsed) : null;
        decimal? required = budget is { } whole && remaining > 0 ? Round(Math.Max(0m, whole - actual) / remaining) : null;

        return new RepBudgetFigures(
            budget,
            toDate,
            Round(actual),
            Round(onDay),
            Round(credited),
            toDate is { } due ? Round(actual - due) : null,
            Percent(actual, toDate),
            budget is { } month ? Round(actual - month) : null,
            Percent(actual, budget),
            required,
            elapsed > 0 ? Round(actual / elapsed * daysInMonth) : 0m,
            Round(lastMonth));
    }

    private static decimal? Percent(decimal actual, decimal? of) =>
        of is { } basis && basis > 0 ? Math.Round(actual / basis * 100m, 1, MidpointRounding.AwayFromZero) : null;

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
