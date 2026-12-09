using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.DesktopCreditNotes;

/// <summary>
/// Sends a till credit to the platform, which holds every original this application can still credit.
/// </summary>
/// <remarks>
/// <para>
/// The platform is asked for the original. If it says plainly that it holds nothing, the sale was filed by
/// REVMax before the switch, and REVMax is retired: its code was removed on 2026-12-08 and nothing here can
/// credit its receipts. If the platform cannot be asked, the credit stops there: that is not an answer.
/// </para>
/// <para>
/// A saved credit is finished where its original was found, which its plan records
/// (<see cref="DesktopCreditSource.OnPlatform"/>), so a retry never changes device. A plan saved against a
/// REVMax original is refused with the words it was refused with while REVMax was switched off.
/// </para>
/// </remarks>
public sealed class DesktopCreditFiscalRouter(PlatformDesktopCreditGateway platform) : IDesktopCreditFiscalGateway
{
    /// <summary>What a credit saved against a REVMax original is refused with.</summary>
    internal const string RevmaxRetiredMessage = "REVMax must be enabled for desktop credit notes.";

    public async Task<DesktopCreditSource> ReadOriginalAsync(DesktopSaleEntity sale, CancellationToken ct)
    {
        if (await platform.TryReadOriginalAsync(sale, ct) is { } source) return source;
        // Said plainly rather than as "REVMax must be enabled", which reads like a setting somebody could
        // go and switch on.
        throw new InvalidOperationException(
            "The fiscalisation platform holds no receipt for this sale, and REVMax, which filed sales before "
            + "the switch, has been retired. Nothing here can credit it — raise the credit note in SAP.");
    }

    public Task<FiscalizationResult?> FindAsync(DesktopCreditPlan plan, CancellationToken ct) =>
        plan.Source.OnPlatform ? platform.FindAsync(plan, ct) : throw RevmaxRetired();

    public Task<string?> PreflightAsync(DesktopCreditPlan plan, CancellationToken ct) =>
        plan.Source.OnPlatform ? platform.PreflightAsync(plan, ct) : throw RevmaxRetired();

    public Task<FiscalizationResult> SubmitAsync(DesktopCreditPlan plan, CancellationToken ct) =>
        plan.Source.OnPlatform ? platform.SubmitAsync(plan, ct) : throw RevmaxRetired();

    private static InvalidOperationException RevmaxRetired() => new(RevmaxRetiredMessage);
}
