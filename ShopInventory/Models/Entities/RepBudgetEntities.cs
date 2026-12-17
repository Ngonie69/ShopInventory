using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

/// <summary>
/// One key-account chain a sales rep is measured on — Spar, TM / Pick n Pay, Bhola, Food Lovers — as the
/// monthly budget workbooks lay them out: one workbook, one chain, a row per store.
/// </summary>
/// <remarks>
/// A chain belongs to one rep at a time (<see cref="RepUserId"/>), so moving a chain to another rep moves
/// every store in it. A chain with no rep is reported under "Unassigned" until it is given one.
/// </remarks>
public class RepBudgetChainEntity
{
    [Key]
    public int Id { get; set; }

    /// <summary>The chain as the budget workbook names it: "Spar", "TM / Pick n Pay".</summary>
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>The sales rep who owns the chain's budget; none while it is unassigned.</summary>
    public Guid? RepUserId { get; set; }

    /// <summary>The order the chain is listed in.</summary>
    public int SortOrder { get; set; }

    /// <summary>False once the chain is retired: it keeps its history and leaves the report.</summary>
    public bool IsActive { get; set; } = true;

    public List<RepBudgetStoreEntity> Stores { get; set; } = [];

    [MaxLength(100)]
    public string? UpdatedByName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// One store of a chain and the SAP customer its sales are invoiced to, so the store's actuals are that
/// customer's invoices less its credit notes.
/// </summary>
public class RepBudgetStoreEntity
{
    [Key]
    public int Id { get; set; }

    public int ChainId { get; set; }

    public RepBudgetChainEntity Chain { get; set; } = null!;

    /// <summary>The store as the budget workbook names it: "Pick n Pay Arundel".</summary>
    [MaxLength(150)]
    public string Label { get; set; } = string.Empty;

    /// <summary>The SAP business partner the store is invoiced as, upper-cased; none until it is matched.</summary>
    [MaxLength(50)]
    public string? CardCode { get; set; }

    /// <summary>The order the store is listed in within its chain.</summary>
    public int SortOrder { get; set; }

    /// <summary>False once the store is dropped from the chain's list: its past budgets stay.</summary>
    public bool IsActive { get; set; } = true;

    public List<RepBudgetMonthEntity> Budgets { get; set; } = [];

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// What one store is budgeted to buy in a calendar month, in US dollars before VAT — the basis its SAP
/// invoices less credit notes are measured on.
/// </summary>
/// <remarks>Kept per month, so setting January's budget never restates December's.</remarks>
public class RepBudgetMonthEntity
{
    [Key]
    public int Id { get; set; }

    public int StoreId { get; set; }

    public RepBudgetStoreEntity Store { get; set; } = null!;

    /// <summary>The first of the month.</summary>
    [Column(TypeName = "date")]
    public DateTime Month { get; set; }

    /// <summary>The month's budget in US dollars before VAT.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal Budget { get; set; }

    [MaxLength(100)]
    public string? UpdatedByName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}
