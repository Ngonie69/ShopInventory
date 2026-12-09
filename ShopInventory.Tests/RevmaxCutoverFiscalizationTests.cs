using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// REVMax filed everything until the cut-over, and nothing here can ask it what it holds any more. A
/// document it may have filed is held back rather than filed a second time on the platform; everything
/// else goes straight to the platform.
/// </summary>
/// <remarks>
/// These pin the behaviour <c>RevmaxHistoryFiscalizationService</c> had with REVMax retired
/// (<c>Revmax:Enabled=false</c>), which production ran from 2026-12 until REVMax's code was removed on
/// 2026-12-08: same results, same error code, same messages.
/// </remarks>
public sealed class RevmaxCutoverFiscalizationTests
{
    private static readonly DateTime LastFilingDate = new(2026, 9, 30);
    private static readonly DateTime BeforeTheSwitch = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Production overrides nothing under Revmax__, so the shipped file is what runs, and every test below
    /// is written against this date. Without it nothing is held back, and a document REVMax filed could be
    /// filed again on the platform.
    /// </summary>
    [Fact]
    public void Shipped_appsettings_name_the_cut_over_day_as_REVMaxs_last_filing_date()
    {
        var settings = ShippedSettings().GetSection(RevmaxCutoverSettings.SectionName).Get<RevmaxCutoverSettings>()!;

        Assert.Equal(LastFilingDate, settings.LastFilingDate);
    }

    /// <summary>
    /// A <c>Fiscalisation:Provider</c> or <c>Revmax:Enabled</c> key an older deployment's web.config still
    /// carries must not stop the settings binding: both are ignored now.
    /// </summary>
    [Fact]
    public void Leftover_provider_and_REVMax_keys_are_ignored()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Fiscalisation:Provider"] = "Revmax",
                ["Fiscalisation:Enabled"] = "true",
                ["Revmax:Enabled"] = "true",
                ["Revmax:BaseUrl"] = "http://revmax.invalid:8001",
                ["Revmax:LastFilingDate"] = "2026-09-30"
            })
            .Build();

        var fiscalisation = configuration.GetSection(FiscalisationSettings.SectionName).Get<FiscalisationSettings>()!;
        var cutover = configuration.GetSection(RevmaxCutoverSettings.SectionName).Get<RevmaxCutoverSettings>()!;

        Assert.True(fiscalisation.Enabled);
        Assert.Equal(LastFilingDate, cutover.LastFilingDate);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void The_hold_back_is_wired_in_while_a_last_filing_date_is_set(bool lastFilingDateSet, bool needed)
    {
        Assert.Equal(needed, RevmaxCutoverFiscalizationService.IsNeeded(new RevmaxCutoverSettings
        {
            LastFilingDate = lastFilingDateSet ? LastFilingDate : null
        }));
    }

    /// <summary>Rows and incidents recorded under this code are still read; it must not change.</summary>
    [Fact]
    public void The_held_back_error_code_is_unchanged()
    {
        Assert.Equal("REVMAX_HISTORY_UNAVAILABLE", RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode);
    }

    [Fact]
    public async Task A_new_invoice_goes_to_the_platform()
    {
        var platform = new FakePlatform();

        var result = await Service(platform).FiscalizeInvoiceAsync(Invoice(780002, "2026-12-04"));

        Assert.NotEqual(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Single(platform.Filed);
    }

    /// <summary>
    /// The guard that asking REVMax gave, kept without asking. "Not there" can no longer be heard, so the
    /// answer is the one an outage gave.
    /// </summary>
    [Theory]
    [InlineData("2026-09-10")]
    [InlineData("2026-09-30")]
    [InlineData("")]
    public async Task An_invoice_REVMax_may_have_filed_is_held_back(string docDate)
    {
        var platform = new FakePlatform();

        var result = await Service(platform).FiscalizeInvoiceAsync(Invoice(771488, docDate));

        Assert.False(result.Success);
        Assert.Equal("771488", result.InvoiceNumber);
        Assert.Equal(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Equal(
            "Not fiscalising 771488. It is dated on or before REVMax's last filing day, so REVMax may already have "
            + "filed it, and REVMax is retired, so it cannot be asked. Filing it on the platform might sign a second "
            + "receipt, and a fiscal receipt cannot be withdrawn. Check REVMax's records for it before it is "
            + "fiscalised any other way.",
            result.Message);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task A_credit_note_dated_before_the_switch_is_held_back()
    {
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform).FiscalizeCreditNoteAsync(Invoice(5008, "2026-09-20"), "780001");

        Assert.Equal(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Contains("REVMax is retired", result.Message);
        Assert.Empty(platform.Filed);
    }

    /// <summary>
    /// Nothing here can credit a REVMax receipt any more. The platform refuses an original it does not hold
    /// (RCPT032) and says so; this fake files anything, so what is checked here is where the credit note went.
    /// </summary>
    [Fact]
    public async Task A_credit_against_a_REVMax_invoice_goes_to_the_platform()
    {
        var platform = new FakePlatform();

        var result = await Service(platform).FiscalizeCreditNoteAsync(Invoice(5007, "2026-12-04"), "771485");

        Assert.NotEqual(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Single(platform.Filed);
    }

    /// <summary>
    /// Through the mapping every SAP credit note is filed from. That mapping once dropped the date, so every
    /// credit note looked as if REVMax might hold it, and every one would be held back.
    /// </summary>
    [Theory]
    [InlineData("2026-12-04")]
    [InlineData("2026-12-04T00:00:00Z")]
    public async Task A_SAP_credit_note_dated_after_the_switch_goes_to_the_platform(string docDate)
    {
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform).FiscalizeCreditNoteAsync(SapCreditNote(5004, docDate), "780001");

        Assert.NotEqual(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Single(platform.Filed);
    }

    [Theory]
    [InlineData("2026-09-30")]
    [InlineData(null)]
    public async Task A_SAP_credit_note_REVMax_may_have_filed_is_held_back(string? docDate)
    {
        var platform = new FakePlatform { Holds = { "780001" } };

        var result = await Service(platform).FiscalizeCreditNoteAsync(SapCreditNote(5005, docDate), "780001");

        Assert.Equal(RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode, result.ErrorCode);
        Assert.Empty(platform.Filed);
    }

    [Fact]
    public async Task Whether_an_invoice_was_fiscalised_is_the_platforms_answer()
    {
        var platform = new FakePlatform { Holds = { "780001" } };
        var service = Service(platform);

        Assert.True(await service.IsInvoiceFiscalizedAsync("780001"));
        Assert.False(await service.IsInvoiceFiscalizedAsync("771485"));
    }

    [Fact]
    public async Task A_till_sale_the_platform_signed_is_adopted()
    {
        var platform = new FakePlatform { Holds = { "SI-123459" } };

        var found = await Service(platform).FindPreSapReceiptAsync("123459", BeforeTheSwitch);

        Assert.NotNull(found);
    }

    [Fact]
    public async Task A_till_sale_REVMax_may_have_signed_is_left_unsigned()
    {
        var service = Service(new FakePlatform());

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.FindPreSapReceiptAsync("123458", BeforeTheSwitch));

        Assert.Equal(
            "Not signing sale 123458. It was created on or before REVMax's last filing day, so REVMax may already "
            + "have signed it, and REVMax is retired, so it cannot be asked. Signing it on the platform might issue "
            + "a second receipt. Check REVMax's records for it first.",
            refused.Message);
    }

    [Fact]
    public async Task A_till_sale_created_after_the_switch_is_new()
    {
        var found = await Service(new FakePlatform())
            .FindPreSapReceiptAsync("123459", new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc));

        Assert.Null(found);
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

    private static RevmaxCutoverFiscalizationService Service(FakePlatform platform) =>
        new(
            new FiscalizationService(
                platform.Client,
                StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null)),
                Options.Create(new FiscalisationSettings { DefaultTaxId = 515 }),
                Options.Create(new TaxSettings()),
                NullLogger<FiscalizationService>.Instance),
            Options.Create(new RevmaxCutoverSettings { LastFilingDate = LastFilingDate }),
            NullLogger<RevmaxCutoverFiscalizationService>.Instance);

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
}
