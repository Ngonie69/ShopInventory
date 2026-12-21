using System.Text.Json.Serialization.Metadata;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// What a backup export leaves out: the values an account or an integration signs in with. The export
/// is a file people download and keep, and restoring one does not read them. The database's own dump is
/// the copy that holds them.
/// </summary>
public static class BackupExportContract
{
    private static readonly Dictionary<Type, string[]> Omitted = new()
    {
        [typeof(User)] =
        [
            nameof(User.PasswordHash),
            nameof(User.TwoFactorSecret),
            nameof(User.TwoFactorBackupCodes)
        ],
        [typeof(Webhook)] = [nameof(Webhook.Secret), nameof(Webhook.CustomHeaders)]
    };

    /// <summary>Written into the export's metadata, so a reader knows what is missing on purpose.</summary>
    public static IReadOnlyList<string> LeftOut { get; } =
    [
        .. Omitted.SelectMany(entry => entry.Value.Select(name => $"{entry.Key.Name}.{name}")),
        "RefreshTokens",
        "SystemConfig.Value where the setting is encrypted"
    ];

    public static IJsonTypeInfoResolver Resolver { get; } = new DefaultJsonTypeInfoResolver
    {
        Modifiers = { OmitSignInValues }
    };

    public static bool HoldsSecret(SystemConfigEntity config) =>
        string.Equals(config.ValueType, "encrypted", StringComparison.OrdinalIgnoreCase);

    private static void OmitSignInValues(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object || !Omitted.TryGetValue(type.Type, out var names))
        {
            return;
        }

        for (var i = type.Properties.Count - 1; i >= 0; i--)
        {
            // JsonPropertyInfo.Name is already camel-cased by the naming policy.
            if (names.Contains(type.Properties[i].Name, StringComparer.OrdinalIgnoreCase))
            {
                type.Properties.RemoveAt(i);
            }
        }
    }
}
