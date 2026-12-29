using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sales;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.Models;

namespace ShopInventory.Services;

/// <summary>
/// SAP's exchange rate on given days, for a report that states foreign-currency sales in USD.
/// </summary>
/// <remarks>
/// SAP keys a rate per day and books each document at its own day's, so a report has to as well: one rate
/// for a whole month is wrong as soon as SAP's changes within it. The days come from what
/// <see cref="ExchangeRateMonitor"/> recorded. The monitor reads no further back than yesterday, so a day
/// keyed late is not among them; only those days are asked of SAP.
/// </remarks>
public sealed class SapDayRates(
    ApplicationDbContext db,
    ISAPServiceLayerClient sapClient,
    IOptions<SAPSettings> sapSettings,
    ILogger<SapDayRates> logger)
{
    private const string Usd = "USD";

    /// <summary>How long a report waits on SAP for the days the monitor has not recorded.</summary>
    private static readonly TimeSpan SapDeadline = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many units of the currency one US dollar buys on each day asked for. A day SAP has no rate for,
    /// or whose rate could not be read, is absent. Currencies may be in any spelling, and are answered in it.
    /// </summary>
    public async Task<IReadOnlyDictionary<(string Currency, DateOnly Day), decimal>> PerUsdAsync(
        IReadOnlyCollection<(string Currency, DateOnly Day)> days, CancellationToken cancellationToken)
    {
        var rates = new Dictionary<(string Currency, DateOnly Day), decimal>();
        if (days.Count == 0)
        {
            return rates;
        }

        var codes = days.Select(d => SapCurrencyCodes.ToSapCode(d.Currency)).Distinct().ToList();
        var from = days.Min(d => d.Day);
        var to = days.Max(d => d.Day);

        var recorded = (await db.ExchangeRateObservations
                .AsNoTracking()
                .Where(o => codes.Contains(o.Currency)
                            && o.SupersededAtUtc == null
                            && o.LocalCurrency == Usd
                            && o.RateDate >= from
                            && o.RateDate <= to)
                .Select(o => new { o.Currency, o.RateDate, o.Rate, o.IndirectQuotation })
                .ToListAsync(cancellationToken))
            .ToLookup(
                o => (o.Currency, o.RateDate),
                o => new SapCurrencyRateSettings(Usd, null, o.IndirectQuotation).ForeignPerLocal(o.Rate));

        var missing = new List<(string Currency, DateOnly Day)>();
        foreach (var day in days.Distinct())
        {
            var perUsd = recorded[(SapCurrencyCodes.ToSapCode(day.Currency), day.Day)].FirstOrDefault();
            if (perUsd > 0)
            {
                rates[day] = perUsd;
            }
            else
            {
                missing.Add(day);
            }
        }

        if (missing.Count > 0 && sapSettings.Value.Enabled)
        {
            await AskSapAsync(missing, rates, cancellationToken);
        }

        return rates;
    }

    private async Task AskSapAsync(
        List<(string Currency, DateOnly Day)> missing,
        Dictionary<(string Currency, DateOnly Day), decimal> rates,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(SapDeadline);

        try
        {
            var settings = await sapClient.GetCurrencyRateSettingsAsync(deadline.Token);
            if (!string.Equals(settings.LocalCurrency, Usd, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("SAP's local currency is {LocalCurrency}, so its rates do not price sales in USD.", settings.LocalCurrency);
                return;
            }

            foreach (var day in missing)
            {
                try
                {
                    var lookup = await sapClient.GetCurrencyRateAsync(
                        SapCurrencyCodes.ToSapCode(day.Currency), day.Day.ToDateTime(TimeOnly.MinValue), deadline.Token);
                    if (lookup.IsKeyed && settings.ForeignPerLocal(lookup.Rate) is > 0 and var perUsd)
                    {
                        rates[day] = perUsd;
                    }
                }
                catch (SapRequestRejectedException ex)
                {
                    // SAP does not hold this currency at all; the other days may still have a rate.
                    logger.LogWarning(ex, "SAP refused the {Currency} rate for {Day}.", day.Currency, day.Day);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The report still stands on the days that have a rate, and names the ones that do not.
            logger.LogWarning(ex, "Could not read SAP's rate for {Count} day(s) the rate monitor has not recorded.", missing.Count);
        }
    }
}
