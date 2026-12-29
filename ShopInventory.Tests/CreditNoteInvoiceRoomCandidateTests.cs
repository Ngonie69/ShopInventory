using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Features.CreditNotes;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// The invoice room asks SAP which of the customer's credit notes may be against the invoice and reads
/// only those whole, where it used to read every credit note of the customer since the invoice. It must
/// weigh exactly the credit notes it weighed before: one missed lets a draft credit more than is left,
/// and ZIMRA then refuses it after it is in SAP.
/// </summary>
public class CreditNoteInvoiceRoomCandidateTests
{
    private const string Customer = "SPA059";
    private static readonly Invoice TheInvoice = new()
    {
        DocEntry = 77001, DocNum = 5501, DocDate = "2026-11-09T00:00:00Z", CardCode = Customer,
        DocTotal = 1000m, DocCurrency = "USD"
    };

    /// <summary>The invoices SAP holds, found by number when a credit note names one in Customer Ref. No.</summary>
    private static readonly List<Invoice> Invoices =
    [
        TheInvoice,
        new() { DocEntry = 77002, DocNum = 4400, DocDate = "2026-11-02T00:00:00Z", CardCode = Customer, DocTotal = 500m, DocCurrency = "USD" },
        new() { DocEntry = 77003, DocNum = 15501, DocDate = "2026-11-12T00:00:00Z", CardCode = Customer, DocTotal = 800m, DocCurrency = "USD" },
        new() { DocEntry = 78001, DocNum = 55010, DocDate = "2026-11-10T00:00:00Z", CardCode = "SPA060", DocTotal = 300m, DocCurrency = "USD" },
        new() { DocEntry = 78002, DocNum = 5501, DocDate = "2026-11-09T00:00:00Z", CardCode = "SPA060", DocTotal = 300m, DocCurrency = "USD" },
        new() { DocEntry = 79001, DocNum = 661791, DocDate = "2026-02-10T00:00:00Z", CardCode = ExampleStores, DocTotal = 1120.35m, DocCurrency = "USD" },
        new() { DocEntry = 79002, DocNum = 830777, DocDate = "2026-11-12T00:00:00Z", CardCode = ExampleStores, DocTotal = 355.05m, DocTotalFc = 10651.41m, DocCurrency = "ZiG" }
    ];

    private const string ExampleStores = "CUS900";

    [Fact]
    public async Task The_narrow_read_weighs_the_same_credit_notes_as_reading_them_all()
    {
        var weighedAny = 0;
        var readWhole = 0;
        var heldInSap = 0;

        for (var seed = 1; seed <= 300; seed++)
        {
            var held = Population(new Random(seed), 40);
            var sap = new Sap(held);

            var room = await ReadRoom(sap);
            var narrow = room!.EarlierCreditNotes.Select(note => note.DocEntry).ToList();

            // What the room weighed when it read every credit note of the customer since the invoice.
            var everyOne = await CreditNoteInvoiceRoom.EarlierCreditsAgainstAsync(
                sap.Client, TheInvoice, Sap.AsTheCustomerReadReturnsThem(held, Customer, From, To), CancellationToken.None);
            var whole = everyOne.Select(note => note.DocEntry).ToList();

            Assert.True(whole.SequenceEqual(narrow), $"Seed {seed}: reading them all weighs [{string.Join(", ", whole)}], the narrow read [{string.Join(", ", narrow)}].");
            Assert.Equal(0, sap.CustomerReads);

            weighedAny += whole.Count > 0 ? 1 : 0;
            readWhole += sap.ReadWhole.Count;
            heldInSap += held.Count;
        }

        // A comparison of empty answers would pass for the wrong reason, and one that read everything whole
        // would prove nothing about the narrowing.
        Assert.True(weighedAny > 200, $"Only {weighedAny} of 300 populations had a credit note against the invoice.");
        Assert.True(readWhole < heldInSap / 3, $"Read {readWhole} of {heldInSap} credit notes whole.");
    }

    /// <summary>The cases the rule turns on, one each, so a failure names the case.</summary>
    [Theory]
    [InlineData("5501", null, true)]
    [InlineData(" 5501 ", null, true)]
    [InlineData("005501", null, true)]
    [InlineData("15501", null, false)]
    [InlineData("55010", null, false)]
    [InlineData("5501A", null, false)]
    [InlineData("INV 5501", null, false)]
    [InlineData("5502", null, false)]
    [InlineData(null, 77001, true)]
    [InlineData("4400", 77001, false)]
    [InlineData("15501", 77001, false)]
    [InlineData("INV 5501", 77001, true)]
    [InlineData(null, 77002, false)]
    public async Task A_credit_note_is_weighed_when_and_only_when_reading_them_all_weighs_it(string? numAtCard, int? copiedFrom, bool weighed)
    {
        var note = Note(90001, numAtCard, copiedFrom is int entry ? [Line(13, entry)] : [Line(-1, null)]);
        var sap = new Sap([note]);

        var room = await ReadRoom(sap);
        var everyOne = await CreditNoteInvoiceRoom.EarlierCreditsAgainstAsync(sap.Client, TheInvoice, [note], CancellationToken.None);

        Assert.Equal(weighed, everyOne.Count == 1);
        Assert.Equal(weighed, room!.EarlierCreditNotes.Count == 1);
    }

    [Fact]
    public async Task Only_the_credit_notes_that_may_be_against_the_invoice_are_read_whole()
    {
        var others = Enumerable.Range(1, 200)
            .Select(i => Note(80000 + i, i % 3 == 0 ? $"{4000 + i}" : null, [Line(13, 77002)]))
            .ToList();
        var copied = Note(90001, null, [Line(13, 77001), Line(13, 77001, 1)]);
        var named = Note(90002, "5501", [Line(-1, null)]);
        var namesALongerNumber = Note(90003, "15501", [Line(-1, null)]);
        var sap = new Sap([.. others, copied, named, namesALongerNumber]);

        var room = await ReadRoom(sap);

        Assert.Equal([90001, 90002, 90003], sap.ReadWhole);
        Assert.Equal([90001, 90002], room!.EarlierCreditNotes.Select(note => note.DocEntry));
        Assert.Equal(0, sap.CustomerReads);
    }

    [Fact]
    public async Task The_query_binds_the_customer_the_invoice_date_and_the_invoice()
    {
        var sap = new Sap([]);

        await ReadRoom(sap, cardCode: " SPA059 ");

        var asked = Assert.Single(sap.Queries);
        Assert.Equal(CreditNoteInvoiceRoom.CandidateQueryCode, asked.Code);
        Assert.Equal(CreditNoteInvoiceRoom.CandidateSql, asked.Sql);
        Assert.Equal(CreditNoteInvoiceRoom.CandidateReadBudget, asked.Budget);
        Assert.Equal(Customer, asked.Parameters["cardCode"]);
        Assert.Equal("2026-11-09", asked.Parameters["fromDate"]);
        Assert.Equal(DateTime.UtcNow.Date.AddYears(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), asked.Parameters["toDate"]);
        Assert.Equal("%5501%", asked.Parameters["reference"]);
        Assert.Equal("77001", asked.Parameters["invoiceEntry"]);
    }

    [Fact]
    public async Task With_no_credit_note_against_the_invoice_none_is_read_whole()
    {
        var sap = new Sap([Note(80001, "4400", [Line(13, 77002)])]);

        var room = await ReadRoom(sap);

        Assert.Empty(room!.EarlierCreditNotes);
        Assert.Empty(sap.ReadWhole);
        Assert.DoesNotContain(nameof(ISAPServiceLayerClient.GetCreditNotesByDocEntriesAsync), sap.Calls);
    }

    public static TheoryData<string> Refusals => ["refused", "timed out", "no DocEntry"];

    /// <summary>
    /// The query is new to SAP, and the room refuses an add it cannot weigh. Should SAP refuse the query or
    /// stall on it, the room reads every credit note of the customer as it used to, and weighs the same ones.
    /// </summary>
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task When_the_query_fails_every_credit_note_of_the_customer_is_read_instead(string how)
    {
        var held = Population(new Random(7), 40);
        var sap = new Sap(held)
        {
            QueryFails = how switch
            {
                "refused" => new SapReadFailedException(System.Net.HttpStatusCode.BadRequest, "701 Invalid parameterized expression"),
                "timed out" => new TimeoutException("SAP did not answer SQL query 'CN_ROOM_CANDIDATES' within 20 seconds."),
                _ => null
            },
            RowWithNoDocEntry = how == "no DocEntry"
        };

        var room = await ReadRoom(sap);

        var everyOne = await CreditNoteInvoiceRoom.EarlierCreditsAgainstAsync(
            sap.Client, TheInvoice, Sap.AsTheCustomerReadReturnsThem(held, Customer, From, To), CancellationToken.None);
        Assert.NotEmpty(everyOne);
        Assert.Equal(everyOne.Select(note => note.DocEntry), room!.EarlierCreditNotes.Select(note => note.DocEntry));
        Assert.Equal(1, sap.CustomerReads);
        Assert.Empty(sap.ReadWhole);
    }

    [Fact]
    public async Task When_reading_them_all_fails_too_the_room_cannot_be_read()
    {
        var sap = new Sap([])
        {
            QueryFails = new HttpRequestException("SAP is not answering"),
            CustomerReadFails = true
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => ReadRoom(sap));
    }

    [Fact]
    public async Task A_cancelled_read_is_not_retried_as_a_read_of_them_all()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var sap = new Sap([]) { QueryFails = new OperationCanceledException(cancelled.Token) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadRoom(sap, cancellationToken: cancelled.Token));
        Assert.Equal(0, sap.CustomerReads);
    }

    /// <summary>
    /// The SQL as the model in <see cref="Sap"/> runs it. Should the statement change, the model has to change
    /// with it, or the comparison above proves nothing about what SAP is sent.
    /// </summary>
    [Fact]
    public void The_query_is_the_one_the_model_runs()
    {
        var where = CreditNoteInvoiceRoom.CandidateSql[CreditNoteInvoiceRoom.CandidateSql.IndexOf("WHERE", StringComparison.Ordinal)..];

        Assert.Equal(
            """
            WHERE T1."CardCode" = :cardCode
              AND T1."DocDate" >= :fromDate
              AND T1."DocDate" <= :toDate
              AND (T1."NumAtCard" LIKE :reference OR T0."BaseEntry" = :invoiceEntry)
            ORDER BY T1."DocEntry"
            """.ReplaceLineEndings("\n"),
            where.ReplaceLineEndings("\n").TrimEnd());
        Assert.Contains("FROM RIN1 T0\nINNER JOIN ORIN T1\n        ON T1.\"DocEntry\" = T0.\"DocEntry\"", CreditNoteInvoiceRoom.CandidateSql.ReplaceLineEndings("\n"));
    }

    /// <summary>Each bound value is declared once in the statement, and the statement declares no other.</summary>
    [Fact]
    public void The_query_declares_exactly_the_values_it_is_given()
    {
        var declared = Regex.Matches(CreditNoteInvoiceRoom.CandidateSql, @":(\w+)").Select(match => match.Groups[1].Value).ToList();
        var given = CreditNoteInvoiceRoom.CandidateParameters(Customer, TheInvoice, From, To).Keys;

        Assert.Equal(declared.Distinct().Count(), declared.Count);
        Assert.Equal(given.Order(), declared.Order());

        // What SAP's validator refuses on this path (see ExecuteParameterisedSqlQueryAsync).
        Assert.DoesNotContain("||", CreditNoteInvoiceRoom.CandidateSql);
        Assert.DoesNotContain("TO_DATE", CreditNoteInvoiceRoom.CandidateSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BETWEEN", CreditNoteInvoiceRoom.CandidateSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" IN ", CreditNoteInvoiceRoom.CandidateSql, StringComparison.OrdinalIgnoreCase);
    }

    // ── What ZIMRA shows credited ────────────────────────────────────────────────

    /// <summary>
    /// Invoice 661791 on 29 December 2026: REVMax filed it, nobody registered it, and REVMax's credit note 37787 took
    /// all of it. SAP's two memos come to 749.69, and the page said 370.66 was left.
    /// </summary>
    [Fact]
    public async Task An_unregistered_REVMax_invoice_credited_in_full_at_ZIMRA_has_nothing_left()
    {
        var console = new CreditStandingConsole(("661791", CreditStandingConsole.CreditedInFullAtZimra));

        var room = await ReadExampleStoresRoom(console);

        Assert.Equal([("661791", "USD", "1120.35")], console.Asked);
        Assert.Equal(749.69m, room.CreditedInSapOnly);
        Assert.Equal(1120.35m, room.AlreadyCredited);
        Assert.Equal(0m, room.Left);
        Assert.False(room.Admits(new SAPCreditNote { DocTotal = 370.66m, DocCurrency = "USD" }));
        Assert.Equal(
            "invoice 661791, filed by REVMax before the fiscal console, is USD 1,120.35, and ZIMRA already shows USD 1,120.35 credited "
            + "against it. Nothing is left to credit on it.",
            CreditNoteInvoiceRoom.Standing(room));
        Assert.Equal([CreditNoteInvoiceRoom.OtherCreditsAtZimra], CreditNoteInvoiceRoom.CreditLabels(room));
        Assert.Null(room.PlatformNote);
    }

    /// <summary>
    /// The unlisted amount may be the SAP memos the platform does not list, so the larger of the two counts beside the
    /// credits it does list, and never their sum.
    /// </summary>
    [Theory]
    [InlineData(0, 749.69, 370.66)]
    [InlineData(500, 749.69, 370.66)]
    [InlineData(749.69, 749.69, 370.66)]
    [InlineData(749.70, 749.70, 370.65)]
    [InlineData(900, 900, 220.35)]
    public async Task The_larger_of_ZIMRAs_unlisted_credit_and_SAPs_memos_is_counted(double unlisted, double credited, double left)
    {
        var room = await ReadExampleStoresRoom(Standing((decimal)unlisted));

        Assert.Equal((decimal)credited, room.AlreadyCredited);
        Assert.Equal((decimal)left, room.Left);
    }

    [Fact]
    public async Task SAP_memos_larger_than_the_unlisted_credit_are_named_as_before()
    {
        var room = await ReadExampleStoresRoom(Standing(500m, new PlatformCredit("3180-59000", 59000, 100m, FiledByRevMax: true)));

        // 100.00 the platform lists, and SAP's 749.69 rather than ZIMRA's 500.00.
        Assert.Equal(849.69m, room.AlreadyCredited);
        Assert.Equal(
            "invoice 661791, filed by REVMax before the fiscal console, is USD 1,120.35, and credit notes 3180-59000 (filed by REVMax), "
            + "60001, 60002 have already credited USD 849.69 of it. Only USD 270.66 is left to credit.",
            CreditNoteInvoiceRoom.Standing(room));
        Assert.Equal(["3180-59000 (filed by REVMax)", "60001", "60002"], CreditNoteInvoiceRoom.CreditLabels(room));
    }

    /// <summary>A memo the platform lists is not among the ones the unlisted amount is weighed against.</summary>
    [Fact]
    public async Task What_ZIMRA_shows_names_the_credit_notes_known_to_be_in_it()
    {
        var room = await ReadExampleStoresRoom(Standing(500m, new PlatformCredit("60001", 60001, 400m, FiledByRevMax: false)));

        // 400.00 listed; of the rest, ZIMRA's 500.00 rather than the 349.69 of memo 60002.
        Assert.Equal(900m, room.AlreadyCredited);
        Assert.Equal(
            "invoice 661791, filed by REVMax before the fiscal console, is USD 1,120.35, and ZIMRA already shows USD 900.00 credited "
            + "against it, credit note 60001 included. Only USD 220.35 is left to credit.",
            CreditNoteInvoiceRoom.Standing(room));
        Assert.Equal(["60001", CreditNoteInvoiceRoom.OtherCreditsAtZimra], CreditNoteInvoiceRoom.CreditLabels(room));
    }

    /// <summary>A platform without the change ignores the invoice's currency and total, and its figure is weighed as it always was.</summary>
    [Fact]
    public async Task An_old_consoles_answers_are_weighed_as_before()
    {
        var notFound = await ReadExampleStoresRoom(new CreditStandingConsole(("661791", CreditStandingConsole.OldConsoleNotFound)));

        Assert.Equal((749.69m, 370.66m), (notFound.AlreadyCredited, notFound.Left));
        Assert.Equal(
            "invoice 661791 is USD 1,120.35, and credit notes 60001, 60002 have already credited USD 749.69 of it. "
            + "Only USD 370.66 is left to credit.",
            CreditNoteInvoiceRoom.Standing(notFound));
        Assert.Contains("no legacy original is registered", notFound.PlatformNote);

        var registered = await ReadExampleStoresRoom(new CreditStandingConsole(("661791", CreditStandingConsole.OldConsoleRegistered)));

        // 400.00 is memo 60001, which the platform lists; 60002's 349.69 is added to it.
        Assert.Equal((749.69m, 370.66m), (registered.AlreadyCredited, registered.Left));
        Assert.Equal(
            "invoice 661791, filed by REVMax before the fiscal console, is USD 1,120.35, and credit notes 3180-60001 (filed by REVMax), "
            + "60002 have already credited USD 749.69 of it. Only USD 370.66 is left to credit.",
            CreditNoteInvoiceRoom.Standing(registered));
        Assert.Null(registered.PlatformNote);
    }

    /// <summary>A figure ZIMRA's page is not in is still the best there is, and may be short: the drawer says why.</summary>
    [Fact]
    public async Task A_figure_ZIMRAs_page_could_not_be_read_for_says_so()
    {
        const string unread = "What ZIMRA shows credited against the invoice could not be read just now.";

        var room = await ReadExampleStoresRoom(Standing(0m) with { Detail = unread });

        Assert.Equal(749.69m, room.AlreadyCredited);
        Assert.Equal(unread, room.PlatformNote);
    }

    /// <summary>SAP keeps a ZiG invoice's own total in its foreign total, and its USD value beside it.</summary>
    [Fact]
    public async Task A_ZiG_invoice_is_asked_about_with_its_total_in_ZiG()
    {
        var console = new CreditStandingConsole();

        await ReadRoom(new Sap([]), ExampleStores, console.Reader(), copiedFrom: 79002);

        Assert.Equal([("830777", "ZiG", "10651.41")], console.Asked);
    }

    private static PlatformCreditStanding Standing(decimal unlisted, params PlatformCredit[] listed) => new(
        PlatformCreditStanding.LegacyOrigin, "USD", 1120.35m, listed.Sum(credit => credit.Amount) + unlisted, listed, null, unlisted);

    /// <summary>The room on invoice 661791, with SAP's two live memos against it: 60001 for 400.00 and 60002 for 349.69.</summary>
    private static async Task<CreditNoteInvoiceRoom.Room> ReadExampleStoresRoom(IPlatformCreditStanding platform)
    {
        var first = Note(90001, "661791", [Line(-1, null)]);
        first.DocTotal = -400m;
        var second = Note(90002, null, [Line(13, 79001)]);
        second.DocTotal = -349.69m;
        first.CardCode = second.CardCode = ExampleStores;

        return (await ReadRoom(new Sap([first, second]), ExampleStores, platform, copiedFrom: 79001))!;
    }

    private static Task<CreditNoteInvoiceRoom.Room> ReadExampleStoresRoom(CreditStandingConsole console) => ReadExampleStoresRoom(console.Reader());

    private static Task<CreditNoteInvoiceRoom.Room> ReadExampleStoresRoom(PlatformCreditStanding standing) =>
        ReadExampleStoresRoom(StubProxy.For<IPlatformCreditStanding>((_, _) => Task.FromResult<PlatformCreditStanding?>(standing)));

    private static readonly DateTime From = new(2026, 11, 9);
    private static DateTime To => DateTime.UtcNow.Date.AddYears(1);

    private static Task<CreditNoteInvoiceRoom.Room?> ReadRoom(
        Sap sap,
        string cardCode = Customer,
        IPlatformCreditStanding? platform = null,
        int copiedFrom = 77001,
        CancellationToken cancellationToken = default) =>
        CreditNoteInvoiceRoom.ReadAsync(
            sap.Client,
            platform ?? StubProxy.For<IPlatformCreditStanding>((_, _) => Task.FromResult<PlatformCreditStanding?>(null)),
            new SAPCreditNote
            {
                DocEntry = 88123, CardCode = cardCode, DocTotal = 100m, DocCurrency = "USD",
                DocumentLines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 1, BaseType = 13, BaseEntry = copiedFrom }]
            },
            NullLogger.Instance,
            cancellationToken);

    /// <summary>
    /// A customer's credit notes in SAP, mixed the ways the rule has to tell apart: numbers in Customer
    /// Ref. No. that are, contain, or only start like the invoice's; lines copied from it, from another
    /// invoice, or from a document of another type that shares its DocEntry; cancelled and cancelling
    /// ones; other currencies, other customers, and dates either side of the invoice's. Among them, four
    /// times as many as those of the customer's credit notes against its other invoices, as a busy
    /// customer's are mostly.
    /// </summary>
    private static List<SAPCreditNote> Population(Random random, int count) =>
        [
            .. Mixed(random, count),
            .. Enumerable.Range(1, count * 4).Select(i => Note(
                70000 + i,
                random.Next(3) == 0 ? $"{4400 + random.Next(3) * 1000}" : null,
                [Line(13, random.Next(2) == 0 ? 77002 : 77003)]))
        ];

    private static List<SAPCreditNote> Mixed(Random random, int count)
    {
        string?[] references = [null, null, null, "", "5501", " 5501", "005501", "5501 ", "15501", "55010", "5501A", "INV 5501", "5502", "4400", "55 01"];
        (int? Type, int? Entry)[] bases = [(13, 77001), (13, 77001), (13, 77002), (13, 77003), (17, 77001), (15, 77001), (-1, null), (null, 77001), (13, null), (13, 78001)];
        string[] customers = [Customer, Customer, Customer, Customer, "SPA060", "spa059"];
        string[] dates = ["2026-11-01T00:00:00Z", "2026-11-08T00:00:00Z", "2026-11-09T00:00:00Z", "2026-11-20T00:00:00Z", "2026-12-09T00:00:00Z"];

        return Enumerable.Range(1, count)
            .Select(i =>
            {
                var lines = Enumerable.Range(0, random.Next(1, 4))
                    .Select(line => bases[random.Next(bases.Length)])
                    .Select((link, line) => Line(link.Type, link.Entry, line))
                    .ToList();
                var note = Note(90000 + i, references[random.Next(references.Length)], lines);
                note.CardCode = customers[random.Next(customers.Length)];
                note.DocDate = dates[random.Next(dates.Length)];
                note.DocTotal = -random.Next(1, 500);
                note.DocCurrency = random.Next(6) == 0 ? "ZWG" : "USD";
                note.Cancelled = random.Next(8) == 0 ? "tYES" : "tNO";
                note.CancelStatus = random.Next(10) switch { 0 => "csCancellation", 1 => null, _ => "csNo" };
                return note;
            })
            .ToList();
    }

    private static SAPCreditNote Note(int docEntry, string? numAtCard, List<SAPCreditNoteLine> lines) => new()
    {
        DocEntry = docEntry,
        DocNum = docEntry - 30000,
        DocDate = "2026-11-20T00:00:00Z",
        CardCode = Customer,
        NumAtCard = numAtCard,
        DocTotal = -100m,
        DocCurrency = "USD",
        Cancelled = "tNO",
        CancelStatus = "csNo",
        DocumentLines = lines
    };

    private static SAPCreditNoteLine Line(int? baseType, int? baseEntry, int lineNum = 0) =>
        new() { LineNum = lineNum, ItemCode = "CHE011", Quantity = -1, BaseType = baseType, BaseEntry = baseEntry };

    /// <summary>
    /// SAP holding <paramref name="held"/>, answering the candidate query as HANA runs
    /// <see cref="CreditNoteInvoiceRoom.CandidateSql"/>, and the whole-customer read as the Service Layer
    /// filters it.
    /// </summary>
    private sealed class Sap(List<SAPCreditNote> held)
    {
        public Exception? QueryFails { get; init; }
        public bool RowWithNoDocEntry { get; init; }
        public bool CustomerReadFails { get; init; }

        public List<string> Calls { get; } = [];
        public List<(string Code, string Sql, IReadOnlyDictionary<string, string> Parameters, TimeSpan Budget)> Queries { get; } = [];
        public List<int> ReadWhole { get; } = [];
        public int CustomerReads { get; private set; }

        public ISAPServiceLayerClient Client => StubProxy.For<ISAPServiceLayerClient>((method, args) =>
        {
            lock (Calls)
            {
                Calls.Add(method.Name);
            }

            return method.Name switch
            {
                nameof(ISAPServiceLayerClient.GetInvoiceByDocEntryAsync)
                    => Task.FromResult(Invoices.FirstOrDefault(invoice => invoice.DocEntry == (int)args![0]!)),
                nameof(ISAPServiceLayerClient.GetInvoiceHeadersByDocNumAsync)
                    => Task.FromResult(Invoices.Where(invoice => invoice.DocNum == (int)args![0]!).ToList()),
                nameof(ISAPServiceLayerClient.ExecuteParameterisedSqlQueryWithBudgetAsync)
                    => Query((string)args![0]!, (string)args[2]!, (IReadOnlyDictionary<string, string>)args[3]!, (TimeSpan)args[4]!),
                nameof(ISAPServiceLayerClient.GetCreditNotesByDocEntriesAsync) => ReadByDocEntries((IEnumerable<int>)args![0]!),
                nameof(ISAPServiceLayerClient.GetCreditNotesByCustomerAsync) => ReadCustomer((string)args![0]!, (DateTime)args[1]!, (DateTime)args[2]!),
                _ => throw new InvalidOperationException($"{method.Name} was not expected.")
            };
        });

        private Task<List<Dictionary<string, object?>>> Query(string code, string sql, IReadOnlyDictionary<string, string> parameters, TimeSpan budget)
        {
            Queries.Add((code, sql, parameters, budget));
            if (QueryFails is not null)
            {
                return Task.FromException<List<Dictionary<string, object?>>>(QueryFails);
            }

            var rows = CreditNoteCandidateQueryModel.Rows(held, parameters);
            if (RowWithNoDocEntry)
            {
                rows.Add(new Dictionary<string, object?> { ["CreditNoteDocEntry"] = null });
            }

            return Task.FromResult(rows);
        }

        private Task<List<SAPCreditNote>> ReadByDocEntries(IEnumerable<int> entries)
        {
            var wanted = entries.ToList();
            ReadWhole.AddRange(wanted);
            return Task.FromResult(held.Where(note => wanted.Contains(note.DocEntry)).ToList());
        }

        private Task<List<SAPCreditNote>> ReadCustomer(string cardCode, DateTime from, DateTime to)
        {
            CustomerReads++;
            return CustomerReadFails
                ? Task.FromException<List<SAPCreditNote>>(new HttpRequestException("SAP is not answering"))
                : Task.FromResult(AsTheCustomerReadReturnsThem(held, cardCode, from, to));
        }

        /// <summary>
        /// <c>CardCode eq '…' and DocDate ge '…' and DocDate le '…'</c>, as
        /// <see cref="ISAPServiceLayerClient.GetCreditNotesByCustomerAsync(string, DateTime, DateTime, CancellationToken)"/> asks.
        /// </summary>
        public static List<SAPCreditNote> AsTheCustomerReadReturnsThem(IEnumerable<SAPCreditNote> held, string cardCode, DateTime from, DateTime to) =>
            held
                .Where(note => string.Equals(note.CardCode, cardCode, StringComparison.Ordinal))
                .Where(note => CreditNoteCandidateQueryModel.DateOf(note) is DateTime date && date >= from.Date && date <= to.Date)
                .ToList();
    }
}

/// <summary>
/// <see cref="CreditNoteInvoiceRoom.CandidateSql"/> as HANA runs it, over credit notes held in a test's SAP.
/// <see cref="CreditNoteInvoiceRoomCandidateTests.The_query_is_the_one_the_model_runs"/> pins the statement
/// this follows.
/// </summary>
internal static class CreditNoteCandidateQueryModel
{
    /// <summary>
    /// One row per line of each credit note the statement's WHERE keeps, as the RIN1/ORIN inner join
    /// returns them. HANA compares text case-sensitively, and a NULL Customer Ref. No. is LIKE nothing.
    /// With <paramref name="customerAndDates"/> off, the credit notes are taken as the customer's since the
    /// invoice already, as a fake that answers the whole-customer read with all it holds takes them.
    /// </summary>
    public static List<Dictionary<string, object?>> Rows(
        IEnumerable<SAPCreditNote> held,
        IReadOnlyDictionary<string, string> parameters,
        bool customerAndDates = true)
    {
        var from = DateTime.ParseExact(parameters["fromDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateTime.ParseExact(parameters["toDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var reference = Like(parameters["reference"]);
        var invoiceEntry = int.Parse(parameters["invoiceEntry"], CultureInfo.InvariantCulture);

        return held
            .Where(note => !customerAndDates || string.Equals(note.CardCode, parameters["cardCode"], StringComparison.Ordinal))
            .Where(note => !customerAndDates || (DateOf(note) is DateTime date && date >= from && date <= to))
            .SelectMany(note => (note.DocumentLines ?? [])
                .Where(line => (note.NumAtCard is string numAtCard && reference.IsMatch(numAtCard)) || line.BaseEntry == invoiceEntry)
                .Select(_ => new Dictionary<string, object?> { ["CreditNoteDocEntry"] = (long)note.DocEntry }))
            .ToList();
    }

    public static DateTime? DateOf(SAPCreditNote note) =>
        DateTime.TryParse(note.DocDate, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var date) ? date.Date : null;

    private static Regex Like(string pattern) =>
        new("^" + string.Concat(pattern.Select(c => c switch
        {
            '%' => ".*",
            '_' => ".",
            _ => Regex.Escape(c.ToString())
        })) + "$", RegexOptions.Singleline);
}
