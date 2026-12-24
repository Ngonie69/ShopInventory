using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Fiscalization;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// Fiscalises the sales that were left to be fiscalised later, and retries the ones that failed.
///
/// Vending raises an invoice against a cart vendor and prints nothing, so there is no receipt for
/// anyone to wait on and no reason to hold the request open while the platform signs it. The sale is
/// stored <see cref="DesktopSaleFiscalizationStatus.Pending"/> and this picks it up moments later. A
/// shop till sale fiscalises in its own request, and this is what recovers it when that attempt fails.
///
/// It is not optional. Nothing else moves a sale out of Pending or Failed, and
/// <see cref="DesktopSalePostingService"/> only posts sales that have fiscalised — so without this a
/// sale would sit fiscalised-by-nobody and invoiced-by-nobody, indefinitely and silently.
/// </summary>
public sealed class DesktopSaleFiscalisationSweep(
    ApplicationDbContext context,
    DesktopSaleFiscaliser fiscaliser,
    IOptions<DesktopSalePostingSettings> settings,
    ILogger<DesktopSaleFiscalisationSweep> logger)
{
    public async Task<DesktopSaleFiscalisationRunResult> FiscalisePendingSalesAsync(
        CancellationToken cancellationToken = default)
    {
        var options = settings.Value;
        var result = new DesktopSaleFiscalisationRunResult();
        var cutoff = DateTime.UtcNow.Date.AddDays(-options.LookbackDays);

        // The sources this sweep owns — see DesktopSaleFiscalisationRetry.RetriedSources, which the retry
        // command and the console read too.
        var sweptSources = DesktopSaleFiscalisationRetry.RetriedSources();

        // A shop till sale fiscalises inline and was once excluded outright, so one failed attempt at the
        // counter — the device busy, the network down for a moment — left it Failed for good: never
        // retried, and never invoiced, because the posting job takes only fiscalised sales. It is taken
        // now, but not while its own request may still be fiscalising it: the till commits the sale
        // Pending and holds it Pending for the whole round trip.
        var inlineCutoff = DateTime.UtcNow - DesktopSaleFiscalisationRetry.InlineRequestWindow;

        var asksUnresolved = options.UnresolvedFiscalRetryMinutes > 0;
        var unresolvedCutoff = DateTime.UtcNow.AddMinutes(-options.UnresolvedFiscalRetryMinutes);

        var pending = await context.DesktopSales
            .Include(s => s.Lines)
            .Include(s => s.Payments)
            .Where(s => s.DocDate >= cutoff &&
                        sweptSources.Contains(s.SourceSystem) &&
                        // Failed as well as Pending. A failure sets Failed, so selecting on Pending
                        // alone made a single transient error terminal — the sale was never retried,
                        // never invoiced, and the attempt budget below was unreachable.
                        (s.FiscalizationStatus == DesktopSaleFiscalizationStatus.Failed ||
                         (s.FiscalizationStatus == DesktopSaleFiscalizationStatus.Pending &&
                          (s.SourceSystem != SaleSourceSystems.ShopTill || s.CreatedAt < inlineCutoff))) &&
                        // A sale marked for reconciliation may already have a receipt. The platform's
                        // reservation for its number refuses every resubmission until that is settled, and
                        // nothing tells us when it is, so it is asked about again after a wait rather than
                        // every pass. The attempt budget is not applied: a refusal is not an attempt.
                        ((s.FiscalizationRequiresReconciliation &&
                          asksUnresolved &&
                          (s.FiscalizationUnresolvedAtUtc == null || s.FiscalizationUnresolvedAtUtc <= unresolvedCutoff)) ||
                         (!s.FiscalizationRequiresReconciliation &&
                          (s.FiscalizationAttempts < options.MaxFiscalisationAttempts ||
                           // Last refused by a blocked device, which says nothing about the sale.
                           s.FiscalizationBlockedAtUtc != null))))
            // While the devices are blocked a pass stops at its first refusal. Taking turns means no one sale
            // can hold up the rest.
            .OrderBy(s => s.FiscalizationBlockedAtUtc != null)
            .ThenBy(s => s.FiscalizationBlockedAtUtc)
            .ThenBy(s => s.Id)
            .Take(options.BatchSize)
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            return result;
        }

        // The devices were blocked moments ago, for every sale alike, so nothing is offered until the wait is
        // over. A sale refused at the till counts too.
        if (options.BlockedFiscalRetryMinutes > 0)
        {
            var blockedCutoff = DateTime.UtcNow.AddMinutes(-options.BlockedFiscalRetryMinutes);

            if (await context.DesktopSales.AnyAsync(
                    s => s.DocDate >= cutoff &&
                         sweptSources.Contains(s.SourceSystem) &&
                         s.FiscalizationBlockedAtUtc > blockedCutoff,
                    cancellationToken))
            {
                return result;
            }
        }

        logger.LogInformation("Fiscalising {Count} sales left pending.", pending.Count);

        foreach (var sale in pending)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Fiscalisation sweep was cancelled after {Done} of {Total}.", result.Total, pending.Count);
                break;
            }

            // Whether an earlier attempt may already have reached the platform. Read before the call,
            // because FiscaliseAsync increments it.
            var isRetry = DesktopSaleFiscalisationRetry.MayAlreadyBeFiled(sale);

            try
            {
                await fiscaliser.FiscaliseAsync(sale, cancellationToken, isRetry);
            }
            catch (Exception ex)
            {
                // Only the pre-submission lookup throws — FiscaliseAsync swallows everything from the
                // submission itself. So this means we could not establish whether a receipt already
                // exists, and submitting blind is the one thing that must not happen. Leave the sale
                // exactly as it was for the next pass.
                logger.LogWarning(
                    ex,
                    "Skipped fiscalising sale {ExternalReference}: could not establish whether it has "
                    + "already been signed.",
                    sale.ExternalReferenceId);

                context.Entry(sale).State = EntityState.Unchanged;
                result.Failed++;

                // The device did not answer at all, and every other sale in the batch needs the same
                // device. Moving on used to ask it again for each of them, each lookup waiting out the
                // full timeout, so one hung device held this job for hours. A device that answered
                // (busy, say) only stops this sale.
                if (FiscalNoAnswer.IsNoAnswer(ex))
                {
                    logger.LogWarning(
                        "The fiscal device is not answering; leaving the other {Remaining} sales for the next pass.",
                        pending.Count - result.Total);
                    break;
                }

                continue;
            }

            switch (sale.FiscalizationStatus)
            {
                case DesktopSaleFiscalizationStatus.Success:
                    result.Fiscalised++;
                    break;
                case DesktopSaleFiscalizationStatus.Skipped:
                    result.Skipped++;
                    break;
                default:
                    result.Failed++;
                    break;
            }

            // Saved per sale. The receipt may have been signed at FDMS by the time this returns, and
            // losing that to a crash later in the batch would leave the sale looking unfiscalised —
            // which is the state that gets a receipt signed a second time.
            await context.SaveChangesAsync(CancellationToken.None);

            if (sale.FiscalizationBlockedAtUtc is not null)
            {
                logger.LogWarning(
                    "Every fiscal device is blocked, so nothing was sent; leaving the other {Remaining} sales for a "
                    + "later pass: {Message}",
                    pending.Count - result.Total,
                    sale.FiscalError);
                break;
            }
        }

        logger.LogInformation(
            "Fiscalisation sweep finished: {Fiscalised} fiscalised, {Skipped} skipped, {Failed} failed.",
            result.Fiscalised, result.Skipped, result.Failed);

        return result;
    }
}

public sealed class DesktopSaleFiscalisationRunResult
{
    public int Fiscalised { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }

    public int Total => Fiscalised + Skipped + Failed;
}
