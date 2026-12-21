using ShopInventory.Features.DesktopIntegration.Queries.GetManagementSalesReport;

namespace ShopInventory.Tests;

/// <summary>
/// The one key every sales report files a sale's money under. A shop till sends ZiG as "ZWG" or "ZiG"
/// depending on its build, and both must land in one ZiG section rather than two.
/// </summary>
public sealed class ReportCurrencyKeyTests
{
    [Theory]
    [InlineData("USD", "USD")]
    [InlineData(" usd ", "USD")]
    [InlineData("ZWG", "ZIG")]
    [InlineData("ZiG", "ZIG")]
    [InlineData("ZIG", "ZIG")]
    [InlineData(" zwg", "ZIG")]
    [InlineData("ZAR", "ZAR")]
    [InlineData(null, ManagementSalesRollup.NotRecorded)]
    [InlineData("", ManagementSalesRollup.NotRecorded)]
    [InlineData("  ", ManagementSalesRollup.NotRecorded)]
    public void Every_spelling_of_a_currency_has_one_key(string? stored, string key) =>
        Assert.Equal(key, ManagementSalesRollup.CurrencyKey(stored));

    [Fact]
    public void The_old_Zimbabwe_dollar_is_not_ZiG()
    {
        // ZWL is the retired Zimbabwe dollar: a different currency, never added to ZiG.
        Assert.Equal("ZWL", ManagementSalesRollup.CurrencyKey("ZWL"));
        Assert.NotEqual(ManagementSalesRollup.Zig, ManagementSalesRollup.CurrencyKey("zwl"));
    }
}
