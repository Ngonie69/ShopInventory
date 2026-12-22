using System.Security.Cryptography;
using System.Text;

namespace ShopInventory.Configuration;

/// <summary>
/// How an API key is kept in <c>Security:ApiKeys:n:Key</c>: as <c>sha256:</c> and 64 hex digits, so the
/// file holding it does not hold the key. A plain value still works, because a rotation needs the new key
/// readable until the caller has been given it.
/// </summary>
/// <remarks>
/// SHA-256 without a salt is enough here, unlike for a password: the keys are 32 random bytes, so there is
/// nothing to guess and nothing two of them could share.
/// </remarks>
public static class ApiKeyHash
{
    public const string Prefix = "sha256:";

    /// <summary>The stored form of a key a caller sent. A caller who sends a stored form gets no match.</summary>
    public static string Of(string key) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Whether <paramref name="configured"/> is in the stored form, well written or not.</summary>
    public static bool IsHashed(string? configured) =>
        configured?.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The stored form of a configured value, whichever way it was written. Null when there is no key, or
    /// when it starts like a hash and is not one: that is a mistyped setting, not a key.
    /// </summary>
    public static string? FromConfiguration(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        if (!IsHashed(configured))
        {
            return Of(configured);
        }

        var stored = configured.Trim().ToLowerInvariant();
        return stored.Length == Prefix.Length + 64 && stored.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
            ? stored
            : null;
    }
}
