using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

/// <summary>
/// What a truck is expected to sell in one calendar month, VAT included, as the office sets it.
/// </summary>
/// <remarks>
/// <para>
/// Kept per month so a month's target is a record of that month: raising December's does not rewrite
/// November's. Where a month has none, the route's <see cref="RouteEntity.DailySalesTarget"/> times the
/// month's working days stands in, which is how every month was read before these existed.
/// </para>
/// <para>
/// Spread over the month's working days (Monday to Friday) for the day bars and for a period that is
/// not a whole month; over the whole month it is exactly this figure.
/// </para>
/// </remarks>
public class VanRouteMonthTargetEntity
{
    [Key]
    public int Id { get; set; }

    public int RouteId { get; set; }

    [ForeignKey(nameof(RouteId))]
    public RouteEntity? Route { get; set; }

    /// <summary>The first of the month.</summary>
    [Column(TypeName = "date")]
    public DateTime Month { get; set; }

    /// <summary>The month's target in US dollars, VAT included. Always above zero; a cleared target is no row.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal SalesTarget { get; set; }

    public Guid? UpdatedByUserId { get; set; }

    [MaxLength(100)]
    public string? UpdatedByName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}
