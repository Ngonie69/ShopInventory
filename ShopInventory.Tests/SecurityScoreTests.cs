using ShopInventory.Web.Components.Pages;

namespace ShopInventory.Tests;

/// <summary>
/// Covers the protection score on /security, which counts the account's sign-in protection and
/// nothing else.
/// </summary>
public sealed class SecurityScoreTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void Two_factor_and_a_good_set_of_backup_codes_reach_100(int codesLeft)
    {
        // The page says "Nothing to do here" from five codes up, so nothing may be withheld there.
        Assert.Equal(100, Security.CalculateSecurityScore(twoFactorOn: true, codesLeft));
    }

    [Theory]
    [InlineData(false, 0, 40)]
    [InlineData(true, 0, 80)]
    [InlineData(true, 1, 95)]
    [InlineData(true, 4, 95)]
    public void A_missing_layer_costs_its_own_points(bool twoFactorOn, int codesLeft, int expected)
    {
        Assert.Equal(expected, Security.CalculateSecurityScore(twoFactorOn, codesLeft));
    }
}
