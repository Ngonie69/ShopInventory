using Quartz;
using ShopInventory.Common.Cluster;
using ShopInventory.Services;

namespace ShopInventory.Configuration;

/// <summary>
/// Registers the API's background jobs on a clustered, Postgres-backed Quartz scheduler.
/// Replaces the hand-rolled BackgroundService + advisory-lock leader-election workers:
/// Quartz owns scheduling, clustering (one node runs each job at a time), persistence,
/// and misfire handling. Two in-memory-queue consumers stay as plain hosted services
/// (InvoiceFiscalizationBackgroundService, and the Web app's CachePreloadService) because
/// they process per-process channels that cannot be clustered.
/// </summary>
public static class QuartzConfiguration
{
    private const string SchedulerName = "ShopInventoryApi";

    internal static readonly TimeZoneInfo CatTimeZone = ResolveCatTimeZone();

    public static IServiceCollection AddShopInventoryQuartz(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionString)
    {
        var sap = configuration.GetSection("SAP").Get<SAPSettings>() ?? new SAPSettings();
        var sapAvailability = configuration.GetSection(SapAvailabilitySettings.SectionName)
            .Get<SapAvailabilitySettings>() ?? new SapAvailabilitySettings();
        var creditNoteSync = configuration.GetSection(CreditNoteSyncSettings.SectionName)
            .Get<CreditNoteSyncSettings>() ?? new CreditNoteSyncSettings();
        var creditNoteFiscalisation = configuration.GetSection(CreditNoteFiscalisationSettings.SectionName)
            .Get<CreditNoteFiscalisationSettings>() ?? new CreditNoteFiscalisationSettings();
        var invoiceFiscalisationRetry = configuration.GetSection(InvoiceFiscalisationRetrySettings.SectionName)
            .Get<InvoiceFiscalisationRetrySettings>() ?? new InvoiceFiscalisationRetrySettings();
        var fiscalReceiptPickup = configuration.GetSection(FiscalReceiptPickupSettings.SectionName)
            .Get<FiscalReceiptPickupSettings>() ?? new FiscalReceiptPickupSettings();
        var dailyStock = configuration.GetSection("DailyStock").Get<DailyStockSettings>() ?? new DailyStockSettings();
        var creditLimit = configuration.GetSection(CreditLimitSettings.SectionName)
            .Get<CreditLimitSettings>() ?? new CreditLimitSettings();
        var healthAlert = configuration.GetSection("SystemHealthAlert").Get<SystemHealthAlertSettings>() ?? new SystemHealthAlertSettings();
        var vanSalesPosting = configuration.GetSection(VanSalesPostingSettings.SectionName)
            .Get<VanSalesPostingSettings>() ?? new VanSalesPostingSettings();
        var desktopSalePosting = configuration.GetSection(DesktopSalePostingSettings.SectionName)
            .Get<DesktopSalePostingSettings>() ?? new DesktopSalePostingSettings();
        var fiscalisation = configuration.GetSection(FiscalisationSettings.SectionName)
            .Get<FiscalisationSettings>() ?? new FiscalisationSettings();
        var cartrack = configuration.GetSection(CartrackSettings.SectionName)
            .Get<CartrackSettings>() ?? new CartrackSettings();
        var customerDocuments = configuration.GetSection(CustomerDocumentDeliverySettings.SectionName)
            .Get<CustomerDocumentDeliverySettings>() ?? new CustomerDocumentDeliverySettings();
        var exchangeRateMonitor = configuration.GetSection(ExchangeRateMonitorSettings.SectionName)
            .Get<ExchangeRateMonitorSettings>() ?? new ExchangeRateMonitorSettings();

        services.AddQuartz(q =>
        {
            q.SchedulerName = SchedulerName;
            q.SchedulerId = "AUTO"; // unique instance id per node — required for clustering

            // Quartz's default is ten threads, shared by about 25 job keys. Several of them can run for
            // minutes when SAP or the fiscal device is slow, and while they do the 5 and 10 second queue
            // pollers wait for a thread. A thread here only waits on I/O, so twenty costs little.
            q.UseDefaultThreadPool(pool => pool.MaxConcurrency = 20);

            q.UsePersistentStore(store =>
            {
                store.UseProperties = true;
                store.UsePostgres(postgres => postgres.ConnectionString = connectionString);
                store.UseSystemTextJsonSerializer();
                store.UseClustering(cluster =>
                {
                    cluster.CheckinInterval = TimeSpan.FromSeconds(15);
                    cluster.CheckinMisfireThreshold = TimeSpan.FromSeconds(20);
                });
            });

            // Every job, guarded in one place: a node running an older build than a live peer takes no
            // work. Registered here rather than per job, because the failure it exists to stop is a
            // node nobody remembered to think about (see StaleBuildJobGuard).
            q.AddTriggerListener<StaleBuildJobGuard>();

            // Declares and ends SAP outages for the whole cluster. The posting passes hold back while one
            // is open, and widen their lookback afterwards to take in the sales it held up.
            if (sap.Enabled && sapAvailability.Enabled)
            {
                AddIntervalJob<SapAvailabilityProbeJob>(
                    q,
                    "sap-availability-probe",
                    TimeSpan.FromSeconds(Math.Max(10, sapAvailability.ProbeIntervalSeconds)),
                    startDelay: TimeSpan.FromSeconds(20));
            }

            // DB-queue pollers and periodic maintenance → interval triggers (cadence preserved).
            AddIntervalJob<MobileOrderPostProcessingJob>(q, "mobile-order-post-processing", TimeSpan.FromSeconds(5));
            // Approved sales orders, posted to SAP behind the approve call. The call wakes the job at
            // once; this trigger catches a wake-up that did not arrive and posts a stopping node left.
            AddIntervalJob<SalesOrderApprovalPostJob>(q, SalesOrderApprovalPostJob.JobName, TimeSpan.FromSeconds(30));
            AddIntervalJob<InvoicePostingJob>(q, "invoice-posting", TimeSpan.FromSeconds(10));
            AddIntervalJob<InventoryTransferPostingJob>(q, "inventory-transfer-posting", TimeSpan.FromSeconds(10));
            AddIntervalJob<IncomingPaymentPostingJob>(q, "incoming-payment-posting", TimeSpan.FromSeconds(10));
            AddIntervalJob<ReservationCleanupJob>(q, "reservation-cleanup", TimeSpan.FromMinutes(1), startDelay: TimeSpan.FromSeconds(30));

            // Queued emails (password resets, api/email/queue). Always declared; Email:Enabled is read
            // on each pass, and with email off the pass leaves the queue alone.
            AddIntervalJob<EmailQueueJob>(q, EmailQueueJob.JobName, TimeSpan.FromMinutes(1), startDelay: TimeSpan.FromSeconds(45));

            // Receipts vans signed offline, on their way to ZIMRA. Frequent because the deadline is the
            // fiscal day's automatic close, not end of day — a receipt still queued when its day closes is
            // one that never reaches ZIMRA at all.
            AddIntervalJob<VanSalesSignedReceiptIngestJob>(
                q, "van-sales-signed-receipt-ingest", TimeSpan.FromMinutes(2), startDelay: TimeSpan.FromMinutes(1));
            AddIntervalJob<SalesOrderReconciliationJob>(q, "sales-order-reconciliation", TimeSpan.FromMinutes(2), startDelay: TimeSpan.FromMinutes(1));

            // Rebuilds the POD reports people are actually using before their snapshots lapse, so a
            // 6-to-64-second rebuild is not paid for by whoever opens the page next. Does nothing
            // when nobody has asked for one recently, which is most of the day.
            AddIntervalJob<PodReportWarmJob>(
                q, "pod-report-warm", TimeSpan.FromMinutes(5), startDelay: TimeSpan.FromMinutes(2));

            if (sap.Enabled)
            {
                // Once, a few minutes after each start, on whichever node takes it: it used to run
                // inline before the node was marked ready. See SalesOrderCardNameBackfillJob.
                q.AddJob<SalesOrderCardNameBackfillJob>(job => job
                    .WithIdentity(SalesOrderCardNameBackfillJob.JobName)
                    .StoreDurably());
                AddStartupTrigger(
                    services,
                    SalesOrderCardNameBackfillJob.JobName,
                    SalesOrderCardNameBackfillJob.StartupTriggerName,
                    SalesOrderCardNameBackfillJob.StartupDelay);
            }

            // Tells a shop's or vending till that SAP has booked a transfer into its warehouse, however
            // the transfer was raised. See AnnounceTransferArrivalsHandler.
            if (sap.Enabled)
            {
                AddIntervalJob<TransferArrivalAlertJob>(
                    q, TransferArrivalAlertJob.JobName, TimeSpan.FromMinutes(2), startDelay: TimeSpan.FromMinutes(2));
            }

            // Watches the rate SAP books ZiG documents at: changes, re-keyed days, and the day the keyed
            // rates run out. See ExchangeRateMonitor.
            if (sap.Enabled && exchangeRateMonitor.Enabled)
            {
                AddIntervalJob<ExchangeRateMonitorJob>(
                    q,
                    ExchangeRateMonitorJob.JobName,
                    TimeSpan.FromMinutes(Math.Max(1, exchangeRateMonitor.IntervalMinutes)),
                    startDelay: TimeSpan.FromMinutes(2));
            }

            // The sales reports' gross profit is read from a copy of SAP's booked invoice cost, never
            // from SAP during a page load. The copy is made after hours only (see the job's Schedule): its
            // reads were among those the Service Layer hangs on in the day. Same trigger key as the old
            // 5-minute interval trigger, so the stored trigger is replaced rather than left firing.
            if (sap.Enabled)
            {
                AddCronJob<SaleInvoiceCostSyncJob>(q, "sale-invoice-cost-sync", SaleInvoiceCostSyncJob.Schedule);
            }

            if (sap.Enabled && creditNoteSync.Enabled)
            {
                AddIntervalJob<CreditNoteProjectionSyncJob>(
                    q,
                    "credit-note-projection-sync",
                    TimeSpan.FromMinutes(Math.Max(1, creditNoteSync.PollIntervalMinutes)),
                    startDelay: TimeSpan.FromSeconds(45));
            }

            // Files with ZIMRA the SAP credit memos nothing else has: a memo keyed straight into B1 reaches
            // the platform only if someone prints it. It reads the projection above, so it needs it on.
            if (sap.Enabled && creditNoteSync.Enabled && creditNoteFiscalisation.Enabled)
            {
                AddIntervalJob<SapCreditNoteFiscalisationJob>(
                    q,
                    "sap-credit-note-fiscalisation",
                    TimeSpan.FromMinutes(Math.Max(1, creditNoteFiscalisation.IntervalMinutes)),
                    startDelay: TimeSpan.FromMinutes(3));
            }

            // Files again the SAP invoices whose fiscalisation failed. Nothing else retries them: the attempt
            // after an invoice is created is its only one, and an outage left every invoice it touched owed.
            if (sap.Enabled && invoiceFiscalisationRetry.Enabled)
            {
                AddIntervalJob<InvoiceFiscalisationRetryJob>(
                    q,
                    "invoice-fiscalisation-retry",
                    TimeSpan.FromMinutes(Math.Max(1, invoiceFiscalisationRetry.IntervalMinutes)),
                    startDelay: TimeSpan.FromMinutes(4));
            }

            // Reads back the receipts of SAP invoices and credit notes whose fiscalisation failed, whoever's attempt it
            // was, and records the ones the device holds. It never files, so it takes what the passes above must not.
            if (fiscalReceiptPickup.Enabled)
            {
                AddIntervalJob<FiscalReceiptPickupJob>(
                    q,
                    FiscalReceiptPickupJob.JobName,
                    TimeSpan.FromMinutes(Math.Max(1, fiscalReceiptPickup.IntervalMinutes)),
                    startDelay: TimeSpan.FromMinutes(5));
            }

            // No master-data sync is scheduled. The price catalogue, special prices, item VAT groups and
            // item UoM resolutions are pulled from SAP only when an admin runs them from Web → Settings →
            // Data Sync (POST api/price/sync, api/price/special-prices/sync, api/sync/item-tax-groups and
            // api/sync/item-uoms). They were a
            // 4-hourly job and 03:45 and 03:30 CAT jobs; with those gone, QuartzStoredJobReconciler
            // deletes their stored triggers at the next start.

            if (healthAlert.Enabled)
            {
                AddIntervalJob<SystemFailureAlertJob>(q, "system-failure-alert",
                    TimeSpan.FromMinutes(Math.Max(1, healthAlert.CheckIntervalMinutes)),
                    startDelay: TimeSpan.FromSeconds(30));
            }

            // Time-of-day jobs → cron triggers evaluated in CAT.

            // The telematics fleet list: which vehicles exist and what each tracker can measure.
            // Nightly because it changes when a truck is bought, sold or sent to the workshop, and
            // once after a start so the registration picker on /van-sales/routes is populated on a
            // fresh deployment rather than empty until the following morning. One request either way.
            if (cartrack.Enabled)
            {
                AddCronJob<CartrackFleetSyncJob>(q, CartrackFleetSyncJob.JobName, "0 15 3 * * ?");

                AddStartupTrigger(
                    services,
                    CartrackFleetSyncJob.JobName,
                    CartrackFleetSyncJob.StartupTriggerName,
                    CartrackFleetSyncJob.StartupDelay);

                // The day rollup's nightly pass: a slice of backfill until the history is in,
                // yesterday in full, and the reconciliation window. Every per-vehicle request is
                // made here, once per date. 02:30 so a complete yesterday is waiting in the morning.
                AddCronJob<CartrackDayRollupJob>(q, CartrackDayRollupJob.JobName, "0 30 2 * * ?");

                // And hourly through the trading day only, reading today's movement — two
                // fleet-wide requests a pass, so the morning's departures show up without paying
                // per van every hour. Nothing overnight: the fleet is parked. Same job key as the
                // nightly pass, deliberately: DisallowConcurrentExecution is enforced per key, so
                // on a separate key the two would race to upsert the same rows.
                AddCronTriggerForJob(
                    q,
                    CartrackDayRollupJob.JobName,
                    CartrackDayRollupJob.HourlyTriggerName,
                    BuildIntradayRollupCron(cartrack));

                // Temperature readings are the one telematics table that is evidence rather than a
                // projection, so it grows until something trims it. Weekly, Sunday 03:45, clear of
                // the fleet sync and the nightly rollup.
                AddCronJob<CartrackTemperatureRetentionJob>(
                    q, CartrackTemperatureRetentionJob.JobName, "0 45 3 ? * SUN");
            }

            if (dailyStock.EnableAutoStockFetch)
            {
                AddCronJob<DailyStockSnapshotJob>(q, DailyStockSnapshotJob.JobName, BuildDailyCron(dailyStock.StockFetchTimeCAT, "07:00"));

                // And once shortly after every start, for the fetch a restart interrupted or a downtime
                // skipped. It fetches only warehouses without a finished snapshot, so on a normal start
                // it reads the database once and does nothing. See DailyStockSnapshotJob.
                AddStartupTrigger(services, DailyStockSnapshotJob.JobName, DailyStockSnapshotJob.StartupTriggerName, DailyStockSnapshotJob.StartupDelay);

                // The retry for a snapshot that finished without its unbatched half. It uses the same job
                // key as the morning run, so it waits for that run instead of reading SAP beside it.
                // With nothing flagged, a pass costs one database query.
                if (dailyStock.UnbatchedRetryMinutes > 0)
                {
                    AddIntervalTriggerForJob<DailyStockSnapshotJob>(
                        q,
                        DailyStockSnapshotJob.JobName,
                        DailyStockSnapshotJob.UnbatchedRetryTriggerName,
                        TimeSpan.FromMinutes(dailyStock.UnbatchedRetryMinutes),
                        startDelay: DailyStockSnapshotJob.StartupDelay);
                }

                // Gated on the same setting: without a morning snapshot there is no ledger to
                // compare, so the comparison would find nothing to say. Hourly rather than
                // continuous because it reads SAP, and it asks only about items the day has moved.
                AddIntervalJob<StockLedgerDivergenceJob>(
                    q,
                    "stock-ledger-divergence",
                    TimeSpan.FromHours(1),
                    startDelay: TimeSpan.FromMinutes(10));

                // Straight after the morning fetch, so the day's figure is taken against a fresh
                // position rather than in the middle of trading. It is a trend, not an alarm: what
                // matters is the number a week from now compared with the number today.
                AddCronJob<NegativeStockCensusJob>(
                    q, "negative-stock-census", BuildDailyCron(dailyStock.StockFetchTimeCAT, "07:00"));
            }

            if (dailyStock.EnableAutoConsolidation)
            {
                AddCronJob<EndOfDayConsolidationJob>(q, "end-of-day-consolidation", BuildDailyCron(dailyStock.EndOfDayTimeCAT, "16:45"));
            }

            // Van sales post one invoice per ZIMRA receipt rather than being consolidated, so they run as
            // their own job and are filtered out of the consolidation above. Two triggers on one job: the
            // main run, and a mop-up for vans that only regained signal afterwards. Re-running is safe —
            // each sale posts under its own U_Van_saleorder and SAP is asked for it first.
            if (vanSalesPosting.Enabled)
            {
                AddCronJob<VanSalesEndOfDayPostingJob>(
                    q, "van-sales-eod-posting", BuildDailyCron(vanSalesPosting.PostingTimeCAT, "18:00"));

                // A trigger on the 18:00 job, for the reason given below for the interval trigger. It was
                // once a job of its own, "van-sales-eod-mopup", which the stored-job reconciler now deletes.
                AddCronTriggerForJob(
                    q, "van-sales-eod-posting", "van-sales-mopup", BuildDailyCron(vanSalesPosting.MopUpTimeCAT, "19:30"));

                // Since van sales fiscalise on the handset and are held rather than posted on the
                // request, waiting for the evening would leave SAP knowing nothing about a trading day
                // until it was over. This posts through the day.
                //
                // Attached as a second trigger on the 18:00 job rather than as a job of its own, and the
                // distinction matters: DisallowConcurrentExecution is enforced per job key, so a separate
                // key could run alongside the evening pass. Ninety minutes apart that was theoretical;
                // every half hour it is not, and two runs posting one sale at once could both ask SAP for
                // the van_order, both be told it does not exist, and both create it.
                if (vanSalesPosting.IntervalMinutes > 0)
                {
                    AddIntervalTriggerForJob<VanSalesEndOfDayPostingJob>(
                        q,
                        "van-sales-eod-posting",
                        "van-sales-interval-posting",
                        TimeSpan.FromMinutes(vanSalesPosting.IntervalMinutes),
                        // Past the startup rush, and long enough after a restart that handsets have had a
                        // chance to upload before the first pass looks for work.
                        startDelay: TimeSpan.FromMinutes(5));
                }
            }

            // Shop till and vending sales post one invoice each, like van sales, and are filtered out of
            // the consolidation above by the same source-system test. The interval is much shorter than
            // the van one: a till fiscalises, prints and hands over the receipt while the sale exists
            // only here, so every minute it is not in SAP is a minute the two disagree about what the
            // shop has sold.
            //
            // Registered whenever SAP is on, with no flag of its own. A flag here would be a way to
            // strand money: the sources it claims are excluded from the consolidation unconditionally,
            // so turning the job off would leave those sales fiscalised, refused by the 18:00 run and
            // picked up by nothing, silently. A source has exactly one route or it has none.
            if (sap.Enabled)
            {
                // Signs the sales that were stored unsigned — vending, which prints nothing and so has
                // no reason to hold a request open while the platform works. Registered next to the
                // posting job because it feeds it: the posting service only takes sales that have
                // fiscalised, so a vending sale this never reaches never reaches SAP either.
                //
                // Its own job key, unlike the two posting triggers, because it is a different piece of
                // work — and it must run whether or not a posting pass is in flight. AddIntervalJob
                // rather than AddIntervalTriggerForJob: the latter only adds a trigger, and one
                // pointing at a key no job was declared under never fires at all.
                if (desktopSalePosting.FiscalisationIntervalSeconds > 0)
                {
                    AddIntervalJob<DesktopSaleFiscalisationJob>(
                        q,
                        "desktop-sale-fiscalisation",
                        TimeSpan.FromSeconds(desktopSalePosting.FiscalisationIntervalSeconds),
                        startDelay: TimeSpan.FromMinutes(1));
                }

                // Raises the SAP credit memos that fiscal credits are still owed. Its own job key
                // rather than a second trigger on the posting job, because it is different work: that
                // job's DisallowConcurrentExecution exists to stop two passes invoicing one sale, and
                // sharing its key would make every credit wait behind a posting pass for no reason.
                // The guard that matters here is its own — two passes must not raise one memo twice —
                // and that is per key too.
                //
                // Registered unconditionally with SAP, like the posting job: a credit taken before its
                // sale posts is owned by this and by nothing else, so an off switch would be a way to
                // leave ZIMRA and SAP permanently disagreeing about a return.
                if (desktopSalePosting.IntervalSeconds > 0)
                {
                    AddIntervalJob<DesktopCreditSapPostingJob>(
                        q,
                        "desktop-credit-sap-posting",
                        TimeSpan.FromSeconds(desktopSalePosting.IntervalSeconds),
                        // Behind the posting pass: the commonest thing a credit waits for is its sale
                        // reaching SAP, so there is nothing to gain by asking first.
                        startDelay: TimeSpan.FromMinutes(3));
                }

                AddCronJob<DesktopSalePostingJob>(
                    q, "desktop-sale-posting", BuildDailyCron(desktopSalePosting.SweepTimeCAT, "20:00"));

                // Tells the admins when a till sale is stuck before SAP while its units are held off
                // the shelf, and before and when that hold ends. Declared whenever posting is: the
                // StuckSaleAlertAfterHours setting is the off switch, read on every pass.
                AddIntervalJob<DesktopSaleStockHoldAlertJob>(
                    q, DesktopSaleStockHoldAlertJob.JobName, TimeSpan.FromHours(1), startDelay: TimeSpan.FromMinutes(5));

                if (desktopSalePosting.IntervalSeconds > 0)
                {
                    // Second trigger on the same job key, for the reason spelled out above: the guard
                    // against posting one sale twice is DisallowConcurrentExecution, and Quartz enforces
                    // it per key. A key of its own would let the interval pass and the evening sweep run
                    // together, both ask SAP for the same reference, both be told it does not exist, and
                    // both create it.
                    AddIntervalTriggerForJob<DesktopSalePostingJob>(
                        q,
                        "desktop-sale-posting",
                        "desktop-sale-interval-posting",
                        TimeSpan.FromSeconds(desktopSalePosting.IntervalSeconds),
                        startDelay: TimeSpan.FromMinutes(2));
                }

                // One incoming payment per business partner per day, settling every till, vending and
                // consolidated invoice posted before the cut-off. Nothing else settles these invoices.
                // Registered whether or not payments are on: the on/off switch is a SystemConfigs row an
                // admin flips from Web -> Settings, and the job reads it at the start of every run, so a
                // change takes effect without a restart. Off, it posts nothing and invoices stay open.
                AddCronJob<DailyIncomingPaymentJob>(
                    q, "daily-incoming-payment", BuildDailyCron(desktopSalePosting.DailyPaymentTimeCAT, "17:00"));

                // The vans' run, on the same key so it never overlaps the shops' or a retry.
                AddCronTriggerForJob(
                    q,
                    "daily-incoming-payment",
                    "daily-incoming-payment-vans",
                    BuildDailyCron(desktopSalePosting.VanDailyPaymentTimeCAT, "20:00"));

                if (desktopSalePosting.DailyPaymentRetryMinutes > 0)
                {
                    // Same key as the 17:00 trigger, so a retry and the 17:00 pass never run together.
                    // It also covers a 17:00 firing a node restart swallowed, since the cron trigger's
                    // misfire policy is to do nothing.
                    AddIntervalTriggerForJob<DailyIncomingPaymentJob>(
                        q,
                        "daily-incoming-payment",
                        "daily-incoming-payment-retry",
                        TimeSpan.FromMinutes(desktopSalePosting.DailyPaymentRetryMinutes),
                        startDelay: TimeSpan.FromMinutes(5));
                }

                // Tells people when a daily payment is cancelled in SAP, which leaves its invoices unpaid.
                // A key of its own: it only reads SAP, and must not hold up a payment pass.
                if (desktopSalePosting.CancelledPaymentCheckMinutes > 0)
                {
                    AddIntervalJob<CancelledDailyPaymentJob>(
                        q,
                        CancelledDailyPaymentJob.JobName,
                        TimeSpan.FromMinutes(desktopSalePosting.CancelledPaymentCheckMinutes),
                        startDelay: TimeSpan.FromMinutes(3));
                }
            }

            // The step that actually gets a van's stamped receipts to ZIMRA: close the fiscal day, package
            // it, upload it. Off until a device has been through the sequence by hand once, because the two
            // operations it performs cannot be undone at FDMS.
            //
            // Two triggers, one job key, for the reason given twice above — DisallowConcurrentExecution is
            // per key, and these two schedules must never overlap on one fiscal day. The hourly one is not a
            // second close: a day is only eligible once its opening date is behind today, or the configured
            // close time has passed, or the taxpayer's maximum hours are up. What it buys is the duration
            // warning arriving while there is still day left to act on, and a half-finished day being picked
            // up in an hour rather than tomorrow.
            //
            // Turning this off removes the job from the declared set, and QuartzStoredJobReconciler deletes
            // the stored trigger at the next startup — the store is clustered and durable, so nothing else
            // would.
            if (fiscalisation.Enabled && fiscalisation.FiscalDay.AutoCloseEnabled)
            {
                AddCronJob<FiscalDayLifecycleJob>(
                    q, "fiscal-day-lifecycle", BuildDailyCron(fiscalisation.FiscalDay.CloseAtLocalTime, "20:30"));

                AddIntervalTriggerForJob<FiscalDayLifecycleJob>(
                    q,
                    "fiscal-day-lifecycle",
                    "fiscal-day-lifecycle-watch",
                    TimeSpan.FromHours(1),
                    // Past the startup rush, and long enough after a restart that the receipt ingest has had
                    // a pass at draining whatever arrived while this node was down.
                    startDelay: TimeSpan.FromMinutes(10));
            }

            // There is deliberately no scheduled low-stock sweep. One ran here at 07:30 and was removed:
            // most of what it found was items sitting at zero that nobody intends to restock, and it
            // wrote thousands of warnings a morning. The low-stock report stays available on demand.

            // After the day's invoicing and payments are in, so the balances it reports are the
            // ones tomorrow's orders will actually be measured against.
            if (sap.Enabled && creditLimit.Enabled && creditLimit.EveningReviewEnabled)
            {
                AddCronJob<CreditLimitReviewJob>(q, "credit-limit-review", BuildDailyCron(creditLimit.ReviewTimeCAT, "19:15"));
            }

            // Always declared: whether the weekly and monthly reviews go out is switched in Settings and
            // read on every run, and with both off the job sends nothing.
            AddCronJob<DesktopSalesReviewEmailJob>(q, DesktopSalesReviewEmailJob.JobName, "0 0 7 * * ?");

            // The management email across shops, vending and vans. Always declared for the same reason;
            // half an hour after the review so the two never read SAP's margins at once.
            AddCronJob<SalesPerformanceEmailJob>(q, SalesPerformanceEmailJob.JobName, "0 30 7 * * ?");

            // The shop and vending sales tracker against the month's targets. Always declared, switched in
            // its page and read on every run. The job's own trigger sends the final monthly report, a quarter
            // of an hour after the management email so the two never read the month's sales at once; the
            // second sends the daily tracker, the month to today, at the end of the trading day. One job, so
            // the two never run at once.
            AddCronJob<SalesTrackerEmailJob>(q, SalesTrackerEmailJob.JobName, SalesTrackerEmailJob.MonthlySchedule);
            AddCronTriggerForJob(q, SalesTrackerEmailJob.JobName, SalesTrackerEmailJob.DailyTriggerName, SalesTrackerEmailJob.DailySchedule);

            // The sales rep budgets to yesterday, from SAP's invoices less credit notes. Always declared,
            // switched in its page and read on every run; at 08:00, after the morning management emails.
            AddCronJob<RepBudgetEmailJob>(q, RepBudgetEmailJob.JobName, RepBudgetEmailJob.Schedule);

            // Yesterday's van and shop sales on WhatsApp. Declared on every node for the same reason as the
            // emails, and off until an admin saves it on. A pass on a node without the gateway sends nothing
            // and leaves the numbers for the next quarter hour.
            AddCronJob<DailySalesWhatsAppJob>(q, DailySalesWhatsAppJob.JobName, DailySalesWhatsAppJob.Schedule);

            // Nightly at 04:15, clear of the telematics passes (02:30, 03:15, Sunday 03:45) and long
            // before trading. What each table keeps is listed in the job.
            AddCronJob<DatabaseRetentionJob>(q, DatabaseRetentionJob.JobName, "0 15 4 * * ?");

            // Customer documents on WhatsApp. Declared from appsettings alone — never from whether this
            // node has OpenWA configured, which lives in its own web.config: a node declaring the job
            // differently would have QuartzStoredJobReconciler delete it for the whole cluster. A pass
            // on a node without the gateway claims nothing and leaves the sending to one with it.
            if (customerDocuments.Enabled)
            {
                AddIntervalJob<CustomerDocumentDeliveryJob>(
                    q,
                    CustomerDocumentDeliveryJob.JobName,
                    TimeSpan.FromSeconds(Math.Max(15, customerDocuments.SendIntervalSeconds)),
                    startDelay: TimeSpan.FromMinutes(3));
            }

            // The producer of automatic sends. Both switches are appsettings, so every node declares
            // it alike; it needs no gateway, only SAP.
            if (customerDocuments.Enabled && sap.Enabled)
            {
                AddIntervalJob<CustomerInvoiceScanJob>(
                    q,
                    CustomerInvoiceScanJob.JobName,
                    TimeSpan.FromSeconds(Math.Max(30, customerDocuments.InvoiceScanIntervalSeconds)),
                    startDelay: TimeSpan.FromMinutes(4));
            }
        });

        // Before Quartz's own hosted service, so this node knows whether the cluster holds a newer
        // build before the first trigger can fire rather than one heartbeat later.
        services.AddSingleton(BuildStampProvider.FromAssembly());
        services.AddSingleton<ClusterBuildRegistry>();
        services.AddHostedService<ClusterNodeHeartbeatService>();

        services.AddQuartzHostedService(options =>
        {
            options.WaitForJobsToComplete = true;
            options.AwaitApplicationStarted = true;
        });

        // The store is durable and clustered, so a job that stops being declared above — flag off,
        // or deleted — would otherwise keep firing from the rows an earlier build wrote. Registered
        // after the scheduler's own hosted service so the declared set is in the store before the
        // sweep compares against it.
        services.AddHostedService<QuartzStoredJobReconciler>();

        return services;
    }

    private static void AddIntervalJob<TJob>(
        IServiceCollectionQuartzConfigurator quartz,
        string name,
        TimeSpan interval,
        TimeSpan? startDelay = null)
        where TJob : IJob
    {
        var jobKey = new JobKey(name);
        quartz.AddJob<TJob>(job => job.WithIdentity(jobKey).StoreDurably());
        quartz.AddTrigger(trigger =>
        {
            trigger.ForJob(jobKey)
                .WithIdentity($"{name}-trigger")
                .WithSimpleSchedule(schedule => schedule
                    .WithInterval(interval)
                    .RepeatForever()
                    .WithMisfireHandlingInstructionNextWithRemainingCount());

            if (startDelay is { } delay && delay > TimeSpan.Zero)
            {
                trigger.StartAt(DateTimeOffset.UtcNow.Add(delay));
            }
            else
            {
                trigger.StartNow();
            }
        });
    }

    /// <summary>
    /// Adds a repeating trigger to a job that has already been declared elsewhere in this method.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="AddIntervalJob{TJob}"/> this does not declare the job, because declaring it
    /// twice under one key is what it is avoiding. Quartz enforces
    /// <see cref="DisallowConcurrentExecutionAttribute"/> per job key, so two schedules that must never
    /// overlap have to hang off the same key — which is the whole reason this helper exists.
    ///
    /// The caller is responsible for having registered <paramref name="jobName"/> first; a trigger
    /// pointing at a key no job was declared under simply never fires.
    /// </remarks>
    private static void AddIntervalTriggerForJob<TJob>(
        IServiceCollectionQuartzConfigurator quartz,
        string jobName,
        string triggerName,
        TimeSpan interval,
        TimeSpan? startDelay = null)
        where TJob : IJob
    {
        var jobKey = new JobKey(jobName);

        quartz.AddTrigger(trigger =>
        {
            trigger.ForJob(jobKey)
                .WithIdentity($"{triggerName}-trigger")
                .WithSimpleSchedule(schedule => schedule
                    .WithInterval(interval)
                    .RepeatForever()
                    // A run that overruns its slot skips the missed firings rather than queueing them:
                    // catching up would stack passes over the same sales to no purpose.
                    .WithMisfireHandlingInstructionNextWithRemainingCount());

            if (startDelay is { } delay && delay > TimeSpan.Zero)
            {
                trigger.StartAt(DateTimeOffset.UtcNow.Add(delay));
            }
            else
            {
                trigger.StartNow();
            }
        });
    }

    /// <summary>
    /// A second cron schedule for a job already registered under <paramref name="jobName"/>.
    /// </summary>
    private static void AddCronTriggerForJob(
        IServiceCollectionQuartzConfigurator quartz,
        string jobName,
        string triggerName,
        string cronExpression)
    {
        quartz.AddTrigger(trigger => trigger
            .ForJob(new JobKey(jobName))
            .WithIdentity($"{triggerName}-trigger")
            .WithCronSchedule(cronExpression, cron => cron
                .InTimeZone(CatTimeZone)
                .WithMisfireHandlingInstructionDoNothing()));
    }

    private static void AddCronJob<TJob>(
        IServiceCollectionQuartzConfigurator quartz,
        string name,
        string cronExpression)
        where TJob : IJob
    {
        var jobKey = new JobKey(name);
        quartz.AddJob<TJob>(job => job.WithIdentity(jobKey).StoreDurably());
        quartz.AddTrigger(trigger => trigger
            .ForJob(jobKey)
            .WithIdentity($"{name}-trigger")
            .WithCronSchedule(cronExpression, cron => cron
                .InTimeZone(CatTimeZone)
                .WithMisfireHandlingInstructionDoNothing()));
    }

    /// <summary>
    /// A trigger that fires <paramref name="jobName"/> once, <paramref name="delay"/> after this process
    /// starts.
    /// </summary>
    /// <remarks>
    /// Re-declared on every start, so its start time is always this start's. A future start time rather
    /// than StartNow: StartNow is already in the past by the time the scheduler starts, which is how a
    /// FireNow misfire policy comes to fire a trigger twice. Should startup itself run past the start
    /// time, FireNow still fires it — once, there being no second fire time for a trigger that does not
    /// repeat.
    /// </remarks>
    private static void AddStartupTrigger(
        IServiceCollection services,
        string jobName,
        string triggerName,
        TimeSpan delay)
    {
        // Straight onto QuartzOptions, which is where the container's own AddTrigger records triggers
        // and what the scheduler is built from. The container configurator's builder type cannot be made
        // outside it, and going this way lets a test build the very same trigger.
        services.Configure<QuartzOptions>(options =>
            options.AddTrigger(trigger => ConfigureStartupTrigger(trigger, jobName, triggerName, delay)));
    }

    /// <summary>
    /// The startup trigger's whole definition, apart from the container, so a test can run exactly this
    /// on a scheduler of its own.
    /// </summary>
    internal static TriggerBuilder ConfigureStartupTrigger(
        TriggerBuilder trigger,
        string jobName,
        string triggerName,
        TimeSpan delay) =>
        trigger
            .ForJob(new JobKey(jobName))
            .WithIdentity(triggerName)
            .StartAt(DateTimeOffset.UtcNow.Add(delay))
            .WithSimpleSchedule(schedule => schedule
                .WithRepeatCount(0)
                .WithMisfireHandlingInstructionFireNow());

    private static string BuildDailyCron(string timeCat, string fallback)
    {
        if (!TimeSpan.TryParse(timeCat, out var time))
        {
            TimeSpan.TryParse(fallback, out time);
        }

        return $"0 {time.Minutes} {time.Hours} * * ?";
    }

    /// <summary>
    /// Ten past the hour, every <see cref="CartrackSettings.IntradayRollupEveryHours"/> hours
    /// across <see cref="CartrackSettings.EffectiveIntradayWindow"/>, CAT.
    /// </summary>
    internal static string BuildIntradayRollupCron(CartrackSettings settings)
    {
        var (from, to) = settings.EffectiveIntradayWindow;
        var every = Math.Max(1, settings.IntradayRollupEveryHours);

        return every == 1 ? $"0 10 {from}-{to} * * ?" : $"0 10 {from}-{to}/{every} * * ?";
    }

    private static TimeZoneInfo ResolveCatTimeZone()
    {
        foreach (var id in new[] { "South Africa Standard Time", "Africa/Johannesburg", "Africa/Harare" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                // Try the next identifier.
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("CAT", TimeSpan.FromHours(2), "CAT", "CAT");
    }
}
