using ErrorOr;
using Fido2NetLib;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Errors;
using ShopInventory.Configuration;

namespace ShopInventory.Features.Auth.Passkeys;

/// <summary>
/// The site a passkey belongs to. The browser says which one it is on; only a site in
/// <see cref="SecuritySettings.PasskeyOrigins"/> is accepted, and this machine's own while developing.
/// </summary>
public sealed class PasskeyRelyingParty(IOptions<SecuritySettings> security, IHostEnvironment environment)
{
    private const string ServerName = "Shop Inventory";

    public ErrorOr<Fido2> Create(string requestedOrigin, string rpId)
    {
        if (string.IsNullOrWhiteSpace(requestedOrigin) || string.IsNullOrWhiteSpace(rpId))
        {
            return Errors.Auth.InvalidPasskeyContext;
        }

        if (!Uri.TryCreate(requestedOrigin.Trim(), UriKind.Absolute, out var originUri))
        {
            return Errors.Auth.InvalidPasskeyContext;
        }

        var normalizedRpId = rpId.Trim().ToLowerInvariant();
        var normalizedHost = originUri.Host.Trim().ToLowerInvariant();
        var origin = originUri.GetLeftPart(UriPartial.Authority);
        var allowed = (originUri.Scheme == Uri.UriSchemeHttps
                       && security.Value.PasskeyOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
                      || (originUri.IsLoopback && environment.IsDevelopment());

        if (!allowed)
        {
            return Errors.Auth.InvalidPasskeyContext;
        }

        if (!normalizedHost.Equals(normalizedRpId, StringComparison.Ordinal) &&
            !normalizedHost.EndsWith($".{normalizedRpId}", StringComparison.Ordinal))
        {
            return Errors.Auth.InvalidPasskeyContext;
        }

        return new Fido2(new Fido2Configuration
        {
            RPName = ServerName,
            RPID = normalizedRpId,
            Origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                origin
            }
        });
    }
}