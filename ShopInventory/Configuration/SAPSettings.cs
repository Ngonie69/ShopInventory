namespace ShopInventory.Configuration;

public class SAPSettings
{
    public bool Enabled { get; set; }

    // No AutoSyncEnabled / SyncIntervalHours / InitialDelayMinutes: the price catalogue is no longer
    // synced on a schedule, only from Web → Settings → Data Sync, so a leftover value in a deployed
    // config is ignored.
    public string ServiceLayerUrl { get; set; } = string.Empty;
    public string CompanyDB { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// The SAP user that records approval decisions on A/R credit memo drafts held by SAP's own
    /// approval procedure. Leave empty to decide as <see cref="Username"/>.
    /// </summary>
    /// <remarks>
    /// SAP only accepts a decision from a user listed as an approver on the request's current stage, so
    /// whichever account this names must be an approver on every stage of every approval template that
    /// covers A/R credit memos. The app decides who may click through its own
    /// <c>creditnotes.approve</c> permission and names that person in the decision remarks and the audit
    /// trail; SAP's own record shows this account.
    /// </remarks>
    public string ApprovalApproverUsername { get; set; } = string.Empty;

    /// <summary>
    /// The password for <see cref="ApprovalApproverUsername"/>. Leave empty to use <see cref="Password"/>.
    /// Never logged.
    /// </summary>
    public string ApprovalApproverPassword { get; set; } = string.Empty;

    /// <summary>The SAP user name a credit memo approval decision is recorded as.</summary>
    public string ResolveApprovalApproverUsername()
        => string.IsNullOrWhiteSpace(ApprovalApproverUsername) ? Username : ApprovalApproverUsername.Trim();

    /// <summary>
    /// Whether decisions are recorded as somebody other than the account this app logs into SAP with.
    /// </summary>
    /// <remarks>
    /// The distinction is not cosmetic, and it was measured rather than assumed (KEFALOS_TEST_3,
    /// 2026-09-02). A decision that names no approver is recorded as the session user and needs no
    /// password at all; one that names an approver must carry that approver's password, or SAP
    /// answers <c>400 User code or password is incorrect</c>. So the common case sends no credential
    /// over the wire, and the dedicated case is useless without a password.
    /// </remarks>
    public bool UsesDedicatedApprovalApprover
        => !string.IsNullOrWhiteSpace(ApprovalApproverUsername)
           && !string.Equals(ApprovalApproverUsername.Trim(), Username, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The approver to name on the decision, or null to let SAP record the session user. Null is the
    /// default and the better one: it puts no password on the wire.
    /// </summary>
    public string? ResolveNamedApprovalApprover()
        => UsesDedicatedApprovalApprover ? ApprovalApproverUsername.Trim() : null;

    /// <summary>
    /// The password for <see cref="ResolveNamedApprovalApprover"/>, or null when the session user is
    /// deciding and none is needed. Null alongside a named approver is a configuration fault, not a
    /// request to omit it — see <see cref="UsesDedicatedApprovalApprover"/>.
    /// </summary>
    public string? ResolveApprovalApproverPassword()
        => UsesDedicatedApprovalApprover && !string.IsNullOrWhiteSpace(ApprovalApproverPassword)
            ? ApprovalApproverPassword
            : null;

    /// <summary>
    /// Default timeout for standard SAP requests.
    /// </summary>
    public int RequestTimeoutMinutes { get; set; } = 5;

    /// <summary>
    /// How long a login may take before it fails with a timeout. Every SAP caller in the process waits
    /// behind a login, so this is kept well under <see cref="RequestTimeoutMinutes"/>.
    /// </summary>
    public int LoginTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Extended timeout for bulk sync SAP requests that read large SAP datasets.
    /// </summary>
    public int LongRunningRequestTimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// Maximum time allowed for the temporary SQL-query path used by a single price list.
    /// Price synchronization falls back to the Items API when this budget is exceeded,
    /// preventing a degraded SQL endpoint from occupying an SAP request slot for minutes.
    /// </summary>
    public int PriceListSqlRequestTimeoutSeconds { get; set; } = 20;

    /// <summary>
    /// Maximum number of attempts for a price-list SQL request before using the Items API fallback.
    /// Keep this low because the fallback provides the same catalog data through a different SAP endpoint.
    /// </summary>
    public int PriceListSqlMaxAttempts { get; set; } = 1;

    /// <summary>
    /// How long one attempt at one of a customer statement's SAP reads (opening balance, ledger,
    /// open items) may take before it is abandoned.
    /// </summary>
    /// <remarks>
    /// Measured in production in early November 2026: those reads answered in 0.1–0.9 s at the
    /// median, and the slowest one in a statement that finished took 8.6 s. Without a budget of their
    /// own they inherit <see cref="RequestTimeoutMinutes"/>, and at least two in twelve sat out the
    /// whole five minutes — the same five minutes the portal waits, so the customer got nothing.
    /// Thirty seconds is several times the slowest healthy read.
    /// </remarks>
    public int StatementSqlRequestTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// How many times a statement read is tried before the statement gives up on it.
    /// </summary>
    /// <remarks>
    /// Two: one retry. The reads are idempotent, and a read that got stuck is very unlikely to get
    /// stuck again straight away if the retry reaches a different Service Layer node — which it
    /// usually will, since this app never pins one. That last part is expected rather than measured;
    /// the "retrying" lines in the API log are where to check it.
    /// </remarks>
    public int StatementSqlMaxAttempts { get; set; } = 2;

    /// <summary>
    /// Maximum time allowed for a single stock read against SAP's SQLQueries endpoint.
    /// </summary>
    /// <remarks>
    /// Without a budget of its own a stock read inherits <see cref="RequestTimeoutMinutes"/>, so a
    /// Service Layer that accepts the request and then never answers holds one of
    /// <see cref="MaxConcurrentRequests"/> slots for five minutes. On 2026-09-02 enough of those
    /// piled up that requests a person was waiting on queued 55 seconds for a slot and inventory
    /// transfer submissions ran out the browser's own timeout. A healthy read of this shape answers
    /// in well under a second, so this is well past the point where waiting longer costs more than
    /// giving up and letting the caller degrade.
    /// </remarks>
    public int StockSqlRequestTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// How long background work holds off sending SAP a SQLQueries read identical to one SAP took and
    /// gave no answer to. 0 turns the hold off.
    /// </summary>
    /// <remarks>
    /// The Service Layer keeps working on such a read long after this client gives up, and a repeat
    /// stacks a second stuck process, of up to ~8 GB, beside the first; see
    /// <see cref="ShopInventory.Services.SapStuckReadState"/>. The stuck reads measured on 2026-11-10/11
    /// ran about five minutes on the Service Layer at the median, so ten minutes covers most of them.
    /// One that runs longer lets a single attempt through per hold, rather than one per caller.
    /// Reads a person is waiting on are never held. This is the first hold on a read; one that gets
    /// stuck again before SAP has answered it is held four times as long each time, up to
    /// <see cref="StuckReadMaxHoldMinutes"/>.
    /// </remarks>
    public int StuckReadHoldMinutes { get; set; } = 10;

    /// <summary>
    /// The longest background work holds off a SQLQueries read that keeps getting stuck: a day.
    /// </summary>
    /// <remarks>
    /// A stuck Service Layer process never finishes (found 2026-11-22), so a read that sticks every time
    /// it is sent sticks once per hold. At a fixed ten minutes the nightly invoice cost copy sent the
    /// same two reads every 15 minutes on 2026-11-22/23 and left a stuck process each time. See
    /// <see cref="ShopInventory.Services.SapStuckReadState"/>.
    /// </remarks>
    public int StuckReadMaxHoldMinutes { get; set; } = 24 * 60;

    /// <summary>
    /// The <c>SQLQueries</c> read families this process limits, by family name: at most
    /// <see cref="SapReadFamilySettings.MaxConcurrentReads"/> reads of each at the Service Layer at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read belongs to a family when its query code is the family name, or starts with the name and
    /// an underscore: <c>STK_ITEMS</c> takes <c>STK_ITEMS_9F09D30404FF</c>, <c>WHS_BATCHES</c> takes
    /// <c>WHS_BATCHES_VAN004</c> and <c>WHS_BATCHES_KEFSHOP_…</c>, and neither takes
    /// <c>RPT_STK_ITEMS</c>. The longest matching name wins. A family with a limit of 0, or one not
    /// listed, is not limited. Names carry no trailing underscore so they survive the
    /// <c>SAP__ReadFamilies__STK_ITEMS__MaxConcurrentReads</c> environment-variable form.
    /// </para>
    /// <para>
    /// A read SAP is presumed to be still working on keeps its slot for the stuck-read hold
    /// (<see cref="StuckReadHoldMinutes"/>), because the Service Layer carries on with it. Why, and the
    /// 2026-11-12 measurements: <see cref="ShopInventory.Middleware.SAPReadFamilyHandler"/>.
    /// </para>
    /// </remarks>
    public Dictionary<string, SapReadFamilySettings> ReadFamilies { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["STK_ITEMS"] = new() { MaxConcurrentReads = 2, SendInteractiveWhenFull = true },
        ["WHS_BATCHES"] = new() { MaxConcurrentReads = 2 },
        ["DSK_INV_COST_RANGE"] = new() { MaxConcurrentReads = 2 },
        ["STOCK_QTY"] = new() { MaxConcurrentReads = 2 },
        ["VAN_INV_LINES"] = new() { MaxConcurrentReads = 2 },
    };

    /// <summary>
    /// How long a read a person is waiting on queues for a slot in its <see cref="ReadFamilies"/> family
    /// before it is sent anyway or refused (<see cref="SapReadFamilySettings.SendInteractiveWhenFull"/>).
    /// </summary>
    public int ReadFamilyInteractiveMaxWaitSeconds { get; set; } = 10;

    /// <summary>
    /// How long background work queues for a slot in its <see cref="ReadFamilies"/> family before the
    /// read is refused, as a <see cref="TimeoutException"/> its caller already handles.
    /// </summary>
    /// <remarks>
    /// Short on purpose. The slots are mostly taken by reads SAP is presumed to be still working on, which
    /// free minutes later, not seconds; the jobs behind these reads all try again on their next run.
    /// </remarks>
    public int ReadFamilyBackgroundMaxWaitSeconds { get; set; } = 5;

    /// <summary>
    /// How long a warehouse's whole batch read answers a catalogue page as current. Past it the page is
    /// answered from that read at once, marked stale, and one refresh is sent in the background.
    /// </summary>
    /// <remarks>
    /// The van catalogue's batch read (<c>WHS_BATCHES_VAN*</c>) was the read SAP got stuck on most on
    /// 2026-11-12: 65 of 124 stuck reads between 06:54 and 12:56, 17 % of the whole-warehouse van reads.
    /// Handsets ask for the catalogue every 33 s at the median, so the old two-minute snapshot sent about
    /// one read per van every two minutes while it was in use. Replayed over that morning, ten minutes sends
    /// 143 reads where two sent 352, and leaves about 24 stuck reads where there were 60. Sales are still
    /// taken off on the handset, because <c>quantityAwaitingSap</c> counts from when SAP was read, not
    /// from now; a load landing on a van makes its next page refresh
    /// (<see cref="WarehouseBatchSnapshotLoadWaitSeconds"/>). Applies to
    /// <c>GET /api/product/warehouse/{warehouse}/paged</c> only.
    /// </remarks>
    public int WarehouseBatchSnapshotFreshMinutes { get; set; } = 10;

    /// <summary>
    /// How old a warehouse's last good batch read may be and still answer a catalogue page while SAP is
    /// asked again. Past it the page waits for SAP, as it did before.
    /// </summary>
    /// <remarks>
    /// On 2026-11-12, 89 of the 90 van catalogue pages that failed after 60 s had a good read of the same
    /// van under an hour old; the median was five minutes.
    /// </remarks>
    public int WarehouseBatchSnapshotMaxStaleMinutes { get; set; } = 60;

    /// <summary>
    /// How long a catalogue page waits for the refresh it starts because a load landed on the warehouse,
    /// before answering from the read it already has.
    /// </summary>
    /// <remarks>
    /// The handset re-reads its catalogue the moment it is told of a load, so without a wait it would be
    /// handed the figure from before the load. A healthy read answers in well under a second; one that
    /// does not is the kind that sticks, and the older figure is low, never high.
    /// </remarks>
    public int WarehouseBatchSnapshotLoadWaitSeconds { get; set; } = 10;

    /// <summary>
    /// How long a catalogue page that found its batch read stale waits for the refresh it starts, before
    /// answering from the read it already has. Zero answers at once.
    /// </summary>
    /// <remarks>
    /// On 2026-11-30, 23 of 68 first catalogue pages were answered from a read 10–60 minutes old, and for 21
    /// of them the refresh answered within 0.4 s of the page going out. A second's wait hands those pages the
    /// new read. It stays short because a refresh that does not answer quickly is the kind that sticks
    /// (2026-11-12), and the page then goes out with the old read, low, never high, as it did before.
    /// </remarks>
    public int WarehouseBatchSnapshotStaleWaitMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Whether an invoice is refused when the stock read behind it could not be answered, rather
    /// than posted on the assumption that SAP will refuse it instead.
    /// </summary>
    /// <remarks>
    /// Three guards used to swallow a failed stock read and continue, each saying in a comment that
    /// SAP would validate. SAP only refuses an issue that takes stock below zero when <b>Block
    /// Negative Inventory</b> is enabled in company General Settings, and subject to the
    /// per-warehouse and per-item-group settings under it. Nothing here has ever read that flag, so
    /// the whole defence rested on a company configuration value no code and no test had looked at.
    /// <c>scripts/NegativeStock/report_negative_stock.py</c> reads it and counts what got through.
    ///
    /// <para>
    /// Closed by default, because a document posted against stock nobody could measure is the
    /// failure this exists to prevent. The cost is real and is the reason this is a setting: while
    /// the Service Layer cannot answer a stock read, invoicing stops. That is survivable because the
    /// read has a budget of its own — see <see cref="StockSqlRequestTimeoutSeconds"/> — so a hung
    /// Service Layer gives up in a minute rather than holding a slot for five.
    /// </para>
    ///
    /// <para>
    /// Set false to restore the old behaviour during an incident, without a deploy. It is a
    /// deliberate decision to invoice blind, so it is logged as a warning every time it lets a
    /// document through.
    /// </para>
    /// </remarks>
    public bool StockGuardFailClosed { get; set; } = true;

    /// <summary>
    /// How long an inventory transfer submission waits for SAP to measure its stock before the
    /// transfer is held for approval anyway.
    /// </summary>
    /// <remarks>
    /// The submission check is advisory — the poster re-runs it authoritatively before anything
    /// reaches SAP — but it used to have no deadline of its own, so a slow Service Layer ran it
    /// until the browser's five-minute timeout fired and took the submission with it. On
    /// 2026-09-02 that lost eleven of thirteen attempts, each after five minutes of waiting. A
    /// healthy validation answers in about three seconds and the slowest that has ever succeeded
    /// took thirty-three, so the default is generous for the check and still a small fraction of
    /// what the client will wait.
    /// </remarks>
    public int TransferStockValidationBudgetSeconds { get; set; } = 45;

    /// <summary>
    /// Maximum number of concurrent outbound requests allowed to SAP Service Layer
    /// across the API process.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 6;

    /// <summary>
    /// How many of <see cref="MaxConcurrentRequests"/> stay out of reach of background work, so
    /// requests a person is waiting on — chiefly sales order approval — are not queued behind
    /// polling and bulk sync traffic. Clamped to leave background work at least one slot.
    /// </summary>
    public int InteractiveReservedRequests { get; set; } = 2;

    /// <summary>
    /// Whether each request sends the <c>ROUTEID</c> cookie SAP's load balancer set at login, so it
    /// reaches the Service Layer node that holds its session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SAP's load balancer routes on <c>ROUTEID</c>, and SAP documents sending it beside
    /// <c>B1SESSION</c> on every request after login. This client only ever sent <c>B1SESSION</c>, so the
    /// balancer spread one session over every node (four on KFLDB). A node handed a session it did not
    /// create validates it against the shared session record and logs it in again, which SAP calls a
    /// heavy job. In the two weeks of API logs read on 2026-12-06, about 4,600 handler runs across 109
    /// handlers finished in a sharp 6.0 to 6.75 s band, and the SAP availability probe, one small read
    /// every 30 s, had a p95 of 6.2 s overnight with no wait for a slot.
    /// </para>
    /// <para>
    /// On, all of one process's requests go to the node its login landed on, which serves them in
    /// parallel across its own processes. Off sends <c>B1SESSION</c> alone, as before: the load is shared
    /// by every node, and a request that lands on a new one pays that login. SAP advises sticky sessions
    /// for heavy work and not for very high concurrency, so if slot waits ("waited … for a concurrency
    /// slot") rise once this is on, turn it off.
    /// </para>
    /// </remarks>
    public bool PinSessionToNode { get; set; } = true;

    public bool SkipCertificateValidation { get; set; }

    /// <summary>
    /// Optional SAP B1 A/R Invoice numbering series. Configure this when the SAP default
    /// invoice series is tied to a period indicator that does not match the posting date.
    /// </summary>
    public int? InvoiceSeries { get; set; }

    /// <summary>
    /// Optional SAP B1 A/R Invoice numbering series name, for example "New1".
    /// Used only when InvoiceSeries is not configured.
    /// </summary>
    public string? InvoiceSeriesName { get; set; }

    /// <summary>
    /// Optional allowlist of trusted SAP Service Layer certificate thumbprints.
    /// Use this in production when SAP is fronted by a self-signed or privately issued certificate.
    /// </summary>
    public List<string> AllowedServerCertificateThumbprints { get; set; } = new();

    /// <summary>
    /// Whether to use custom UDF fields (U_PackagingCode, U_PackagingCodeLabels, U_PackagingCodeLids).
    /// Set to true for production database, false for test database.
    /// </summary>
    public bool UseCustomFields { get; set; } = true;

    /// <summary>
    /// UNC path to the SAP attachments folder (e.g., \\Kfldb\b1_shf\Paths\Attachments).
    /// POD files are copied here directly, bypassing the SL file upload.
    /// </summary>
    public string AttachmentsPath { get; set; } = string.Empty;

    /// <summary>
    /// Optional path to the same attachments directory as seen by SAP Service Layer.
    /// Use this when the API copies to a Windows UNC/Samba path but Service Layer runs on Linux
    /// and must receive a Linux-local or mounted path in the Attachments2 SourcePath payload.
    /// Leave empty to use AttachmentsPath for both copying and SourcePath.
    /// </summary>
    public string AttachmentsServiceLayerSourcePath { get; set; } = string.Empty;

    /// <summary>
    /// Optional Windows username used to authenticate to the SAP attachments UNC share.
    /// Leave empty to rely on the IIS app pool identity.
    /// </summary>
    public string AttachmentsUsername { get; set; } = string.Empty;

    /// <summary>
    /// Optional Windows password used to authenticate to the SAP attachments UNC share.
    /// Leave empty to rely on the IIS app pool identity.
    /// </summary>
    public string AttachmentsPassword { get; set; } = string.Empty;

    /// <summary>
    /// Optional Windows domain for the SAP attachments UNC share username.
    /// </summary>
    public string AttachmentsDomain { get; set; } = string.Empty;

    /// <summary>
    /// Number of transient SAP failures before the local circuit opens.
    /// </summary>
    public int CircuitFailureThreshold { get; set; } = 5;

    /// <summary>
    /// How long the local SAP circuit remains open before probing again.
    /// </summary>
    public int CircuitBreakDurationSeconds { get; set; } = 30;
}

/// <summary>One <see cref="SAPSettings.ReadFamilies"/> entry.</summary>
public sealed class SapReadFamilySettings
{
    /// <summary>How many reads of the family may be at the Service Layer at once. 0 turns the limit off.</summary>
    public int MaxConcurrentReads { get; set; } = 2;

    /// <summary>
    /// Whether a read a person is waiting on is sent anyway once it has waited
    /// <see cref="SAPSettings.ReadFamilyInteractiveMaxWaitSeconds"/> with the family still full. When
    /// false it is refused like background work.
    /// </summary>
    /// <remarks>
    /// True for <c>STK_ITEMS</c> only: the invoice stock guard reads it and fails closed
    /// (<see cref="SAPSettings.StockGuardFailClosed"/>), so refusing it would refuse the invoice.
    /// </remarks>
    public bool SendInteractiveWhenFull { get; set; }
}
