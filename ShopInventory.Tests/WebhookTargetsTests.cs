using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>A webhook goes out to the internet, and to this network only where the server's settings say so.</summary>
public sealed class WebhookTargetsTests
{
    [Theory]
    [InlineData("https://hooks.example.com/in")]
    [InlineData("https://8.8.8.8/in")]
    public void An_address_on_the_internet_is_accepted(string url) => Assert.Null(Targets().WhyRefused(url));

    [Theory]
    [InlineData("https://localhost/in")]
    [InlineData("https://127.0.0.1:5432/")]
    [InlineData("https://10.10.10.6:50000/b1s/v1")]
    [InlineData("https://192.168.1.1/")]
    [InlineData("https://172.20.0.4/")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[::ffff:10.0.0.1]/")]
    [InlineData("https://[fd00::1]/")]
    [InlineData("https://2130706433/")]
    [InlineData("http://hooks.example.com/in")]
    [InlineData("ftp://hooks.example.com/in")]
    [InlineData("hooks.example.com")]
    public void Anything_else_is_refused(string url) => Assert.NotNull(Targets().WhyRefused(url));

    [Fact]
    public void A_host_the_settings_name_is_accepted() =>
        Assert.Null(Targets("10.10.10.20").WhyRefused("http://10.10.10.20:8080/in"));

    /// <summary>The name gives nothing away; the address it leads to does, when the connection is opened.</summary>
    [Fact]
    public async Task A_delivery_to_an_internal_address_never_connects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/";

        using var client = new HttpClient(Targets().CreateHandler());
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(url, new StringContent("{}")));

        Assert.Contains("WebhookInternalHosts", refused.Message);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task A_delivery_to_a_named_internal_host_connects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        using var client = new HttpClient(Targets("127.0.0.1").CreateHandler());

        var sending = client.PostAsync(url, new StringContent("{}"));
        using var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());

        Assert.Equal(HttpStatusCode.OK, (await sending).StatusCode);
    }

    private static WebhookTargets Targets(params string[] internalHosts) =>
        new(Options.Create(new SecuritySettings { WebhookInternalHosts = [.. internalHosts] }));
}
