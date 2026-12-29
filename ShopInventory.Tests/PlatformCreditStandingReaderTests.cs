using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// Which number the platform is asked for an invoice's credits under. It finds a receipt only by the number it
/// was filed under: a SAP DocNum for an invoice fiscalised from SAP, the sale's reference for a till, van or
/// vending sale, which is fiscalised before SAP has the invoice.
/// </summary>
public class PlatformCreditStandingReaderTests
{
    private const string DocNum = "849538";
    private const string VanReference = "VAN009-INV-20261225-EE6C42";

    [Fact]
    public async Task A_van_sale_the_platform_does_not_hold_under_its_DocNum_is_found_under_its_reference()
    {
        var platform = new Platform { [VanReference] = Console(VanReference, 300m, 200m) };

        var standing = await platform.Reader().ReadAsync(DocNum, $" {VanReference} ", CancellationToken.None);

        Assert.Equal([DocNum, VanReference], platform.Asked);
        Assert.True(standing!.IsConsole);
        Assert.Equal((300m, 200m), (standing.OriginalTotal, standing.TotalCredited));
    }

    /// <summary>A numeric reference is filed with the SI- prefix, so it is never taken for another invoice's DocNum.</summary>
    [Fact]
    public async Task A_numeric_reference_is_asked_for_as_it_was_filed()
    {
        var platform = new Platform
        {
            ["700123"] = Console("700123", 999m, 0m),
            ["SI-700123"] = Console("SI-700123", 300m, 0m)
        };

        var standing = await platform.Reader().ReadAsync(DocNum, "700123", CancellationToken.None);

        Assert.Equal([DocNum, "SI-700123"], platform.Asked);
        Assert.Equal(300m, standing!.OriginalTotal);
    }

    [Fact]
    public async Task An_invoice_the_platform_filed_under_its_DocNum_is_not_asked_for_again()
    {
        var platform = new Platform { [DocNum] = Console(DocNum, 500m, 0m), [VanReference] = Console(VanReference, 300m, 0m) };

        var standing = await platform.Reader().ReadAsync(DocNum, VanReference, CancellationToken.None);

        Assert.Equal([DocNum], platform.Asked);
        Assert.Equal(500m, standing!.OriginalTotal);
    }

    /// <summary>REVMax went on stamping SAP invoices after the platform took over, so a van sale can be filed by both.</summary>
    [Fact]
    public async Task A_sale_both_REVMax_and_the_platform_filed_is_weighed_against_the_platforms_receipt()
    {
        var platform = new Platform { [DocNum] = Legacy(DocNum, 300m, 300m), [VanReference] = Console(VanReference, 300m, 0m) };

        var standing = await platform.Reader().ReadAsync(DocNum, VanReference, CancellationToken.None);

        Assert.True(standing!.IsConsole);
        Assert.Equal(0m, standing.TotalCredited);
    }

    /// <summary>Only a receipt the platform filed goes by a sale's reference, so REVMax's stays with the DocNum's answer.</summary>
    [Fact]
    public async Task An_invoice_only_REVMax_filed_keeps_the_answer_given_for_its_DocNum()
    {
        var platform = new Platform { [DocNum] = Legacy(DocNum, 300m, 120m), [VanReference] = Legacy(VanReference, 999m, 0m) };

        var standing = await platform.Reader().ReadAsync(DocNum, VanReference, CancellationToken.None);

        Assert.True(standing!.IsLegacy);
        Assert.Equal((300m, 120m), (standing.OriginalTotal, standing.TotalCredited));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("  ", 1)]
    [InlineData(VanReference, 2)]
    public async Task An_invoice_the_platform_does_not_hold_at_all_is_explained_by_its_DocNum(string? reference, int asked)
    {
        var platform = new Platform();

        var standing = await platform.Reader().ReadAsync(DocNum, reference, CancellationToken.None);

        Assert.False(standing!.Found);
        Assert.Equal($"No receipt for {DocNum}.", standing.Detail);
        Assert.Equal(asked, platform.Asked.Count);
    }

    /// <summary>
    /// "Not under the DocNum" is no answer for a van sale until the reference has been asked too, so a failure
    /// there is a platform that could not be asked, never an invoice it does not hold.
    /// </summary>
    [Fact]
    public async Task A_platform_that_stops_answering_before_the_reference_is_asked_has_given_no_answer()
    {
        var platform = new Platform { FailsOn = VanReference };

        await Assert.ThrowsAsync<HttpRequestException>(() => platform.Reader().ReadAsync(DocNum, VanReference, CancellationToken.None));
    }

    [Fact]
    public async Task Nothing_is_asked_when_this_app_does_not_fiscalise_through_the_platform()
    {
        var platform = new Platform();

        Assert.Null(await platform.Reader(enabled: false).ReadAsync(DocNum, VanReference, CancellationToken.None));
        Assert.Empty(platform.Asked);
    }

    private static CreditStandingApiResponse Console(string invoiceNo, decimal total, decimal credited) =>
        new() { Origin = PlatformCreditStanding.ConsoleOrigin, InvoiceNo = invoiceNo, Currency = "USD", OriginalTotal = total, TotalCredited = credited };

    private static CreditStandingApiResponse Legacy(string invoiceNo, decimal total, decimal credited) =>
        new() { Origin = PlatformCreditStanding.LegacyOrigin, InvoiceNo = invoiceNo, Currency = "USD", OriginalTotal = total, TotalCredited = credited };

    /// <summary>The platform's archive, by the number each receipt was filed under.</summary>
    private sealed class Platform : Dictionary<string, CreditStandingApiResponse>
    {
        public List<string> Asked { get; } = [];
        public string? FailsOn { get; init; }

        public PlatformCreditStandingReader Reader(bool enabled = true) => new(
            StubProxy.For<IFiscalisationApiClient>((method, args) => method.Name == nameof(IFiscalisationApiClient.GetCreditStandingAsync)
                ? Answer((string)args![0]!)
                : throw new InvalidOperationException($"{method.Name} was not expected.")),
            Options.Create(new FiscalisationSettings { Enabled = enabled }));

        private Task<CreditStandingApiResponse> Answer(string invoiceNo)
        {
            Asked.Add(invoiceNo);
            return invoiceNo == FailsOn
                ? Task.FromException<CreditStandingApiResponse>(new HttpRequestException("The fiscal console is not answering"))
                : Task.FromResult(TryGetValue(invoiceNo, out var held)
                    ? held
                    : new CreditStandingApiResponse { Origin = "NotFound", InvoiceNo = invoiceNo, Detail = $"No receipt for {invoiceNo}." });
        }
    }
}
