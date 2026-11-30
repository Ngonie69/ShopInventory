using System.Globalization;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;
using ShopInventory.Services;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Features.VanSalesCompatibility.Queries.GetVanSalesFiscalLease;

/// <summary>
/// Issues a van handset the fiscal lease it needs to sign its own receipts while offline.
///
/// The handset cannot ask anything once it loses signal, so this reply has to carry every fact a receipt
/// depends on: who it signs as, which day it signs into, the number to start from, and the tax on every
/// item it might sell. What it cannot carry is certainty about the future — the day may close, the
/// certificate may expire — so the handset re-checks all of that against its own clock before each sale.
///
/// Where a fact is missing, this handler leaves it out rather than filling it in. An item with no VAT
/// group, or a group with no tax id for this taxpayer, is simply absent from
/// <see cref="VanSalesFiscalLeaseDto.ItemTaxes"/>, and the handset then refuses to sell it offline by
/// name. A plausible default here would instead print a receipt with the wrong tax on it, which nothing
/// downstream can detect and no one finds until the fiscal day's file is rejected.
/// </summary>
public sealed class GetVanSalesFiscalLeaseHandler(
    ApplicationDbContext db,
    IFiscalDeviceConfigCache configCache,
    IFiscalisationApiClient fiscalisationClient,
    ISAPServiceLayerClient sapClient,
    IOptions<FiscalisationSettings> fiscalisationOptions,
    IOptions<RevmaxSettings> revmaxOptions,
    IOptions<TaxSettings> taxOptions,
    ILogger<GetVanSalesFiscalLeaseHandler> logger
) : IRequestHandler<GetVanSalesFiscalLeaseQuery, ErrorOr<VanSalesFiscalLeaseDto>>
{
    private const string FiscalDayOpenedStatus = "FiscalDayOpened";

    /// <summary>Local wall clock, no offset — see <see cref="VanSalesFiscalLeaseDto.FiscalDayOpenedAt"/>.</summary>
    private const string LocalDateFormat = "yyyy-MM-dd'T'HH:mm:ss";

    public async Task<ErrorOr<VanSalesFiscalLeaseDto>> Handle(
        GetVanSalesFiscalLeaseQuery query,
        CancellationToken cancellationToken)
    {
        var settings = fiscalisationOptions.Value;

        if (!settings.Enabled)
        {
            return Error.Failure(
                "VanSalesCompatibility.FiscalisationDisabled",
                "Fiscalisation is switched off on this server, so no offline lease can be issued.");
        }

        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == query.UserId, cancellationToken);

        if (user is null || !user.IsActive)
        {
            return Error.Unauthorized("VanSalesCompatibility.Unauthenticated", "User is not authenticated.");
        }

        // Under REVMax there is no signing authority to lease out. The card is on the office network,
        // the handset cannot reach it, and everything below this point — the nomination, the device
        // configuration, the fiscal day status — is the in-house platform's, which is dormant while it
        // waits on ZIMRA. Asking it anyway is how this route came to fail for the whole fleet.
        //
        // The tax table is issued regardless, and that is the point of answering rather than refusing:
        // it is not the signing half. SalesTaxContext on the handset reads these rates, and they are
        // bound into every money figure on every screen, so a handset with no table prices the whole
        // catalogue at one standard percentage — including the zero-rated part of it.
        if (!settings.UsesPlatform)
        {
            var revmax = revmaxOptions.Value;
            return await BuildOfficeFiscalisedLeaseAsync(
                settings, revmax.TaxIdMappings, revmax.DefaultTaxId, "REVMax", cancellationToken);
        }

        // The same test the van endpoints use to decide what an unstamped sale means, so a handset handed
        // an office-fiscalised lease here is never then flagged for failing to sign.
        var deviceId = user.FiscalDeviceId ?? 0;
        if (!settings.HandsetSigns(user.FiscalDeviceId))
        {
            // This handset has no ZIMRA device of its own, so there is no chain for it to sign into. That
            // is the fleet as it stands: ZIMRA registers the platform's devices in Online mode, which
            // signs on the server, and a handset needs an Offline-mode device to sign for itself. So the
            // office fiscalises this van's sales exactly as it did under REVMax, and the handset gets the
            // same answer it got then. That is the tax table, with the platform's tax ids, and no signing
            // authority. Refusing here instead would take the rates away from the whole fleet.
            return await BuildOfficeFiscalisedLeaseAsync(
                settings, settings.TaxIdMappings, settings.DefaultTaxId, "platform", cancellationToken);
        }

        // Only the nominated handset may sign on this device's chain, and it is settled before the
        // platform is troubled for config or status: a handset that may not sign has no use for either.
        var nomination = await db.FiscalDeviceOfflineLeases
            .FirstOrDefaultAsync(row => row.DeviceId == deviceId, cancellationToken);

        if (nomination?.HolderUserId is null)
        {
            return Error.Validation(
                "VanSalesCompatibility.OfflineLeaseUnassigned",
                "No handset is nominated to sign offline on this fiscal device. The office gives it to " +
                "one van at a time.");
        }

        if (nomination.HolderUserId != query.UserId)
        {
            var holder = string.IsNullOrWhiteSpace(nomination.HolderLabel)
                ? "Another handset"
                : nomination.HolderLabel;

            return Error.Validation(
                "VanSalesCompatibility.OfflineLeaseHeldElsewhere",
                $"{holder} is signing offline on this fiscal device today, and only one handset can. Ask " +
                "the office to move it before driving out of coverage.");
        }

        // The holder checking in. Written from a query, which is not the pattern — but what it records is
        // the handset's own queue depth, and this is the only moment the server hears it. Recorded before
        // the platform calls below so a check-in still lands when the platform is unreachable.
        RecordHolderCheckIn(nomination, query.PendingSales);
        await db.SaveChangesAsync(cancellationToken);

        var config = await configCache.TryGetAsync(deviceId, cancellationToken);
        if (config is null)
        {
            return Error.Failure(
                "VanSalesCompatibility.FiscalConfigUnavailable",
                $"The fiscal configuration for device {deviceId} could not be read.");
        }

        FiscalStatusApiResponse status;

        try
        {
            status = await fiscalisationClient.GetFiscalStatusAsync(deviceId, cancellationToken);
        }
        catch (FiscalisationApiException ex)
        {
            logger.LogWarning(
                ex,
                "Could not read fiscal status for device {DeviceId} while issuing a van sales lease.",
                deviceId);

            return Error.Failure(
                "VanSalesCompatibility.FiscalStatusUnavailable",
                $"The fiscal day status for device {deviceId} could not be read: {ex.Message}");
        }

        var taxes = VanSalesFiscalLeaseMapper.BuildTaxes(config, DateTime.Now);
        var itemTaxes = await BuildItemTaxesAsync(settings, taxes, cancellationToken);

        var lease = new VanSalesFiscalLeaseDto
        {
            DeviceId = deviceId,
            DeviceSerialNo = config.DeviceSerialNo,
            QrUrl = config.QrUrl,

            FiscalDayNo = status.FiscalDayNo ?? 0,
            FiscalDayOpenedAt = FormatLocal(status.FiscalDayOpened),
            FiscalDayOpen = string.Equals(
                status.FiscalDayStatus?.Trim(),
                FiscalDayOpenedStatus,
                StringComparison.OrdinalIgnoreCase),
            TaxPayerDayMaxHrs = config.TaxPayerDayMaxHrs,
            CertificateValidTill = FormatLocal(config.CertificateValidTill),

            // The lease hands over the next free position, not the last used one. The handset signs from
            // here and never asks again until it reconnects, so an off-by-one is a duplicated receipt
            // number rather than a cosmetic slip.
            NextGlobalNo = (status.LastReceiptGlobalNo ?? 0) + 1,
            NextCounter = status.LastReceiptCounter + 1,

            Taxes = taxes,
            ItemTaxes = itemTaxes
        };

        logger.LogInformation(
            "Issued a fiscal lease for device {DeviceId} to user {UserId}: day {FiscalDayNo} " +
            "({DayStatus}), next receipt {NextGlobalNo}/{NextCounter}, {TaxCount} taxes, {ItemCount} items.",
            deviceId,
            query.UserId,
            lease.FiscalDayNo,
            status.FiscalDayStatus,
            lease.NextGlobalNo,
            lease.NextCounter,
            lease.Taxes.Count,
            lease.ItemTaxes.Count);

        return lease;
    }

    /// <summary>
    /// The lease for a fleet the office fiscalises for: the tax table, and none of the signing half.
    /// </summary>
    /// <remarks>
    /// Every field that would name a signing authority is left at its default — no device, no QR
    /// address, no certificate, no day, and a sequence of zero. That is deliberate and it is what the
    /// handset checks: a lease naming no device is refused as a signing credential by
    /// <c>OfflineSalePolicy.EvaluateLease</c>, so this cannot become a licence to sign offline if the
    /// handset is ever put back into its on-device mode while the office is fiscalising its sales.
    ///
    /// <para>The rates still have to arrive, and today they do not — the handset discards a lease with
    /// no device before it reads them. Fixing that is the matching change in the handset repo; issuing
    /// the table here is what it needs to land against.</para>
    /// </remarks>
    private async Task<ErrorOr<VanSalesFiscalLeaseDto>> BuildOfficeFiscalisedLeaseAsync(
        FiscalisationSettings settings,
        IReadOnlyDictionary<string, int> taxIdsByVatGroup,
        int defaultTaxId,
        string provider,
        CancellationToken cancellationToken)
    {
        var taxes = VanSalesFiscalLeaseMapper.BuildProviderTaxes(
            taxIdsByVatGroup,
            defaultTaxId,
            taxOptions.Value,
            out var conflictingTaxIds);

        if (conflictingTaxIds.Count > 0)
        {
            logger.LogWarning(
                "Left {ConflictCount} {Provider} tax id(s) out of the van sales tax table because two VAT "
                + "groups gave them different rates: {TaxIds}. The provider's TaxIdMappings and "
                + "Tax:RatesByTaxCode disagree, and items in those groups cannot be priced on a handset.",
                conflictingTaxIds.Count,
                provider,
                string.Join(", ", conflictingTaxIds.Order()));
        }

        Dictionary<string, string> vatGroupsByItem;

        try
        {
            vatGroupsByItem = await sapClient.GetItemVatGroupsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Same call as the platform path makes and the same judgement: a table with rates but no
            // item map still lets a handset keep the map it holds, whereas failing the whole call
            // leaves a van that has signal right now with nothing at all.
            logger.LogWarning(
                ex, "Could not read item VAT groups from SAP while issuing an office-fiscalised lease.");
            vatGroupsByItem = [];
        }

        var itemTaxes = VanSalesFiscalLeaseMapper.BuildItemTaxes(
            vatGroupsByItem,
            taxIdsByVatGroup,
            defaultTaxId,
            settings.DefaultHsCode,
            taxes,
            out var unmappedGroups,
            await ReadHsCodesAsync(cancellationToken));

        if (unmappedGroups.Count > 0)
        {
            logger.LogWarning(
                "Left {UnmappedCount} VAT group(s) out of the van sales tax table because no {Provider} tax "
                + "id resolves for them: {Groups}.",
                unmappedGroups.Count,
                provider,
                string.Join(", ", unmappedGroups.Order()));
        }

        // Debug: every handset asks for this on each sync, and the answer is the same table every time (116
        // identical lines in nine hours on 2026-11-30). The unmapped-group warning above is the one to read.
        logger.LogDebug(
            "Issued an office-fiscalised van sales tax table with {Provider} tax ids: {TaxCount} taxes, "
            + "{ItemCount} items. No signing authority is leased, because the office fiscalises these sales.",
            provider,
            taxes.Count,
            itemTaxes.Count);

        return new VanSalesFiscalLeaseDto
        {
            Taxes = taxes,
            ItemTaxes = itemTaxes
        };
    }

    /// <summary>
    /// Notes that the holder has signal and how much it is still carrying.
    /// </summary>
    /// <remarks>
    /// <paramref name="pendingSales"/> being null is recorded as null and not as zero. The difference
    /// decides whether the office can hand this device to another van without stranding signed receipts,
    /// and a handset that never said anything has not said there is nothing.
    ///
    /// The release stamp is cleared whenever the queue is not empty, so it always means "was clear at this
    /// moment" rather than "was clear once".
    /// </remarks>
    private static void RecordHolderCheckIn(FiscalDeviceOfflineLeaseEntity nomination, int? pendingSales)
    {
        var now = DateTime.UtcNow;

        nomination.HolderLastSeenAtUtc = now;
        nomination.HolderPendingSales = pendingSales;
        nomination.ReleasedAtUtc = pendingSales == 0 ? now : null;
        nomination.UpdatedAt = now;
    }

    /// <summary>
    /// Each item's HS code from the local copy of <c>OITM.FrgnName</c>, which the Item Tax Groups sync
    /// fills. Empty on failure: the items then carry the default HS code, as they all did before.
    /// </summary>
    private async Task<Dictionary<string, string>> ReadHsCodesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await db.SapItemTaxGroups
                .AsNoTracking()
                .Where(row => row.HsCode != null)
                .Select(row => new { row.ItemCode, row.HsCode })
                .ToListAsync(cancellationToken);

            return rows
                .GroupBy(row => row.ItemCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().HsCode!, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read item HS codes; the lease carries the default HS code throughout.");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Reads SAP's VAT groups and hands them to <see cref="VanSalesFiscalLeaseMapper"/>.
    /// </summary>
    private async Task<List<VanSalesFiscalItemTaxDto>> BuildItemTaxesAsync(
        FiscalisationSettings settings,
        List<VanSalesFiscalTaxDto> taxes,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> vatGroupsByItem;

        try
        {
            vatGroupsByItem = await sapClient.GetItemVatGroupsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A lease with no item map is still worth issuing: the handset keeps whatever map it already
            // holds, and refuses anything it cannot account for. Failing the whole call would instead
            // leave a van that has signal right now with nothing at all.
            logger.LogWarning(ex, "Could not read item VAT groups from SAP while issuing a fiscal lease.");
            return [];
        }

        var itemTaxes = VanSalesFiscalLeaseMapper.BuildItemTaxes(
            vatGroupsByItem, settings, taxes, out var unmappedGroups, await ReadHsCodesAsync(cancellationToken));

        if (unmappedGroups.Count > 0)
        {
            logger.LogWarning(
                "Left {UnmappedCount} VAT group(s) out of the fiscal lease because no FDMS tax id " +
                "resolves for them: {Groups}. Items in those groups cannot be sold offline.",
                unmappedGroups.Count,
                string.Join(", ", unmappedGroups.Order()));
        }

        return itemTaxes;
    }

    private static string? FormatLocal(DateTime? value) =>
        value is null || value.Value == default
            ? null
            : value.Value.ToString(LocalDateFormat, CultureInfo.InvariantCulture);
}
