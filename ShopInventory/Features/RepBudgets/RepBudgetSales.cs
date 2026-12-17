using Microsoft.Extensions.Caching.Memory;
using ShopInventory.Common.Sap;
using ShopInventory.Services;

namespace ShopInventory.Features.RepBudgets;

/// <summary>What one SAP customer was invoiced and credited over a range of days, before VAT.</summary>
/// <param name="CardCode">The business partner, upper-cased.</param>
/// <param name="Invoiced">AR invoice totals less their VAT.</param>
/// <param name="Credited">AR credit note totals less their VAT.</param>
public sealed record RepBudgetCustomerSales(string CardCode, decimal Invoiced, decimal Credited)
{
    /// <summary>Invoiced less credited: what the store's budget is measured against.</summary>
    public decimal Net => Invoiced - Credited;
}

/// <summary>One SAP customer, for matching a budget workbook's store names to accounts.</summary>
public sealed record RepBudgetCustomer(string CardCode, string CardName);

/// <summary>Reads the store actuals and the customer list from SAP.</summary>
public interface IRepBudgetSales
{
    /// <summary>Every customer invoiced or credited from <paramref name="from"/> to <paramref name="to"/>, both days included, by card code.</summary>
    Task<IReadOnlyDictionary<string, RepBudgetCustomerSales>> SalesAsync(DateTime from, DateTime to, CancellationToken cancellationToken);

    /// <summary>Every SAP customer's code and name.</summary>
    Task<IReadOnlyList<RepBudgetCustomer>> CustomersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The customer list if a read of it is still kept, else none. Never asks SAP, so a page that only wants
    /// the names to dress its stores does not wait on a read that can take minutes.
    /// </summary>
    IReadOnlyList<RepBudgetCustomer>? CachedCustomers();
}

/// <summary>
/// The store actuals: each customer's AR invoices less its AR credit notes over the days asked for, before
/// VAT, in the company currency (US dollars).
/// </summary>
/// <remarks>
/// <para>
/// A document counts on its posting date (<c>DocDate</c>). Its value before VAT is <c>DocTotal</c> less
/// <c>VatSum</c>, both in the company currency, so a header discount, freight and rounding are in it as SAP
/// booked them. The two come back as separate columns and are subtracted here, because the SQLQueries
/// validator rejects arithmetic between columns. A cancelled invoice and the credit note SAP raised to
/// cancel it are both read, so they net to nothing.
/// </para>
/// <para>
/// Every customer is read and the stores are picked out afterwards, because one parameter cannot carry an
/// <c>IN</c> list. That is one row per customer that traded in the range, a few pages at most. Readings are
/// kept for <see cref="SalesCacheDuration"/>, so reps opening the page together cost SAP one read.
/// </para>
/// </remarks>
public sealed class RepBudgetSales(ISAPServiceLayerClient sapClient, IMemoryCache cache) : IRepBudgetSales
{
    internal const string InvoicesQueryCode = "REPBUD_INV_NET";
    internal const string CreditNotesQueryCode = "REPBUD_RIN_NET";
    internal const string CustomersQueryCode = "REPBUD_CUSTOMERS";

    public static readonly TimeSpan SalesCacheDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan CustomersCacheDuration = TimeSpan.FromHours(1);

    private const string CustomersCacheKey = "rep-budget-customers";

    /// <summary>Static because this class is scoped and the cache it fills is not.</summary>
    private static readonly SemaphoreSlim CustomersGate = new(1, 1);

    /// <summary>The longest one read may take before the report says SAP is not answering.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromMinutes(2);

    internal static readonly string InvoicesSql = $"""
SELECT
    T0."CardCode" AS "CardCode",
    {SapSqlAmount.Sum("T0", "DocTotal", "DocTotal")},
    {SapSqlAmount.Sum("T0", "VatSum", "VatSum")}
FROM OINV T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."CardCode"
ORDER BY T0."CardCode"
""";

    internal static readonly string CreditNotesSql = $"""
SELECT
    T0."CardCode" AS "CardCode",
    {SapSqlAmount.Sum("T0", "DocTotal", "DocTotal")},
    {SapSqlAmount.Sum("T0", "VatSum", "VatSum")}
FROM ORIN T0
WHERE T0."DocDate" >= :fromDate
  AND T0."DocDate" <= :toDate
GROUP BY T0."CardCode"
ORDER BY T0."CardCode"
""";

    internal const string CustomersSql = """
SELECT
    T0."CardCode" AS "CardCode",
    T0."CardName" AS "CardName"
FROM OCRD T0
WHERE T0."CardType" = :cardType
ORDER BY T0."CardCode"
""";

    public async Task<IReadOnlyDictionary<string, RepBudgetCustomerSales>> SalesAsync(DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        var key = $"rep-budget-sales:{SapSqlRow.FormatDate(from)}:{SapSqlRow.FormatDate(to)}";
        if (cache.TryGetValue(key, out IReadOnlyDictionary<string, RepBudgetCustomerSales>? cached) && cached is not null)
        {
            return cached;
        }

        var range = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fromDate"] = SapSqlRow.FormatDate(from.Date),
            ["toDate"] = SapSqlRow.FormatDate(to.Date)
        };

        var invoices = await sapClient.ExecuteParameterisedSqlQueryWithBudgetAsync(
            InvoicesQueryCode, "Rep budget invoices by customer", InvoicesSql, range, ReadBudget, cancellationToken);
        var credits = await sapClient.ExecuteParameterisedSqlQueryWithBudgetAsync(
            CreditNotesQueryCode, "Rep budget credit notes by customer", CreditNotesSql, range, ReadBudget, cancellationToken);

        var sales = Combine(invoices, credits);
        cache.Set(key, sales, SalesCacheDuration);
        return sales;
    }

    public IReadOnlyList<RepBudgetCustomer>? CachedCustomers() =>
        cache.TryGetValue(CustomersCacheKey, out IReadOnlyList<RepBudgetCustomer>? cached) ? cached : null;

    /// <remarks>
    /// One read at a time: the Budgets tab, a workbook import and a save can all want the list at once, and each
    /// read is every customer in SAP. A caller that waited behind a read takes what it kept.
    /// </remarks>
    public async Task<IReadOnlyList<RepBudgetCustomer>> CustomersAsync(CancellationToken cancellationToken)
    {
        if (CachedCustomers() is { } cached)
        {
            return cached;
        }

        await CustomersGate.WaitAsync(cancellationToken);
        try
        {
            if (CachedCustomers() is { } readMeanwhile)
            {
                return readMeanwhile;
            }

            var rows = await sapClient.ExecuteParameterisedSqlQueryWithBudgetAsync(
                CustomersQueryCode,
                "Rep budget customers",
                CustomersSql,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cardType"] = "C" },
                ReadBudget,
                cancellationToken);

            var customers = rows
                .Select(row => new RepBudgetCustomer(
                    Key(SapSqlRow.GetString(row, "CardCode")),
                    SapSqlRow.GetString(row, "CardName")?.Trim() ?? string.Empty))
                .Where(customer => customer.CardCode.Length > 0)
                .DistinctBy(customer => customer.CardCode, StringComparer.Ordinal)
                .ToList();

            cache.Set(CustomersCacheKey, (IReadOnlyList<RepBudgetCustomer>)customers, CustomersCacheDuration);
            return customers;
        }
        finally
        {
            CustomersGate.Release();
        }
    }

    /// <summary>Each customer's invoices and credit notes, before VAT, side by side.</summary>
    internal static IReadOnlyDictionary<string, RepBudgetCustomerSales> Combine(
        IEnumerable<IReadOnlyDictionary<string, object?>> invoices,
        IEnumerable<IReadOnlyDictionary<string, object?>> credits)
    {
        var invoiced = NetByCustomer(invoices);
        var credited = NetByCustomer(credits);

        return invoiced.Keys.Union(credited.Keys, StringComparer.Ordinal)
            .ToDictionary(
                code => code,
                code => new RepBudgetCustomerSales(code, invoiced.GetValueOrDefault(code), credited.GetValueOrDefault(code)),
                StringComparer.Ordinal);
    }

    private static Dictionary<string, decimal> NetByCustomer(IEnumerable<IReadOnlyDictionary<string, object?>> rows)
    {
        var net = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var code = Key(SapSqlRow.GetString(row, "CardCode"));
            if (code.Length == 0)
            {
                continue;
            }

            net[code] = net.GetValueOrDefault(code) + SapSqlRow.GetDecimal(row, "DocTotal") - SapSqlRow.GetDecimal(row, "VatSum");
        }

        return net;
    }

    internal static string Key(string? code) => code?.Trim().ToUpperInvariant() ?? string.Empty;
}
