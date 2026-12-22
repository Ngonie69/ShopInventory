using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;

namespace ShopInventory.Services;

/// <summary>
/// Where a webhook may be sent: anywhere on the internet, and to a machine on this network only when it is
/// named in <c>Security:WebhookInternalHosts</c>.
/// </summary>
/// <remarks>
/// A delivery is a request this server makes to an address an administrator typed, and its answer is shown
/// on the webhooks page. Unchecked, that reaches whatever this server can: SAP, the databases, services that
/// trust localhost. The address is judged when the connection is opened rather than from the URL, so a name
/// that resolves to an internal address, or a redirect to one, is refused as well.
/// </remarks>
public sealed class WebhookTargets(IOptions<SecuritySettings> security)
{
    public const string HttpClientName = "Webhooks";

    private readonly HashSet<string> _internalHosts =
        new(security.Value.WebhookInternalHosts.Select(host => host.Trim()), StringComparer.OrdinalIgnoreCase);

    /// <summary>Why this address cannot be a webhook's, or null when it can.</summary>
    public string? WhyRefused(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return "The webhook URL must be a full http or https address.";
        }

        if (_internalHosts.Contains(uri.IdnHost))
        {
            return null;
        }

        if (uri.IsLoopback || (IPAddress.TryParse(uri.IdnHost, out var address) && !IsPublic(address)))
        {
            return InternalMessage(uri.IdnHost);
        }

        return uri.Scheme == Uri.UriSchemeHttps ? null : "The webhook URL must start with https://.";
    }

    public SocketsHttpHandler CreateHandler() => new()
    {
        // A proxy would open the connection itself, and the check below would only see the proxy.
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
            await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken)
    };

    private async Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (!_internalHosts.Contains(host))
        {
            addresses = [.. addresses.Where(IsPublic)];
            if (addresses.Length == 0)
            {
                throw new HttpRequestException(InternalMessage(host));
            }
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string InternalMessage(string host) =>
        $"{host} is on the internal network, and webhooks are not sent there. "
        + "If this one should be, add the host to Security:WebhookInternalHosts on the API server.";

    /// <summary>Whether an address is on the internet, rather than this machine, this network or reserved.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return !NotPublic.Any(network => network.Contains(address));
    }

    private static readonly IPNetwork[] NotPublic =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.0.0.0/24", "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/3",
            // IPv6: this machine, private, link and site local, multicast, and the ranges that carry an
            // IPv4 address inside them.
            "::/96", "64:ff9b::/96", "2001::/32", "2002::/16", "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8"
        }.Select(IPNetwork.Parse)
    ];
}
