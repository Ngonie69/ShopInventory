using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Features.Auth.Passkeys;

namespace ShopInventory.Tests;

/// <summary>The browser names its own site when it uses a passkey; the API decides whether that site is ours.</summary>
public sealed class PasskeyRelyingPartyTests
{
    private const string Ours = "https://sis.kefaloscheese.com";

    [Theory]
    [InlineData(Ours, "sis.kefaloscheese.com", true)]
    [InlineData("https://SIS.kefaloscheese.com/", "sis.kefaloscheese.com", true)]
    [InlineData(Ours, "kefaloscheese.com", true)]
    [InlineData(Ours, "example.com", false)]
    [InlineData("https://sis.kefaloscheese.com.example.com", "sis.kefaloscheese.com.example.com", false)]
    [InlineData("https://example.com", "example.com", false)]
    [InlineData("http://sis.kefaloscheese.com", "sis.kefaloscheese.com", false)]
    [InlineData("https://sis.kefaloscheese.com:8443", "sis.kefaloscheese.com", false)]
    [InlineData("http://localhost:5107", "localhost", false)]
    [InlineData("", "", false)]
    public void Production_takes_its_own_site_only(string origin, string rpId, bool accepted) =>
        Assert.Equal(accepted, !Party(Environments.Production).Create(origin, rpId).IsError);

    [Fact]
    public void Development_also_takes_this_machine() =>
        Assert.False(Party(Environments.Development).Create("http://localhost:5107", "localhost").IsError);

    private static PasskeyRelyingParty Party(string environment) =>
        new(Options.Create(new SecuritySettings { PasskeyOrigins = [Ours] }), new HostEnvironment(environment));

    private sealed class HostEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "ShopInventory";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
