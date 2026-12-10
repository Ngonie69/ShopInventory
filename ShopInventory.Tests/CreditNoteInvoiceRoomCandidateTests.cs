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
        new() { DocEntry = 78002, DocNum = 5501, DocDate = "2026-11-09T00:00:00Z", CardCode = "SPA060", DocTotal = 300m, DocCurrency = "USD" }
    ];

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

    private static readonly DateTime From = new(2026, 11, 9);
    private static DateTime To => DateTime.UtcNow.Date.AddYears(1);

    private static Task<CreditNoteInvoiceRoom.Room?> ReadRoom(Sap sap, string cardCode = Customer, CancellationToken cancellationToken = default) =>
        CreditNoteInvoiceRoom.ReadAsync(
            sap.Client,
            StubProxy.For<IPlatformCreditStanding>((_, _) => Task.FromResult<PlatformCreditStanding?>(null)),
            new SAPCreditNote
            {
                DocEntry = 88123, CardCode = cardCode, DocTotal = 100m, DocCurrency = "USD",
                DocumentLines = [new SAPCreditNoteLine { LineNum = 0, ItemCode = "CHE011", Quantity = 1, BaseType = 13, BaseEntry = 77001 }]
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
