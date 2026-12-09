namespace ShopInventory.Configuration;

/// <summary>
/// The cut-over from REVMax to the fiscalisation platform: the last day REVMax filed anything.
/// </summary>
/// <remarks>
/// <para>
/// REVMax (device 22862) filed Kefalos's invoices and credit notes with ZIMRA until the in-house fiscalisation
/// platform took over at the end of September 2026. Its code was removed on 2026-12-08, and REVMax is never
/// called: every submission goes to the platform's devices. ZIMRA has been asked to deregister REVMax's device.
/// </para>
/// <para>
/// The <c>Revmax</c> configuration section now carries only <see cref="LastFilingDate"/>. It keeps that name
/// because production's own appsettings file sets the date there, and a renamed section would silently drop
/// the hold-back below. Any other key left in the section from before is ignored.
/// </para>
/// </remarks>
public sealed class RevmaxCutoverSettings
{
    public const string SectionName = "Revmax";

    /// <summary>
    /// The last local date REVMax filed anything (2026-09-30 in production).
    /// </summary>
    /// <remarks>
    /// A SAP document dated on or before it, or a pre-SAP sale created on or before it, may already be on
    /// REVMax, and nothing can ask REVMax any more. So it is held back rather than filed on the platform,
    /// which would sign a second receipt for it, and a fiscal receipt cannot be withdrawn. See
    /// <see cref="Services.RevmaxCutoverFiscalizationService"/>. Null holds nothing back, and the plain
    /// platform service files anything of any date.
    /// </remarks>
    public DateTime? LastFilingDate { get; set; }
}
