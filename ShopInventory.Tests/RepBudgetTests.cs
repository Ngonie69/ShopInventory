using ClosedXML.Excel;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Data;
using ShopInventory.Features.RepBudgets;
using ShopInventory.Features.RepBudgets.Commands.ReadRepBudgetWorkbook;
using ShopInventory.Features.RepBudgets.Commands.SaveRepBudgetChain;
using ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetSetup;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The sales rep budgets: December 2026 to the 14th, as the key-account budget workbooks have it — Spar
/// Mabelreign's 7,468.29 budget is 3,372.78 to date — read from a workbook, saved, measured against SAP's
/// invoices less credit notes, and emailed to management and each rep.
/// </summary>
public sealed class RepBudgetTests : IDisposable
{
    private static readonly DateTime December = new(2026, 12, 1);
    private static readonly DateTime Fourteenth = new(2026, 12, 14);

    // Tuesday 15 December 2026, 08:00 CAT.
    private static readonly DateTimeOffset TuesdayMorning = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly FakeSales _sales = new();
    private readonly RecordingEmail _email = new();
    private readonly FixedClock _clock = new(TuesdayMorning);

    private readonly Guid _tsitsi = Guid.NewGuid();
    private readonly Guid _farai = Guid.NewGuid();

    public RepBudgetTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();
        _context.Users.AddRange(
            new User { Id = _tsitsi, Username = "tsitsi", FirstName = "Tsitsi", LastName = "M", Email = "tsitsi@example.com", PasswordHash = "x", Role = "SalesRep" },
            new User { Id = _farai, Username = "farai", FirstName = "Farai", Email = "farai@example.com", PasswordHash = "x", Role = "Cashier", AdditionalRoles = "[\"Sales\"]" },
            new User { Id = Guid.NewGuid(), Username = "cashier", PasswordHash = "x", Role = "Cashier" });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    // ── The figures ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BudgetToDateIsTheMonthsBudgetOverItsDaysTimesTheDaysGone()
    {
        // Spar Mabelreign, December: 7,468.29 budget, 763.20 actual to the 14th — the workbook's N4 and O4.
        var figures = RepBudgetReportBuilder.Figures(7468.29m, 763.20m, 120m, 50m, 6371.54m, 31, 14, 17);

        Assert.Equal(3372.78m, figures.BudgetToDate);
        Assert.Equal(763.20m - 3372.78m, figures.VarianceToDate);
        Assert.Equal(-6705.09m, figures.VarianceToBudget);
        Assert.Equal(22.6m, figures.PercentToDate);
        Assert.Equal(10.2m, figures.PercentOfBudget);
        Assert.Equal(Math.Round((7468.29m - 763.20m) / 17, 2), figures.RequiredPerDay);
        Assert.Equal(Math.Round(763.20m / 14 * 31, 2), figures.ProjectedMonth);
        Assert.Equal(6371.54m, figures.LastMonthActual);
    }

    [Fact]
    public void AStoreWithoutABudgetHasNoBudgetFiguresAndTheLastDayNeedsNothingMore()
    {
        var none = RepBudgetReportBuilder.Figures(null, 1890.80m, 0, 0, 0, 31, 14, 17);
        Assert.Null(none.BudgetToDate);
        Assert.Null(none.VarianceToDate);
        Assert.Null(none.PercentToDate);
        Assert.Null(none.RequiredPerDay);

        var met = RepBudgetReportBuilder.Figures(1000m, 1200m, 0, 0, 0, 31, 14, 17);
        Assert.Equal(0m, met.RequiredPerDay);

        var lastDay = RepBudgetReportBuilder.Figures(1000m, 900m, 0, 0, 0, 31, 31, 0);
        Assert.Null(lastDay.RequiredPerDay);
        Assert.Equal(1000m, lastDay.BudgetToDate);
    }

    [Fact]
    public void SalesAreInvoicesLessCreditNotesBeforeVat()
    {
        var sales = RepBudgetSales.Combine(
            [Row("c001", "1150.00", "150.00"), Row("C002", "230", "30")],
            [Row("C001", "115", "15"), Row("C003", "57.50", "7.50")]);

        Assert.Equal(1000m, sales["C001"].Invoiced);
        Assert.Equal(100m, sales["C001"].Credited);
        Assert.Equal(900m, sales["C001"].Net);
        Assert.Equal(200m, sales["C002"].Net);
        Assert.Equal(-50m, sales["C003"].Net);
    }

    [Fact]
    public void TheReportGroupsChainsUnderTheirRepsWithTheUnassignedLast()
    {
        var chains = new List<RepBudgetChainFact>
        {
            new(1, "Spar", 1, _tsitsi, [new(10, "Mabelreign", "SPA001", 1, 7468.29m), new(11, "Renkini", "SPA002", 2, null)]),
            new(2, "Bhola", 2, null, [new(20, "Msasa", null, 1, 7000m)]),
            new(3, "Food Lovers", 3, _tsitsi, [new(30, "Frugiparus Enterprises", "FRU001", 1, 164935.38m)])
        };
        var reps = new Dictionary<Guid, RepBudgetRepFact> { [_tsitsi] = new(_tsitsi, "Tsitsi M", "tsitsi@example.com") };
        var toDate = Sales(("SPA001", 763.20m), ("SPA002", 1890.80m), ("FRU001", 71716.51m));

        var report = RepBudgetReportBuilder.Build(Fourteenth, chains, reps, toDate, Sales(("SPA001", 100m)), Sales(), DateTime.UtcNow);

        Assert.Equal(["Tsitsi M", RepBudgetReportBuilder.UnassignedName], report.Reps.Select(rep => rep.Name));
        Assert.Equal(["Spar", "Food Lovers"], report.Reps[0].Chains.Select(chain => chain.Name));
        Assert.Equal(1, report.StoresWithoutCustomer);
        Assert.Equal(14, report.DaysElapsed);
        Assert.Equal(17, report.DaysRemaining);
        Assert.False(report.IsFinal);

        // A store without a budget adds to the sales, not to the budget.
        var spar = report.Reps[0].Chains[0].Total;
        Assert.Equal(7468.29m, spar.Budget);
        Assert.Equal(763.20m + 1890.80m, spar.ActualToDate);
        Assert.Equal(100m, spar.ActualOnDay);

        Assert.Equal(7468.29m + 164935.38m + 7000m, report.Total.Budget);
        Assert.Equal(763.20m + 1890.80m + 71716.51m, report.Total.ActualToDate);
    }

    // ── The workbook ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheWorkbookIsReadFromTheVisibleSheetsMonthColumnUpToTheTotal()
    {
        using var workbook = new XLWorkbook();
        var hidden = workbook.Worksheets.Add("Spar");
        hidden.Cell(4, 2).Value = "Spar";
        hidden.Cell(4, 3).Value = "Dec Budget";
        hidden.Cell(5, 2).Value = "Wrong";
        hidden.Cell(5, 3).Value = 1;
        hidden.Visibility = XLWorksheetVisibility.Hidden;

        var sheet = workbook.Worksheets.Add("Sheet1");
        sheet.Cell(3, 1).Value = "Spar";
        sheet.Cell(3, 2).Value = "Nov Budget";
        sheet.Cell(3, 3).Value = "Nov Actual ";
        sheet.Cell(3, 4).Value = "Dec Budget";
        sheet.Cell(3, 5).Value = "Dec Actual to 14/12";
        sheet.Cell(3, 6).Value = "Cum Budget";
        sheet.Cell(4, 1).Value = " Mabelreign";
        sheet.Cell(4, 4).Value = 7468.2929;
        sheet.Cell(4, 5).Value = 763.2;
        sheet.Cell(5, 1).Value = "Marondera  ";
        sheet.Cell(5, 4).Value = 10839.07;
        sheet.Cell(6, 1).Value = "N and R Enterprises Pvt Ltd Renkini";
        sheet.Cell(6, 5).Value = 1890.8;
        sheet.Cell(8, 1).Value = "Total";
        sheet.Cell(8, 4).Value = 99999;
        sheet.Cell(9, 1).Value = "After the total";

        var read = RepBudgetWorkbookReader.Read(Save(workbook), December);

        Assert.False(read.IsError);
        Assert.Equal("Sheet1", read.Value.SheetName);
        Assert.Equal("Spar", read.Value.ChainName);
        Assert.Equal("Dec Budget", read.Value.BudgetHeading);
        Assert.Equal("Dec Actual to 14/12", read.Value.ActualHeading);
        Assert.Equal(
            [("Mabelreign", (decimal?)7468.29m, (decimal?)763.20m), ("Marondera", 10839.07m, null), ("N and R Enterprises Pvt Ltd Renkini", null, 1890.80m)],
            read.Value.Lines.Select(line => (line.Label, line.Budget, line.SheetActual)));
    }

    [Fact]
    public void AWorkbookWithoutTheMonthsBudgetSaysSo()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Bhola");
        sheet.Cell(5, 1).Value = "Bhola Mega market";
        sheet.Cell(5, 2).Value = "Nov Bud";

        var read = RepBudgetWorkbookReader.Read(Save(workbook), December);

        Assert.True(read.IsError);
        Assert.Equal("RepBudgets.WorkbookNoBudgetColumn", read.FirstError.Code);
        Assert.True(RepBudgetWorkbookReader.Read(new MemoryStream([1, 2, 3]), December).IsError);
    }

    [Fact]
    public void AStoreNameFindsItsCustomerWithTheChainBreakingATie()
    {
        RepBudgetCustomer[] customers =
        [
            new("C1", "SPAR MUTARE"),
            new("C2", "TM MUTARE"),
            new("C3", "PICK N PAY ARUNDEL"),
            new("C4", "PICK N PAY ASCOT"),
            new("C5", "BHOLA WHITECLIFF USD"),
            new("C6", "BHOLA WHITECLIFF ZIG")
        ];

        var mutare = RepBudgetCustomerMatcher.Candidates("Mutare", "Spar", customers);
        Assert.Equal("C1", RepBudgetCustomerMatcher.Suggestion(mutare)?.CardCode);

        Assert.Equal("C3", RepBudgetCustomerMatcher.Suggestion(RepBudgetCustomerMatcher.Candidates("Pick n Pay Arundel ", "TM / Pick n Pay", customers))?.CardCode);
        Assert.Equal("C5", RepBudgetCustomerMatcher.Suggestion(RepBudgetCustomerMatcher.Candidates("Whiteclif USD", "Bhola Mega market", customers))?.CardCode);

        // Two customers as good as each other: offered, not chosen.
        var whitecliff = RepBudgetCustomerMatcher.Candidates("Whiteclif", "Bhola Mega market", customers);
        Assert.Equal(2, whitecliff.Count);
        Assert.Null(RepBudgetCustomerMatcher.Suggestion(whitecliff));

        Assert.Empty(RepBudgetCustomerMatcher.Candidates("Borrowdale", "Spar", customers));
    }

    [Fact]
    public async Task AnImportedWorkbookMatchesTheChainsStoresAndSuggestsTheRest()
    {
        var saved = await SaveAsync(null, "Spar", [new(null, "Mabelreign", "SPA001", 7000m)]);
        var chainId = saved.Chains.Single().Id;
        _sales.Customers = [new("SPA001", "SPAR MABELREIGN"), new("SPA002", "SPAR MARONDERA")];

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Sheet1");
        sheet.Cell(3, 1).Value = "Spar";
        sheet.Cell(3, 2).Value = "Dec Budget";
        sheet.Cell(4, 1).Value = "Mabelreign";
        sheet.Cell(4, 2).Value = 7468.29;
        sheet.Cell(5, 1).Value = "Marondera";
        sheet.Cell(5, 2).Value = 10839.07;
        sheet.Cell(6, 1).Value = "Unknown Town";
        sheet.Cell(6, 2).Value = 100;
        sheet.Cell(7, 1).Value = "Total";

        var handler = new ReadRepBudgetWorkbookHandler(_context, _sales, NullLogger<ReadRepBudgetWorkbookHandler>.Instance);
        var result = await handler.Handle(new ReadRepBudgetWorkbookCommand(Save(workbook).ToArray(), December, null), default);

        Assert.False(result.IsError);
        Assert.Equal(chainId, result.Value.ChainId);
        Assert.Equal(
            [("Mabelreign", "SPA001", ReadRepBudgetWorkbookHandler.MatchedStore), ("Marondera", "SPA002", ReadRepBudgetWorkbookHandler.MatchedSuggested), ("Unknown Town", null, ReadRepBudgetWorkbookHandler.MatchedNone)],
            result.Value.Rows.Select(row => (row.Label, row.CardCode, row.Match)));
        Assert.NotNull(result.Value.Rows[0].StoreId);
    }

    // ── Saving ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SavingAChainSetsTheMonthsBudgetsAndADroppedStoreKeepsItsHistory()
    {
        var first = await SaveAsync(null, "Spar", [new(null, " Mabelreign ", "spa001", 7468.29m), new(null, "Marondera", "SPA002", 10839.07m)], _tsitsi);
        var chain = first.Chains.Single();
        Assert.Equal("Tsitsi M", chain.RepName);
        Assert.Equal(["Mabelreign", "Marondera"], chain.Stores.Select(store => store.Label));
        Assert.Equal("SPA001", chain.Stores[0].CardCode);

        // November's budget stays as it was when December's is replaced.
        _context.RepBudgetMonths.Add(new RepBudgetMonthEntity { StoreId = chain.Stores[1].Id, Month = December.AddMonths(-1), Budget = 9628.18m });
        await _context.SaveChangesAsync();

        var second = await SaveAsync(chain.Id, "Spar", [new(chain.Stores[0].Id, "Mabelreign", "SPA001", 8000m)], _tsitsi);
        var stores = second.Chains.Single().Stores;
        Assert.Equal(["Mabelreign"], stores.Select(store => store.Label));
        Assert.Equal(8000m, stores[0].Budget);

        var dropped = await _context.RepBudgetStores.AsNoTracking().Include(store => store.Budgets).SingleAsync(store => store.Label == "Marondera");
        Assert.False(dropped.IsActive);
        Assert.Equal([December.AddMonths(-1)], dropped.Budgets.Select(budget => budget.Month));

        // Listed again by name, the dropped store comes back with its history.
        var third = await SaveAsync(chain.Id, "Spar", [new(chain.Stores[0].Id, "Mabelreign", "SPA001", 8000m), new(null, "MARONDERA", "SPA002", 11000m)], _tsitsi);
        Assert.Equal(dropped.Id, third.Chains.Single().Stores[1].Id);
        Assert.Equal(9628.18m, third.Chains.Single().Stores[1].PreviousBudget);
    }

    [Fact]
    public async Task ACustomerCanOnlyCountForOneStore()
    {
        await SaveAsync(null, "Spar", [new(null, "Mutare", "C1", 1000m)]);

        var otherChain = await Handler().Handle(Command(null, "TM / Pick n Pay", [new(null, "TM Mutare", "c1", 500m)]), default);
        Assert.True(otherChain.IsError);
        Assert.Equal("RepBudgets.CustomerRepeated", otherChain.FirstError.Code);

        var sameChain = await Handler().Handle(Command(null, "Bhola", [new(null, "A", "C9", 1m), new(null, "B", "C9", 1m)]), default);
        Assert.Equal("RepBudgets.CustomerRepeated", sameChain.FirstError.Code);

        var repeated = await Handler().Handle(Command(null, "Bhola", [new(null, "Msasa", null, 1m), new(null, "msasa", null, 1m)]), default);
        Assert.Equal("RepBudgets.StoreRepeated", repeated.FirstError.Code);

        var negative = await Handler().Handle(Command(null, "Bhola", [new(null, "Msasa", null, -1m)]), default);
        Assert.Equal("RepBudgets.BudgetOutOfRange", negative.FirstError.Code);

        var taken = await Handler().Handle(Command(null, "spar", []), default);
        Assert.Equal("RepBudgets.ChainNameTaken", taken.FirstError.Code);
    }

    [Fact]
    public async Task TheSetupOffersTheUsersInARepRole()
    {
        var setup = await new GetRepBudgetSetupHandler(_context, _sales)
            .Handle(new GetRepBudgetSetupQuery(December), default);

        Assert.Equal(["Farai", "Tsitsi M"], setup.Value.Reps.Select(rep => rep.Name));
        Assert.True(setup.Value.CustomersAvailable);
    }

    [Fact]
    public async Task TheSetupAndASaveNeverWaitOnSapForTheCustomerNames()
    {
        _sales.Customers = [new("SPA001", "SPAR MABELREIGN")];
        _sales.Kept = false;

        var saved = await SaveAsync(null, "Spar", [new(null, "Mabelreign", "SPA001", 7000m)]);
        var setup = await new GetRepBudgetSetupHandler(_context, _sales).Handle(new GetRepBudgetSetupQuery(December), default);

        Assert.Equal(0, _sales.CustomerReads);
        Assert.False(saved.CustomersAvailable);
        Assert.False(setup.Value.CustomersAvailable);
        var store = Assert.Single(Assert.Single(setup.Value.Chains).Stores);
        Assert.Equal(("SPA001", null, 7000m), (store.CardCode, store.CardName, store.Budget));

        _sales.Kept = true;
        var named = await new GetRepBudgetSetupHandler(_context, _sales).Handle(new GetRepBudgetSetupQuery(December), default);

        Assert.True(named.Value.CustomersAvailable);
        Assert.Equal("SPAR MABELREIGN", named.Value.Chains.Single().Stores.Single().CardName);
        Assert.Equal(0, _sales.CustomerReads);
    }

    [Fact]
    public async Task CallersAskingForTheCustomersTogetherShareOneSapRead()
    {
        var release = new TaskCompletionSource<List<Dictionary<string, object?>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var sap = StubProxy.For<ISAPServiceLayerClient>((method, _) =>
        {
            Assert.Equal(nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryWithBudgetAsync), method.Name);
            Interlocked.Increment(ref reads);
            return release.Task;
        });
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        // Two scopes, as two requests are: the page's setup and its customer list, or two admins.
        var first = new RepBudgetSales(sap, cache).CustomersAsync(default);
        var second = new RepBudgetSales(sap, cache).CustomersAsync(default);
        Assert.Null(new RepBudgetSales(sap, cache).CachedCustomers());

        release.SetResult([new() { ["CardCode"] = "spa001", ["CardName"] = " SPAR MABELREIGN " }]);
        var lists = await Task.WhenAll(first, second);

        Assert.Equal(1, reads);
        Assert.All(lists, list => Assert.Equal([new RepBudgetCustomer("SPA001", "SPAR MABELREIGN")], list));
        Assert.Same(lists[0], new RepBudgetSales(sap, cache).CachedCustomers());
    }

    // ── The report ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARepReadsOnlyTheirOwnChains()
    {
        await SeedTwoRepsAsync();

        var everyone = await Report().Handle(new GetRepBudgetReportQuery(Fourteenth), default);
        Assert.Equal(["Farai", "Tsitsi M"], everyone.Value.Reps.Select(rep => rep.Name));
        Assert.Equal(763.20m + 23268.84m, everyone.Value.Total.ActualToDate);
        Assert.Equal(6371.54m, everyone.Value.Reps[1].Chains[0].Stores[0].Figures.LastMonthActual);

        var own = await Report().Handle(new GetRepBudgetReportQuery(Fourteenth, _tsitsi), default);
        Assert.Equal(["Spar"], own.Value.Reps.SelectMany(rep => rep.Chains).Select(chain => chain.Name));

        var nobody = await Report().Handle(new GetRepBudgetReportQuery(Fourteenth, Guid.Empty), default);
        Assert.Empty(nobody.Value.Reps);
    }

    [Fact]
    public async Task SapNotAnsweringIsSaidPlainly()
    {
        await SeedTwoRepsAsync();
        _sales.Throw = new TimeoutException("budget spent");

        var result = await Report().Handle(new GetRepBudgetReportQuery(Fourteenth), default);

        Assert.True(result.IsError);
        Assert.Equal("RepBudgets.SapNotAnswering", result.FirstError.Code);
    }

    // ── The email ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheEmailGoesToManagementWholeAndToEachRepCutToTheirChains()
    {
        await SeedTwoRepsAsync();
        await ScheduleAsync(enabled: true, sendToReps: true, "boss@example.com, tsitsi@example.com");

        var result = await Email().Handle(new SendRepBudgetEmailCommand(Scheduled: true), default);

        Assert.False(result.IsError);
        Assert.Equal(Fourteenth, result.Value.AsOf);
        Assert.Equal(["boss@example.com", "tsitsi@example.com", "farai@example.com"], result.Value.Sent);

        // Tsitsi is on the management list, so she gets the whole report, once.
        var farai = _email.Sent.Single(sent => sent.To == "farai@example.com");
        Assert.Contains("TM / Pick n Pay", farai.Body);
        Assert.DoesNotContain("Mabelreign", farai.Body);
        Assert.Contains("FARAI&#39;S CHAINS", farai.Body);

        var boss = _email.Sent.Single(sent => sent.To == "boss@example.com");
        Assert.Contains("Mabelreign", boss.Body);
        Assert.Contains("Pick n Pay Arundel", boss.Body);
        Assert.StartsWith("Rep budgets to Mon 14 Dec 2026", boss.Subject);

        using var attached = new XLWorkbook(new MemoryStream(boss.Attachments.Single().content));
        Assert.Equal(["Summary", "TM Pick n Pay", "Spar"], attached.Worksheets.Select(sheet => sheet.Name));

        var again = await Email().Handle(new SendRepBudgetEmailCommand(Scheduled: true), default);
        Assert.True(again.Value.Skipped);
        Assert.Equal("it has already been sent", again.Value.Reason);
    }

    [Fact]
    public async Task TheScheduledEmailWaitsUntilSwitchedOn()
    {
        await SeedTwoRepsAsync();

        var off = await Email().Handle(new SendRepBudgetEmailCommand(Scheduled: true), default);
        Assert.True(off.Value.Skipped);
        Assert.Empty(_email.Sent);

        // By hand to an address given: the whole report to it alone.
        var byHand = await Email().Handle(new SendRepBudgetEmailCommand(Scheduled: false, Fourteenth, ["check@example.com"], "admin"), default);
        Assert.Equal(["check@example.com"], byHand.Value.Sent);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private async Task SeedTwoRepsAsync()
    {
        await SaveAsync(null, "Spar", [new(null, "Mabelreign", "SPA001", 7468.29m)], _tsitsi);
        await SaveAsync(null, "TM / Pick n Pay", [new(null, "Pick n Pay Arundel", "PNP001", 44000m)], _farai);
        _sales.Set(December, Fourteenth, Sales(("SPA001", 763.20m), ("PNP001", 23268.84m), ("ELSE01", 5m)));
        _sales.Set(new DateTime(2026, 11, 1), new DateTime(2026, 11, 30), Sales(("SPA001", 6371.54m)));
    }

    private async Task ScheduleAsync(bool enabled, bool sendToReps, string recipients)
    {
        var handler = new UpdateRepBudgetEmailScheduleHandler(_context, StubProxy.For<IAuditService>((_, _) => Task.CompletedTask), NullLogger<UpdateRepBudgetEmailScheduleHandler>.Instance);
        var result = await handler.Handle(new UpdateRepBudgetEmailScheduleCommand("admin", enabled, sendToReps, [recipients]), default);
        Assert.False(result.IsError);
    }

    private async Task<RepBudgetSetup> SaveAsync(int? chainId, string name, List<RepBudgetStoreInput> stores, Guid? rep = null)
    {
        var result = await Handler().Handle(Command(chainId, name, stores, rep), default);
        Assert.False(result.IsError, result.IsError ? result.FirstError.Description : null);
        return result.Value;
    }

    private static SaveRepBudgetChainCommand Command(int? chainId, string name, List<RepBudgetStoreInput> stores, Guid? rep = null) =>
        new(chainId, name, rep, null, true, December, stores, "admin");

    private SaveRepBudgetChainHandler Handler() =>
        new(_context, _sales, StubProxy.For<IAuditService>((_, _) => Task.CompletedTask), NullLogger<SaveRepBudgetChainHandler>.Instance);

    private GetRepBudgetReportHandler Report() =>
        new(_context, _sales, NullLogger<GetRepBudgetReportHandler>.Instance, _clock);

    private SendRepBudgetEmailHandler Email() =>
        new(_context, new ReportMediator(Report()), _email, StubProxy.For<IAuditService>((_, _) => Task.CompletedTask),
            NullLogger<SendRepBudgetEmailHandler>.Instance, _clock);

    private static Dictionary<string, object?> Row(string code, string total, string vat) =>
        new() { ["CardCode"] = code, ["DocTotal"] = total, ["VatSum"] = vat };

    private static IReadOnlyDictionary<string, RepBudgetCustomerSales> Sales(params (string Code, decimal Net)[] rows) =>
        rows.ToDictionary(row => row.Code, row => new RepBudgetCustomerSales(row.Code, row.Net, 0m), StringComparer.Ordinal);

    private static MemoryStream Save(XLWorkbook workbook)
    {
        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    private sealed class FakeSales : IRepBudgetSales
    {
        private readonly Dictionary<(DateTime, DateTime), IReadOnlyDictionary<string, RepBudgetCustomerSales>> _ranges = [];

        public IReadOnlyList<RepBudgetCustomer> Customers { get; set; } = [];

        public Exception? Throw { get; set; }

        public void Set(DateTime from, DateTime to, IReadOnlyDictionary<string, RepBudgetCustomerSales> sales) => _ranges[(from, to)] = sales;

        public Task<IReadOnlyDictionary<string, RepBudgetCustomerSales>> SalesAsync(DateTime from, DateTime to, CancellationToken cancellationToken) =>
            Throw is { } failure
                ? Task.FromException<IReadOnlyDictionary<string, RepBudgetCustomerSales>>(failure)
                : Task.FromResult(_ranges.GetValueOrDefault((from.Date, to.Date)) ?? new Dictionary<string, RepBudgetCustomerSales>());

        public Task<IReadOnlyList<RepBudgetCustomer>> CustomersAsync(CancellationToken cancellationToken)
        {
            CustomerReads++;
            return Task.FromResult(Customers);
        }

        /// <summary>Whether a read is kept; false stands for SAP not yet read, or slow.</summary>
        public bool Kept { get; set; } = true;

        public int CustomerReads { get; private set; }

        public IReadOnlyList<RepBudgetCustomer>? CachedCustomers() => Kept ? Customers : null;
    }

    /// <summary>Answers the one query the email sends.</summary>
    private sealed class ReportMediator(GetRepBudgetReportHandler report) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is GetRepBudgetReportQuery query
                ? (Task<TResponse>)(object)report.Handle(query, cancellationToken)
                : throw new NotSupportedException(request.GetType().Name);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingEmail : IEmailService
    {
        public List<(string To, string Subject, string Body, List<(byte[] content, string fileName, string mimeType)> Attachments)> Sent { get; } = [];

        public Task<bool> SendEmailAsync(
            string toEmail, string subject, string body,
            List<(byte[] content, string fileName, string mimeType)>? attachments = null,
            string[]? ccEmails = null, CancellationToken cancellationToken = default)
        {
            Sent.Add((toEmail, subject, body, attachments ?? []));
            return Task.FromResult(true);
        }

        public Task<DTOs.EmailSentResponseDto> SendEmailAsync(DTOs.SendEmailRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> SendSharedEmailAsync(IReadOnlyList<string> to, IReadOnlyList<string> cc, IReadOnlyList<string> bcc, string subject, string body, List<(byte[] content, string fileName, string mimeType)>? attachments = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DTOs.EmailSentResponseDto> SendEmailFromTemplateAsync(string templateName, Dictionary<string, string> parameters, List<string> to, string subject, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task QueueEmailAsync(DTOs.SendEmailRequest request, string? category = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DTOs.EmailSentResponseDto> TestEmailConfigurationAsync(string toEmail, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
