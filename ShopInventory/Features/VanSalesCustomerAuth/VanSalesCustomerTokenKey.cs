using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using ShopInventory.Configuration;

namespace ShopInventory.Features.VanSalesCustomerAuth;

/// <summary>
/// What a van sales customer's access token is signed with and addressed to. Derived from the staff secret
/// rather than configured, so there is nothing to set on a server and nothing to forget: the customer key
/// cannot be turned back into the staff secret, and a token signed with either is refused as the other.
/// </summary>
public static class VanSalesCustomerTokenKey
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("ShopInventory van sales customer access token v1");

    public static string Audience(JwtSettings jwt) => $"{jwt.Audience}/van-sales-customer";

    public static SymmetricSecurityKey SigningKey(JwtSettings jwt) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(jwt.SecretKey), outputLength: 32, info: Purpose));
}
