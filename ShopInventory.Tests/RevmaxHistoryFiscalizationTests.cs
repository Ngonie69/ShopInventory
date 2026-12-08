using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Models.Revmax;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// Once the platform files everything, REVMax still holds what it filed before. Nothing it holds may be
/// filed a second time on the platform, and only REVMax can credit its own receipts.
/// </summary>
public sealed class RevmaxHistoryFiscalizationTests
{
    private const int OurRevmaxDevice = 22862;
    private static readonly DateTime LastFilingDate = new(2026, 9, 30);
    private static readonly DateTime BeforeTheSwitch = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Production overrides nothing under Revmax__, so the shipped file is what runs, and every test below
    /// is written against this date. Null asked REVMax about every SAP document, so a REVMax outage held
    /// back new invoices and credit memos.
    /// </summary>
    [Fact]
    public void Shipped_appsettings_name_the_cut_over_day_as_REVMaxs_last_filing_date()
    {
        var settings = ShippedSettings().GetSection(RevmaxSettings.SectionName).Get<RevmaxSettings>()!;

        Assert.Equal(LastFilingDate, settings.LastFilingDate);
    }

    /// <summary>
    /// REVMax has not answered since 2026-11-30, and Kefalos asked ZIMRA in December 2026 to deregister
    /// its device. Left on, it held back every credit note whose original the platform does not hold,
    /// waiting on a device that can never answer. The last filing date stays set, because it is what
    /// still holds back the documents REVMax may have filed.
    /// </summary>
    [Fact]
    public void Shipped_appsettings_retire_REVMax_and_file_on_the_platform()
    {
        var shipped = ShippedSettings();

        Assert.False(shipped.GetSection(RevmaxSettings.SectionName).Get<RevmaxSettings>()!.Enabled);
        Assert.Equal(
            FiscalisationProvider.Platform,
            shipped.GetSection(FiscalisationSettings.SectionName).Get<FiscalisationSettings>()!.Provider);
    }

    /// <summary>
    /// A REVMax provider with REVMax switched off answers every document "skipped" with success, which is
    /// recorded as handled. So an unset provider is the platform now, not the old rollback.
    /// </summary>
    [Fact]
    public void An_unset_provider_is_the_platform()
    {
        Assert.Equal(FiscalisationProvider.Platform, new FiscalisationSettings().Provider);
    }

    [Fact]
    public async Task An_invoice_REVMax_already_filed_is_adopted_and_not_filed_again()
    {
        var revmax = new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeInvoiceAsync(Invoice(771485, "2026-09-10"));

        Assert.True(result.Success);
        Assert.True(result.AlreadyFiscalised);
        Assert.Equal("216407", result.ReceiptGlobalNo);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task An_old_invoice_REVMax_says_it_never_filed_goes_to_the_platform()
    {
        var revmax = new FakeRevmax();
        var platform = new FakePlatform();

        await Service(platform, revmax).FiscalizeInvoiceAsync(Invoice(771486, "2026-09-10"));

        Assert.Equal(["771486"], revmax.Asked);
        Assert.Single(platform.Filed);
    }

    [Fact]
    public async Task Another_devices_receipt_under_the_same_number_is_not_ours_to_adopt()
    {
        var revmax = new FakeRevmax { ["50000"] = Held("FiscalInvoice", 8406, deviceId: "3044") };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeInvoiceAsync(Invoice(50000, "2026-09-10"));

        Assert.False(result.AlreadyFiscalised);
        Assert.Single(platform.Filed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_invoice_is_held_back_when_REVMax_cannot_answer(bool unreachable)
    {
        var revmax = unreachable ? new FakeRevmax { Unreachable = true } : new FakeRevmax { Busy = true };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeInvoiceAsync(Invoice(771487, "2026-09-10"));

        Assert.False(result.Success);
        Assert.Equal(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task An_invoice_dated_after_REVMax_stopped_filing_never_waits_on_REVMax()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform();

        await Service(platform, revmax).FiscalizeInvoiceAsync(Invoice(780001, "2026-10-01"));

        Assert.Empty(revmax.Asked);
        Assert.Single(platform.Filed);
    }

    [Fact]
    public async Task With_no_last_filing_date_every_invoice_is_checked_against_REVMax()
    {
        var revmax = new FakeRevmax();
        var platform = new FakePlatform();

        await Service(platform, revmax, noLastFilingDate: true).FiscalizeInvoiceAsync(Invoice(790001, "2027-01-05"));

        Assert.Equal(["790001"], revmax.Asked);
        Assert.Single(platform.Filed);
    }

    [Fact]
    public async Task A_credit_against_a_platform_invoice_goes_to_the_platform_without_asking_REVMax()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform { Holds = { "780001" } };

        await Service(platform, revmax).FiscalizeCreditNoteAsync(Invoice(5001, "2026-10-02"), "780001");

        Assert.Empty(revmax.Asked);
        Assert.Single(platform.Filed);
        Assert.Empty(revmax.Posted);
    }

    [Fact]
    public async Task A_credit_against_a_REVMax_invoice_is_filed_on_REVMax()
    {
        var revmax = new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeCreditNoteAsync(Invoice(5002, "2026-10-02"), "771485");

        Assert.True(revmax.Posted.Count > 0, $"{result.ErrorCode}: {result.Message}");
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task A_credit_is_held_back_when_nobody_can_say_where_its_original_was_filed()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeCreditNoteAsync(
            Invoice(5003, "2026-10-02"), "771485");

        Assert.Equal(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(platform.Filed);
        Assert.Empty(revmax.Posted);
    }

    /// <summary>
    /// The tests above hand the service a dated document. This one goes through the mapping every SAP
    /// credit note is filed from. That mapping dropped the date, so every credit note looked as if REVMax
    /// might hold it. From 2026-11-30, with REVMax unreachable, each waited 5 s on the lookup and was held
    /// back unfiled.
    /// </summary>
    [Theory]
    [InlineData("2026-12-04")]
    [InlineData("2026-12-04T00:00:00Z")]
    public async Task A_SAP_credit_note_dated_after_REVMax_stopped_filing_never_waits_on_REVMax(string docDate)
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform, revmax).FiscalizeCreditNoteAsync(SapCreditNote(5004, docDate), "780001");

        Assert.NotEqual(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(revmax.Asked);
        Assert.Single(platform.Filed);
    }

    [Theory]
    [InlineData("2026-09-30")]
    [InlineData(null)]
    public async Task A_SAP_credit_note_REVMax_may_have_filed_is_still_checked_there(string? docDate)
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform, revmax).FiscalizeCreditNoteAsync(SapCreditNote(5005, docDate), "780001");

        Assert.Equal(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Equal(["5005"], revmax.Asked);
        Assert.Empty(platform.Filed);
    }

    /// <summary>
    /// A credit note dated after the switch can still be on REVMax, when its original is. Skipping the
    /// early lookup cannot file it there twice, because REVMax's own filing path asks first.
    /// </summary>
    [Fact]
    public async Task A_new_SAP_credit_note_REVMax_already_filed_against_its_own_invoice_is_not_filed_again()
    {
        var revmax = new FakeRevmax
        {
            ["771485"] = Held("FiscalInvoice", 216407),
            ["5006"] = Held("CreditNote", 216500)
        };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax).FiscalizeCreditNoteAsync(SapCreditNote(5006, "2026-12-04"), "771485");

        Assert.True(result.AlreadyFiscalised, $"{result.ErrorCode}: {result.Message}");
        Assert.Equal(["771485", "5006"], revmax.Asked);
        Assert.Empty(revmax.Posted);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task A_till_sale_REVMax_signed_before_the_switch_is_found_on_retry()
    {
        var revmax = new FakeRevmax { ["SI-123456"] = Held("FiscalInvoice", 216500) };
        var platform = new FakePlatform();

        var found = await Service(platform, revmax).FindPreSapReceiptAsync("123456", BeforeTheSwitch);

        Assert.NotNull(found);
        Assert.Equal("216500", found.ReceiptGlobalNo);
    }

    [Fact]
    public async Task A_till_sale_retry_throws_rather_than_sign_when_REVMax_cannot_be_asked()
    {
        var service = Service(new FakePlatform(), new FakeRevmax { Unreachable = true });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.FindPreSapReceiptAsync("123457", BeforeTheSwitch));
    }

    /// <summary>
    /// A sale made weeks after REVMax stopped filing was only ever offered to the platform. With REVMax
    /// down, its retry used to fail with "REVMax could not be asked whether it already holds this receipt".
    /// </summary>
    [Fact]
    public async Task A_till_sale_created_after_REVMax_stopped_filing_never_waits_on_REVMax()
    {
        var revmax = new FakeRevmax { Unreachable = true };

        var found = await Service(new FakePlatform(), revmax)
            .FindPreSapReceiptAsync("KEF-FAC-20261116-3F4D03D1AD71", new DateTime(2026, 11, 16, 11, 14, 0, DateTimeKind.Utc));

        Assert.Null(found);
        Assert.Empty(revmax.Asked);
    }

    [Fact]
    public async Task A_till_sale_created_on_REVMaxs_last_filing_day_is_still_checked_there()
    {
        var revmax = new FakeRevmax { Unreachable = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(new FakePlatform(), revmax)
            .FindPreSapReceiptAsync("123458", new DateTime(2026, 9, 30, 23, 59, 0, DateTimeKind.Utc)));

        Assert.Equal(["SI-123458"], revmax.Asked);
    }

    [Fact]
    public async Task A_till_sale_the_platform_signed_is_adopted_without_asking_REVMax()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var platform = new FakePlatform { Holds = { "SI-123459" } };

        var found = await Service(platform, revmax).FindPreSapReceiptAsync("123459", BeforeTheSwitch);

        Assert.NotNull(found);
        Assert.Empty(revmax.Asked);
    }

    [Fact]
    public async Task With_no_last_filing_date_a_new_till_sale_is_checked_against_REVMax()
    {
        var revmax = new FakeRevmax();

        var found = await Service(new FakePlatform(), revmax, noLastFilingDate: true)
            .FindPreSapReceiptAsync("123460", new DateTime(2026, 11, 16, 11, 14, 0, DateTimeKind.Utc));

        Assert.Null(found);
        Assert.Equal(["SI-123460"], revmax.Asked);
    }

    [Fact]
    public async Task The_status_read_takes_REVMax_receipt_when_the_platform_has_none()
    {
        var reader = Reader(new FakePlatform(), new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) });

        var snapshot = await reader.TryLookupAsync(771485, ReceiptType.FiscalInvoice, NullLogger.Instance, default);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsFiscalised);
        Assert.Equal(216407, snapshot.ReceiptGlobalNo);
    }

    [Fact]
    public async Task The_status_read_says_not_fiscalised_only_when_both_say_so()
    {
        var reader = Reader(new FakePlatform(), new FakeRevmax());

        var snapshot = await reader.TryLookupAsync(771486, ReceiptType.FiscalInvoice, NullLogger.Instance, default);

        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsFiscalised);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_status_read_records_nothing_when_REVMax_cannot_answer(bool unreachable)
    {
        var revmax = unreachable ? new FakeRevmax { Unreachable = true } : new FakeRevmax { Busy = true };
        var reader = Reader(new FakePlatform(), revmax);

        Assert.Null(await reader.TryLookupAsync(771487, ReceiptType.FiscalInvoice, NullLogger.Instance, default));
    }

    [Fact]
    public async Task The_status_read_does_not_ask_REVMax_about_a_platform_receipt()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var reader = Reader(new FakePlatform { Holds = { "780001" } }, revmax);

        var snapshot = await reader.TryLookupAsync(780001, ReceiptType.FiscalInvoice, NullLogger.Instance, default);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsFiscalised);
        Assert.Empty(revmax.Asked);
    }

    [Fact]
    public async Task The_status_read_takes_the_platforms_no_for_an_invoice_dated_after_REVMax_stopped_filing()
    {
        // 2026-11-30: REVMax was switched off, and every read of a November invoice the platform had not
        // fiscalised came back "could not find out", which stopped the receipt pick-up for nine hours.
        var revmax = new FakeRevmax { Unreachable = true };
        var reader = Reader(new FakePlatform(), revmax, LastFilingDate);

        var snapshot = await reader.TryLookupAsync(
            816586, ReceiptType.FiscalInvoice, new DateTime(2026, 11, 20), NullLogger.Instance, default);

        Assert.NotNull(snapshot);
        Assert.False(snapshot.IsFiscalised);
        Assert.Empty(revmax.Asked);
    }

    [Theory]
    [InlineData(2026, 9, 30)]
    [InlineData(2026, 10, 1)] // A day's grace: an invoice can be dated the day after it was signed.
    public async Task The_status_read_still_asks_REVMax_about_an_invoice_it_may_have_filed(int year, int month, int day)
    {
        var revmax = new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) };
        var reader = Reader(new FakePlatform(), revmax, LastFilingDate);

        var snapshot = await reader.TryLookupAsync(
            771485, ReceiptType.FiscalInvoice, new DateTime(year, month, day), NullLogger.Instance, default);

        Assert.Equal(216407, snapshot?.ReceiptGlobalNo);
        Assert.Equal(["771485"], revmax.Asked);
    }

    [Fact]
    public async Task The_status_read_still_asks_REVMax_when_the_date_is_unknown()
    {
        var revmax = new FakeRevmax { Unreachable = true };
        var reader = Reader(new FakePlatform(), revmax, LastFilingDate);

        Assert.Null(await reader.TryLookupAsync(
            771487, ReceiptType.FiscalInvoice, notFiledBefore: null, NullLogger.Instance, default));
        Assert.Equal(["771487"], revmax.Asked);
    }

    [Fact]
    public async Task The_status_read_still_asks_REVMax_about_a_credit_note_dated_after_it_stopped_filing_invoices()
    {
        // REVMax still credits its own receipts, so a credit note of any date may be on it.
        var revmax = new FakeRevmax { Unreachable = true };
        var reader = Reader(new FakePlatform(), revmax, LastFilingDate);

        Assert.Null(await reader.TryLookupAsync(
            880041, ReceiptType.CreditNote, new DateTime(2026, 11, 20), NullLogger.Instance, default));
        Assert.Equal(["880041"], revmax.Asked);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void A_retired_REVMax_keeps_this_service_while_a_last_filing_date_is_set(
        bool enabled, bool lastFilingDateSet, bool needed)
    {
        Assert.Equal(needed, RevmaxHistoryFiscalizationService.IsNeeded(new RevmaxSettings
        {
            Enabled = enabled,
            LastFilingDate = lastFilingDateSet ? LastFilingDate : null
        }));
    }

    [Fact]
    public async Task A_retired_REVMax_is_never_asked_about_a_new_invoice()
    {
        var revmax = new FakeRevmax();
        var platform = new FakePlatform();

        await Service(platform, revmax, retired: true).FiscalizeInvoiceAsync(Invoice(780002, "2026-12-04"));

        Assert.Empty(revmax.Asked);
        Assert.Single(platform.Filed);
    }

    /// <summary>
    /// The guard that asking REVMax gave, kept without asking. "Not there" can no longer be heard, so the
    /// answer is the one an outage gives.
    /// </summary>
    [Theory]
    [InlineData("2026-09-10")]
    [InlineData("2026-09-30")]
    [InlineData("")]
    public async Task A_retired_REVMax_still_holds_back_an_invoice_it_may_have_filed(string docDate)
    {
        var revmax = new FakeRevmax();
        var platform = new FakePlatform();

        var result = await Service(platform, revmax, retired: true).FiscalizeInvoiceAsync(Invoice(771488, docDate));

        Assert.False(result.Success);
        Assert.Equal(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Contains("REVMax is retired", result.Message);
        Assert.Empty(revmax.Asked);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task A_retired_REVMax_still_holds_back_a_credit_note_dated_before_the_switch()
    {
        var revmax = new FakeRevmax();
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform, revmax, retired: true)
            .FiscalizeCreditNoteAsync(Invoice(5008, "2026-09-20"), "780001");

        Assert.Equal(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(revmax.Asked);
        Assert.Empty(platform.Filed);
    }

    /// <summary>
    /// Held back, a credit against a REVMax invoice waited on a device that can never credit it again. The
    /// platform refuses an original it does not hold (RCPT032) and says so; this fake files anything, so
    /// what is checked here is where the credit note went.
    /// </summary>
    [Fact]
    public async Task A_retired_REVMax_sends_a_credit_against_its_own_invoice_to_the_platform()
    {
        var revmax = new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) };
        var platform = new FakePlatform();

        var result = await Service(platform, revmax, retired: true)
            .FiscalizeCreditNoteAsync(Invoice(5007, "2026-12-04"), "771485");

        Assert.NotEqual(RevmaxHistoryFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(revmax.Asked);
        Assert.Empty(revmax.Posted);
        Assert.Single(platform.Filed);
    }

    [Fact]
    public async Task A_retired_REVMax_is_not_asked_whether_an_invoice_was_fiscalised()
    {
        var revmax = new FakeRevmax { ["771485"] = Held("FiscalInvoice", 216407) };

        Assert.False(await Service(new FakePlatform(), revmax, retired: true).IsInvoiceFiscalizedAsync("771485"));
        Assert.Empty(revmax.Asked);
    }

    [Fact]
    public async Task A_retired_REVMax_leaves_a_till_sale_it_may_have_signed_unsigned()
    {
        var revmax = new FakeRevmax { ["SI-123458"] = Held("FiscalInvoice", 216501) };
        var service = Service(new FakePlatform(), revmax, retired: true);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.FindPreSapReceiptAsync("123458", BeforeTheSwitch));

        Assert.Contains("REVMax is retired", refused.Message);
        Assert.Empty(revmax.Asked);
    }

    [Fact]
    public async Task A_retired_REVMax_is_never_asked_about_a_till_sale_created_after_the_switch()
    {
        var revmax = new FakeRevmax();

        var found = await Service(new FakePlatform(), revmax, retired: true)
            .FindPreSapReceiptAsync("123459", new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc));

        Assert.Null(found);
        Assert.Empty(revmax.Asked);
    }

    private static IConfiguration ShippedSettings()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ShopInventory.sln")))
        {
            dir = dir.Parent;
        }

        return new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(dir!.FullName, "ShopInventory", "appsettings.json"))
            .Build();
    }

    private static RevmaxHistoryFiscalizationService Service(
        FakePlatform platform, FakeRevmax revmax, bool noLastFilingDate = false, bool retired = false)
    {
        var revmaxSettings = Options.Create(new RevmaxSettings
        {
            Enabled = !retired,
            DefaultRefDeviceId = OurRevmaxDevice,
            LastFilingDate = noLastFilingDate ? null : LastFilingDate
        });
        var fiscalisation = Options.Create(new FiscalisationSettings
        {
            Provider = FiscalisationProvider.Platform,
            DefaultTaxId = 515
        });

        return new RevmaxHistoryFiscalizationService(
            new FiscalizationService(
                platform.Client,
                StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null)),
                fiscalisation,
                Options.Create(new TaxSettings()),
                NullLogger<FiscalizationService>.Instance),
            new RevmaxFiscalizationService(
                revmax.Client,
                revmaxSettings,
                Options.Create(new TaxSettings()),
                fiscalisation,
                NullLogger<RevmaxFiscalizationService>.Instance),
            revmaxSettings,
            NullLogger<RevmaxHistoryFiscalizationService>.Instance);
    }

    private static IFiscalReceiptReader Reader(FakePlatform platform, FakeRevmax revmax, DateTime? lastFilingDate = null) =>
        new RevmaxHistoryFiscalReceiptReader(
            new PlatformFiscalReceiptReader(
                platform.Client,
                StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null))),
            new RevmaxFiscalReceiptReader(
                revmax.Client,
                new RevmaxSettings { Enabled = true, DefaultRefDeviceId = OurRevmaxDevice }),
            lastFilingDate);

    private static InvoiceDto Invoice(int docNum, string docDate) => new()
    {
        DocEntry = docNum + 1_000_000,
        DocNum = docNum,
        DocDate = docDate,
        DocCurrency = "USD",
        DocTotal = 10m,
        Lines = [new InvoiceLineDto { LineNum = 1, ItemCode = "A", Quantity = 1, UnitPrice = 10m, TaxCode = "O01" }]
    };

    /// <summary>A credit note as SAP returns it, put through the mapping every filing route uses.</summary>
    private static InvoiceDto SapCreditNote(int docNum, string? docDate) =>
        ShopInventory.Mappings.MappingExtensions.ToFiscalDocument(
            new ShopInventory.Models.SAPCreditNote
            {
                DocEntry = docNum + 1_000_000,
                DocNum = docNum,
                DocDate = docDate,
                DocCurrency = "USD",
                DocTotal = 10m,
                DocumentLines =
                [
                    new ShopInventory.Models.SAPCreditNoteLine
                    {
                        LineNum = 1, ItemCode = "A", Quantity = 1, UnitPrice = 10m, TaxCode = "O01"
                    }
                ]
            },
            "Returned");

    private static InvoiceResponse Held(string receiptType, long globalNo, string deviceId = "22862") => new()
    {
        Code = "1",
        Message = "Success",
        DeviceID = deviceId,
        DeviceSerialNumber = "8DE6996C0188",
        QRcode = "QR",
        VerificationCode = "DCCC-E026-C28A-6D6D",
        Data = new InvoiceData
        {
            ReceiptType = receiptType,
            ReceiptGlobalNo = globalNo,
            ReceiptCounter = 12,
            ReceiptCurrency = "USD",
            InvoiceNo = $"{deviceId}-{globalNo}"
        }
    };

    /// <summary>The platform: holds what it is told to, and records what it is asked to file.</summary>
    private sealed class FakePlatform
    {
        public HashSet<string> Holds { get; } = [];

        public List<object> Filed { get; } = [];

        public IFiscalisationApiClient Client => StubProxy.For<IFiscalisationApiClient>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IFiscalisationApiClient.CheckReceiptAsync):
                    var number = (string)args![1]!;
                    return Task.FromResult(new CheckFiscalisedReceiptApiResponse
                    {
                        IsFiscalised = Holds.Contains(number),
                        Matches = Holds.Contains(number)
                            ? [new FiscalisedReceiptRecordDto { InvoiceNo = number, ReceiptGlobalNo = 900, DeviceId = 46668 }]
                            : []
                    });
                case nameof(IFiscalisationApiClient.SubmitSapReceiptAsync):
                case nameof(IFiscalisationApiClient.SubmitReceiptAsync):
                    Filed.Add(args![0]!);
                    return Task.FromResult(new SubmitReceiptApiResponse());
                case nameof(IFiscalisationApiClient.PreflightReceiptAsync):
                    return Task.FromResult(new PreflightReceiptApiResponse { Valid = true });
                default:
                    throw new InvalidOperationException($"Platform {method.Name} was not expected.");
            }
        });
    }

    /// <summary>REVMax: answers GetInvoice from what it holds, and records any post.</summary>
    private sealed class FakeRevmax : Dictionary<string, InvoiceResponse>
    {
        public bool Unreachable { get; init; }

        /// <summary>The device's busy answer, in the same shape as "not found".</summary>
        public bool Busy { get; init; }

        public List<string> Asked { get; } = [];

        public List<string> Posted { get; } = [];

        public IRevmaxClient Client => StubProxy.For<IRevmaxClient>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IRevmaxClient.GetInvoiceAsync):
                    var number = (string)args![0]!;
                    Asked.Add(number);
                    if (Unreachable)
                    {
                        return Task.FromException<InvoiceResponse?>(new HttpRequestException("unreachable"));
                    }

                    return Task.FromResult<InvoiceResponse?>(
                        TryGetValue(number, out var held) ? held
                        : new InvoiceResponse { Code = "0", Message = Busy ? "Init error -1" : "Invoice not Found" });
                case nameof(IRevmaxClient.TransactMAsync):
                    Posted.Add(method.Name);
                    return Task.FromResult<TransactMResponse?>(new TransactMResponse { Code = "1", Message = "Success" });
                case nameof(IRevmaxClient.TransactMExtAsync):
                    Posted.Add(method.Name);
                    return Task.FromResult<TransactMExtResponse?>(new TransactMExtResponse { Code = "1", Message = "Success" });
                default:
                    throw new InvalidOperationException($"REVMax {method.Name} was not expected.");
            }
        });
    }
}
