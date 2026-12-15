using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

/// <summary>
/// How many units of one followed product — one of the new Shamiso flavours — one shop is expected to sell
/// in a calendar month, as management sets it on the sales tracker's targets page.
/// </summary>
/// <remarks>
/// The tracker spreads each evenly over the month's days and sets the shops' units against them. Kept per
/// month, as the shop and vending targets are, so raising January's does not restate December's.
/// </remarks>
public class ProductLineMonthTargetEntity
{
    [Key]
    public int Id { get; set; }

    /// <summary>The first of the month.</summary>
    [Column(TypeName = "date")]
    public DateTime Month { get; set; }

    /// <summary>The shop's warehouse code, upper-cased: KEFSHOP.</summary>
    [MaxLength(50)]
    public string OutletCode { get; set; } = string.Empty;

    /// <summary>The product's item code, upper-cased: ICS024.</summary>
    [MaxLength(50)]
    public string ItemCode { get; set; } = string.Empty;

    /// <summary>The month's units.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal Units { get; set; }

    public Guid? UpdatedByUserId { get; set; }

    [MaxLength(100)]
    public string? UpdatedByName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}
