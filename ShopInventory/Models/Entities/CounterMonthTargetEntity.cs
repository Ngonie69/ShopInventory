using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

/// <summary>
/// What one shop or one vending centre is expected to sell in a calendar month, as management sets it:
/// the figure before VAT, with VAT, and the number of days it is spread over.
/// </summary>
/// <remarks>
/// <para>
/// A shop is its warehouse (KEFSHOP) and a vending centre its depot's SAP business partner (COR008), the
/// same keys the daily sales report groups the tills by, so a target and the sales it is measured against
/// can never name different things.
/// </para>
/// <para>
/// <see cref="TargetDays"/> is management's basis for the daily figure: 31 for an outlet that trades every
/// day of December, 26 for one that closes on Sundays and Christmas Day. The tracker spreads the month's
/// target over the days the outlet is expected to trade; see <c>SalesTrackerCalendar</c>.
/// </para>
/// <para>
/// Kept per month, as the van targets are, so raising January's does not restate December's.
/// </para>
/// </remarks>
public class CounterMonthTargetEntity
{
    [Key]
    public int Id { get; set; }

    /// <summary>The first of the month.</summary>
    [Column(TypeName = "date")]
    public DateTime Month { get; set; }

    /// <summary><c>shops</c> or <c>vending</c>, as <c>SaleBusinesses</c> names them.</summary>
    [MaxLength(16)]
    public string Business { get; set; } = string.Empty;

    /// <summary>A shop's warehouse code or a vending centre's business partner code, upper-cased.</summary>
    [MaxLength(50)]
    public string OutletCode { get; set; } = string.Empty;

    /// <summary>The outlet as management's target sheet names it: "Kefalos Factory Shop".</summary>
    [MaxLength(100)]
    public string Label { get; set; } = string.Empty;

    /// <summary>The month's target in US dollars before VAT.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal TargetExclVat { get; set; }

    /// <summary>The month's target in US dollars with VAT: what the tills' takings are measured against.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal TargetInclVat { get; set; }

    /// <summary>The days the daily target is the month's target divided by, 1 to 31.</summary>
    public int TargetDays { get; set; }

    /// <summary>
    /// A vending centre's vendors as management counts them for the month; none on a shop. Every vendor is
    /// given the same share of the centre's target.
    /// </summary>
    public int? Vendors { get; set; }

    /// <summary>The order the outlet is listed in within its line of business.</summary>
    public int SortOrder { get; set; }

    public Guid? UpdatedByUserId { get; set; }

    [MaxLength(100)]
    public string? UpdatedByName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}
