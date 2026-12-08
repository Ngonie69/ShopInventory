using ShopInventory.Web.Services;

namespace ShopInventory.Web.Data;

/// <summary>
/// How often a van sales management report schedule sends. Stored by name, so new values go at the end.
/// </summary>
public enum VanManagementReportEmailFrequency
{
    /// <summary>On the days of the week chosen, carrying the month to date.</summary>
    Days,

    /// <summary>Once a month on the day chosen, carrying the month just closed.</summary>
    Monthly
}

/// <summary>
/// What a schedule sends. Stored by name, so new values go at the end.
/// </summary>
public enum VanManagementReportEmailReport
{
    /// <summary>The whole management report: headline, insights, ranked trucks, with the workbook attached.</summary>
    Management,

    /// <summary>
    /// The daily targets email: each truck's PCR, CCR, daily target and sales for one day, and its target and
    /// sales from the first of the month to that day, all before VAT. No workbook.
    /// </summary>
    DailyTargets
}

/// <summary>
/// One automatic email of the van sales management report, or of its daily targets: when it goes, the product
/// group it counts and who receives it. Several can be kept, each to its own people.
/// </summary>
/// <remarks>
/// Times are CAT wall-clock (see <c>PodScheduleTime</c>), so "07:00" is seven in the morning at the office
/// whatever zone the server runs in. Only the instants recorded after the fact are UTC.
/// </remarks>
public class VanManagementReportEmailSchedule
{
    public int Id { get; set; }

    /// <summary>What the office calls it, e.g. "Directors – every morning".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether it sends on its own. A paused schedule can still be sent by hand.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A <see cref="VanManagementReportEmailReport"/> name: what the email carries.</summary>
    public string Report { get; set; } = nameof(VanManagementReportEmailReport.Management);

    /// <summary>A <see cref="VanManagementReportEmailFrequency"/> name.</summary>
    public string Frequency { get; set; } = nameof(VanManagementReportEmailFrequency.Days);

    /// <summary>
    /// The days it sends on for <see cref="VanManagementReportEmailFrequency.Days"/>: bit <c>1 &lt;&lt; (int)DayOfWeek</c>
    /// per day, so Sunday is 1 and Saturday 64.
    /// </summary>
    public int DaysOfWeek { get; set; } = VanManagementReportEmailCalendar.MondayToSaturday;

    /// <summary>The day of the month (1-28) a <see cref="VanManagementReportEmailFrequency.Monthly"/> schedule sends on.</summary>
    public int? DayOfMonth { get; set; }

    /// <summary>The CAT time it sends at, as minutes after midnight (420 = 07:00).</summary>
    public int SendMinuteOfDay { get; set; } = 7 * 60;

    /// <summary>
    /// The report product group counted, as on the page's "Product group counted"; null for none. The daily
    /// targets email counts no product group and ignores it.
    /// </summary>
    public int? ProductGroupId { get; set; }

    /// <summary>To recipients, comma, semicolon or newline separated.</summary>
    public string ToRecipients { get; set; } = string.Empty;

    /// <summary>Cc recipients, comma, semicolon or newline separated.</summary>
    public string CcRecipients { get; set; } = string.Empty;

    /// <summary>When the report last went out from this schedule, by hand or on its own (UTC).</summary>
    public DateTime? LastSentUtc { get; set; }

    /// <summary>The first of the month the last email reported.</summary>
    public DateTime? LastSentMonth { get; set; }

    /// <summary>
    /// When the schedule was last saved (UTC). A send time already past when it was saved is not sent, so
    /// creating, changing or resuming a schedule never fires an email for a morning that has gone.
    /// </summary>
    public DateTime AnchorDateUtc { get; set; } = DateTime.UtcNow;

    /// <summary>The scheduled send that last failed (UTC), so its retries can be counted; null once one succeeds.</summary>
    public DateTime? LastFailedDueUtc { get; set; }

    /// <summary>How many times the send at <see cref="LastFailedDueUtc"/> has failed.</summary>
    public int FailedAttempts { get; set; }

    /// <summary>When a send was last tried and failed (UTC).</summary>
    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>Why the last send failed, as shown to the office; null once one succeeds.</summary>
    public string? LastError { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public string? CreatedBy { get; set; }

    public DateTime LastModifiedAtUtc { get; set; } = DateTime.UtcNow;

    public string? LastModifiedBy { get; set; }
}
