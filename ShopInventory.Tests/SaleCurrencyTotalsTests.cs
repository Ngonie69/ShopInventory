using ShopInventory.Web.Common;

namespace ShopInventory.Tests;

/// <summary>
/// The per-currency totals /live-transactions draws under its counts and beside each location, and that
/// /desktop-sales draws for a selection.
///
/// What they got wrong: the totals were sorted by amount and only the first two or three shown. From
/// 2026-12-21 the tills sell in ZiG, which is twenty-odd times its dollar worth, and spell it "ZWG" or
/// "ZiG" as they were sent — so a location that sold USD 400 and ZiG in both spellings showed two ZiG
/// figures and no dollars at all.
/// </summary>
public sealed class SaleCurrencyTotalsTests
{
    private sealed record Sale(string? Currency, decimal? Amount);

    [Fact]
    public void Dollars_come_first_however_much_larger_the_ZiG_total_is()
    {
        var totals = SaleCurrency.Totals(
            [new Sale("ZWG", 30_000m), new Sale("USD", 400m), new Sale("ZiG", 5_000m)],
            s => s.Currency, s => s.Amount);

        Assert.Equal([("USD", 400m), ("ZIG", 35_000m)], totals);

        // The two a location row has room for still include the dollars.
        Assert.Equal("USD 400.00 · ZiG 35,000.00", SaleCurrency.MoneyByCurrency(totals.Take(2)));
    }

    [Fact]
    public void ZWL_and_a_sale_with_no_currency_stay_apart_and_after_the_dollars()
    {
        var totals = SaleCurrency.Totals(
            [new Sale(" zwl ", 7m), new Sale(null, 3m), new Sale("usd", 1m), new Sale("ZWG", 2m), new Sale("USD", null)],
            s => s.Currency, s => s.Amount);

        Assert.Equal([("USD", 1m), ("ZIG", 2m), ("ZWL", 7m), ("—", 3m)], totals);
    }

    [Theory]
    [InlineData("ZWG", "ZIG", "ZiG")]
    [InlineData("ZiG", "ZIG", "ZiG")]
    [InlineData(" zig ", "ZIG", "ZiG")]
    [InlineData("USD", "USD", "USD")]
    [InlineData("ZWL", "ZWL", "ZWL")]
    public void Each_ZiG_spelling_is_one_key_and_reads_as_ZiG(string currency, string key, string label)
    {
        Assert.Equal(key, SaleCurrency.Key(currency));
        Assert.Equal(label, SaleCurrency.Label(currency));
    }

    [Fact]
    public void Money_names_the_currency_and_nothing_when_there_is_none()
    {
        Assert.Equal("ZiG 30,500.00", SaleCurrency.Money(30_500m, "ZWG"));
        Assert.Equal("USD 1,200.00", SaleCurrency.Money(1_200m, "USD"));
        Assert.Equal("12.00", SaleCurrency.Money(12m, null));
        Assert.Equal("0.00", SaleCurrency.MoneyByCurrency([]));
    }
}
