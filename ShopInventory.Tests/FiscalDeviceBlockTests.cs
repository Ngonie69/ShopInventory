using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// Which of the platform's refusals say only that its devices are blocked, so the sale costs nothing to offer
/// again. The wording is the platform's own (Fiscalisation, <c>OwnRefusalPrefixes</c>): its error code is
/// <c>DownstreamRequestFailed</c> for every one of them.
/// </summary>
public sealed class FiscalDeviceBlockTests
{
    private const string Blocked46669 =
        "Device 46669: UNCONFIRMED_SUBMISSION_BLOCKED: Device 46669 has a receipt sent to ZIMRA without a confirmed "
        + "answer in fiscal day 83: invoice VEN-GRC-1 (counter 535, global 37582). Nothing was sent to ZIMRA, and "
        + "another device may take this receipt.";

    private const string Ahead46668 =
        "Device 46668: FDMS_SEQUENCE_AHEAD_BLOCKED: ZIMRA reports global 12363. Nothing was sent to ZIMRA, and another "
        + "device may take this receipt.";

    private const string AllFailed = "All configured devices failed to fiscalise: ";

    [Theory]
    [InlineData(AllFailed + Blocked46669 + " | " + Ahead46668, true)]
    // One device configured: the platform leaves the prefix out.
    [InlineData(Blocked46669, true)]
    [InlineData(AllFailed + Blocked46669 + " | Device 46668: FDMS_UNREACHABLE_NOT_SIGNED: Try again once FDMS answers.", true)]
    // A device that said something else may be refusing the sale itself.
    [InlineData(AllFailed + Blocked46669 + " | Device 46668: RCPT025 prevention: invalid tax.", false)]
    [InlineData(AllFailed + Blocked46669 + " | Device 46668: SIGNED_RECEIPT_MISMATCH_BLOCKED: Receipt A was not sent.", false)]
    [InlineData("Device 46669: RCPT025 prevention: UNCONFIRMED_SUBMISSION_BLOCKED: quoted, not the reason.", false)]
    [InlineData("Fiscalisation could not be completed. Contact support with the trace ID.", false)]
    public async Task Only_a_refusal_every_device_made_for_being_blocked_is_marked_blocked(string detail, bool expected)
    {
        var result = await SubmitAsync(
            new FiscalisationApiException(HttpStatusCode.BadRequest, "DownstreamRequestFailed", detail));

        Assert.False(result.Success);
        Assert.False(result.RequiresReconciliation);
        Assert.Equal(expected, result.DeviceBlocked);
    }

    [Fact]
    public async Task An_unresolved_outcome_is_never_marked_blocked()
    {
        var result = await SubmitAsync(new FiscalisationApiException(
            HttpStatusCode.Conflict, "IDEMPOTENCY_RECONCILIATION_REQUIRED", Blocked46669));

        Assert.True(result.RequiresReconciliation);
        Assert.False(result.DeviceBlocked);
    }

    private static Task<FiscalizationResult> SubmitAsync(FiscalisationApiException refusal)
    {
        var client = StubProxy.For<IFiscalisationApiClient>((method, _) =>
            method.Name == nameof(IFiscalisationApiClient.SubmitReceiptAsync)
                ? Task.FromException<SubmitReceiptApiResponse>(refusal)
                : throw new InvalidOperationException($"IFiscalisationApiClient.{method.Name} was not expected."));

        var service = new FiscalizationService(
            client,
            StubProxy.For<IFiscalDeviceConfigCache>((_, _) => Task.FromResult<FiscalConfigApiResponse?>(null)),
            Options.Create(new FiscalisationSettings { Enabled = true }),
            Options.Create(new TaxSettings()),
            NullLogger<FiscalizationService>.Instance);

        return service.FiscalizePreSapInvoiceAsync(
            new InvoiceDto
            {
                DocDate = "2026-12-23",
                DocCurrency = "USD",
                DocTotal = 10m,
                Lines =
                [
                    new InvoiceLineDto
                    {
                        ItemCode = "A", ItemDescription = "Cheese", Quantity = 1, UnitPrice = 10m, GrossPrice = 10m,
                        PriceAfterVat = 10m, GrossTotal = 10m, LineTotal = 10m, WarehouseCode = "KEFGRS"
                    }
                ]
            },
            "KEF-FAC-20261223-000000000001");
    }
}
