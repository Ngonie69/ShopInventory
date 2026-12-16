namespace ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;

/// <summary>
/// Every key-account store against its month's budget, chain by chain and rep by rep, to the day asked
/// for — the monthly budget workbooks' "Dec Budget", "Dec Actual to 14/12", "Cum Budget" and "Var to
/// Budget", worked out from SAP.
/// </summary>
/// <remarks><list type="table">
/// <item><term>Money</term><description>US dollars before VAT: each store's SAP AR invoices less its AR credit notes, on their posting dates.</description></item>
/// <item><term>DaysElapsed</term><description>The days of the month to <c>AsOf</c>, the day included. The budget to date is the month's budget over the days in the month times these, as the workbooks work their "Cum Budget" out.</description></item>
/// <item><term>Reps</term><description>Each rep with a chain, in name order, then "Unassigned" for chains with no rep.</description></item>
/// <item><term>PreviousMonth</term><description>The month before, whose whole actual each store carries, for setting the next budget.</description></item>
/// <item><term>IsFinal</term><description>True when <c>AsOf</c> is the month's last day.</description></item>
/// </list></remarks>
public sealed record RepBudgetReport(
    DateTime Month,
    DateTime AsOf,
    int DaysInMonth,
    int DaysElapsed,
    int DaysRemaining,
    bool IsFinal,
    DateTime PreviousMonth,
    List<RepBudgetRepRow> Reps,
    RepBudgetFigures Total,
    int StoresWithoutCustomer,
    DateTime GeneratedAtUtc);

/// <summary>One rep and the chains they own, or the chains no rep owns.</summary>
/// <param name="UserId">The rep's user; none on the unassigned chains.</param>
/// <param name="Name">The rep's name, or "Unassigned".</param>
/// <param name="Email">Where the rep's own copy of the email goes; none when their account has no address.</param>
public sealed record RepBudgetRepRow(
    Guid? UserId,
    string Name,
    string? Email,
    List<RepBudgetChainRow> Chains,
    RepBudgetFigures Total);

/// <summary>One chain and its stores, in the chain's own order.</summary>
public sealed record RepBudgetChainRow(
    int Id,
    string Name,
    List<RepBudgetStoreRow> Stores,
    RepBudgetFigures Total);

/// <summary>One store: the SAP customer it is invoiced as, and its figures.</summary>
/// <param name="CardCode">The SAP customer; none until the store is matched to one, when its actual is nothing.</param>
public sealed record RepBudgetStoreRow(
    int Id,
    string Label,
    string? CardCode,
    RepBudgetFigures Figures);

/// <summary>A store's, a chain's, a rep's or everyone's figures. Budget-based figures are null without a budget.</summary>
/// <remarks><list type="table">
/// <item><term>BudgetToDate</term><description>The month's budget over the days in the month, times the days so far.</description></item>
/// <item><term>ActualToDate</term><description>Invoiced less credited, before VAT, from the 1st to <c>AsOf</c>.</description></item>
/// <item><term>ActualOnDay</term><description>The same on the <c>AsOf</c> day alone.</description></item>
/// <item><term>CreditedToDate</term><description>The credit notes in <c>ActualToDate</c>, before VAT, as a positive figure.</description></item>
/// <item><term>VarianceToDate</term><description>Actual to date less the budget to date: behind when negative.</description></item>
/// <item><term>VarianceToBudget</term><description>Actual to date less the whole month's budget: what is still to sell when negative.</description></item>
/// <item><term>RequiredPerDay</term><description>What is still to sell over the days left; nothing once the budget is met; null on the last day.</description></item>
/// <item><term>ProjectedMonth</term><description>Actual to date over the days so far, times the days in the month: where the month ends at this pace.</description></item>
/// <item><term>LastMonthActual</term><description>The whole previous month, invoiced less credited, before VAT.</description></item>
/// </list></remarks>
public sealed record RepBudgetFigures(
    decimal? Budget,
    decimal? BudgetToDate,
    decimal ActualToDate,
    decimal ActualOnDay,
    decimal CreditedToDate,
    decimal? VarianceToDate,
    decimal? PercentToDate,
    decimal? VarianceToBudget,
    decimal? PercentOfBudget,
    decimal? RequiredPerDay,
    decimal ProjectedMonth,
    decimal LastMonthActual);
