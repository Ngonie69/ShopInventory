using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace ShopInventory.Models.Entities;

/// <summary>
/// One tender of a shop till sale that was paid several ways — part cash, part EcoCash.
/// </summary>
/// <remarks>
/// <para>
/// Only a split sale has rows here. Its header says <c>PaymentMethod = "Split"</c>, carries no reference,
/// and its <see cref="DesktopSaleEntity.AmountPaid"/> is everything the customer handed over, change
/// included. A sale paid one way has none, and is not backfilled: every reader asks
/// <see cref="Common.Sales.SalePayments.Of(DesktopSaleEntity)"/>, which hands back these rows for a split
/// sale and one row made from the header for any other.
/// </para>
/// <para>
/// Written in the same SaveChanges as the sale, before it is fiscalised, so a retry and the background
/// sweep declare to ZIMRA exactly what the first attempt would have.
/// </para>
/// </remarks>
[Index(nameof(DesktopSaleId), nameof(LineNum), IsUnique = true)]
public class DesktopSalePaymentEntity
{
    [Key]
    public int Id { get; set; }

    public int DesktopSaleId { get; set; }

    [ForeignKey(nameof(DesktopSaleId))]
    public DesktopSaleEntity Sale { get; set; } = null!;

    /// <summary>The payment's position on the sale, from 1, in the order the till sent them.</summary>
    public int LineNum { get; set; }

    /// <summary>
    /// The tender in its canonical spelling (<see cref="Common.Sales.TenderTypes.SupportedTenders"/>), so
    /// reports group on it and SAP and ZIMRA map it without folding casings.
    /// </summary>
    [Required]
    [MaxLength(50)]
    public string Tender { get; set; } = string.Empty;

    /// <summary>The wallet confirmation or slip number. Required for EcoCash and InnBucks.</summary>
    [MaxLength(100)]
    public string? Reference { get; set; }

    /// <summary>
    /// What this tender paid toward the sale, net of change. The rows of a sale add up to its
    /// <see cref="DesktopSaleEntity.TotalAmount"/> exactly; this is what ZIMRA is told and what SAP settles.
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }

    /// <summary>
    /// What the customer handed over in this tender, when it was more than <see cref="Amount"/>: cash only,
    /// the rest being change. Null when the till did not say.
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal? Tendered { get; set; }
}
