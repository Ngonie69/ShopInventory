using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ShopInventory.Models.Entities;

/// <summary>
/// Read-only local projection of an SAP A/R credit memo header. This is deliberately separate
/// from CreditNoteEntity, which represents the application's create/approve/fiscalize workflow.
/// </summary>
[Table("SapCreditNoteSnapshots")]
public sealed class SapCreditNoteSnapshotEntity
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int SapDocEntry { get; set; }

    public int SapDocNum { get; set; }

    public DateTime DocDate { get; set; }

    [MaxLength(50)]
    public string? CardCode { get; set; }

    [MaxLength(200)]
    public string? CardName { get; set; }

    [MaxLength(10)]
    public string? DocCurrency { get; set; }

    /// <summary>
    /// The SAP header remark. This is what the application shows as a credit note's reason, so the
    /// list can be served from here without reading the document back out of SAP.
    /// </summary>
    [MaxLength(254)]
    public string? Comments { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal DocTotal { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal VatSum { get; set; }

    [MaxLength(30)]
    public string? DocumentStatus { get; set; }

    public bool IsCancelled { get; set; }

    public DateTime? SapUpdateDate { get; set; }

    /// <summary>
    /// SAP's time of day for <see cref="SapUpdateDate"/>. With the date it is the version the
    /// projection sweep compares against, to fetch a document again only when it has moved.
    /// </summary>
    public TimeOnly? SapUpdateTime { get; set; }

    /// <summary>
    /// When a read of SAP last changed this row. An unchanged document is not rewritten, so this
    /// is not a record of the last poll.
    /// </summary>
    public DateTime LastSeenInSapAtUtc { get; set; }

    /// <summary>When this row was last written, which is also when it last changed.</summary>
    public DateTime SyncedAtUtc { get; set; }

    public ICollection<SapCreditNoteLineSnapshotEntity> Lines { get; set; } =
        new List<SapCreditNoteLineSnapshotEntity>();
}

/// <summary>
/// Line-level SAP projection. BaseEntry/BaseLine/BaseType are the authoritative relationship to
/// the original invoice; a credit note can contain lines based on more than one invoice.
/// </summary>
[Table("SapCreditNoteLineSnapshots")]
public sealed class SapCreditNoteLineSnapshotEntity
{
    public int CreditNoteDocEntry { get; set; }

    public int LineNum { get; set; }

    [MaxLength(100)]
    public string? ItemCode { get; set; }

    public int? BaseEntry { get; set; }

    public int? BaseLine { get; set; }

    public int? BaseType { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal LineTotal { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal VatSum { get; set; }

    /// <summary>
    /// <see cref="LineTotal"/> in the memo's own currency, as SAP booked it. Null on a USD memo, which has
    /// no second figure, and on a foreign one not read since the projection began keeping it.
    /// </summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal? LineTotalFc { get; set; }

    /// <summary><see cref="VatSum"/> in the memo's own currency; null where <see cref="LineTotalFc"/> is.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal? VatSumFc { get; set; }

    [MaxLength(500)]
    public string? CreditReason { get; set; }

    public SapCreditNoteSnapshotEntity CreditNote { get; set; } = null!;
}
