using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ShopInventory.Tests;

/// <summary>
/// A page gets a file by an address of the portal's own, which signs the request in from the browser's
/// session cookie. The API's address wants a token, and no browser has held one since the sign-ins moved to
/// the server: every crate POD answered 401 from that day until the pages stopped asking there.
/// </summary>
public sealed partial class BrowserFileAddressTests
{
    private static readonly string Web = Path.GetFullPath(Path.Combine(ThisFolder(), "..", "ShopInventory.Web"));

    [Fact]
    public void No_page_sends_the_browser_to_the_api_for_a_file()
    {
        var asked = PageSources().SelectMany(source => FileCall().Matches(source.Text)
            .Select(match => (source.Name, Address: match.Groups["address"].Value))).ToList();
        Assert.True(asked.Count >= 10, $"only {asked.Count} calls were found");

        Assert.Empty(asked.Where(call => ApiAddress().IsMatch(call.Address)));
    }

    [Fact]
    public void Every_download_address_a_page_uses_is_served()
    {
        var served = Served().Matches(File.ReadAllText(Path.Combine(Web, "Program.cs"))).Select(match => match.Groups[1].Value).ToHashSet();
        var used = PageSources().SelectMany(source => Used().Matches(source.Text)).Select(match => match.Groups[1].Value).ToHashSet();

        Assert.Contains("crate-attachment", used);
        Assert.Empty(used.Except(served));
    }

    [Theory]
    [InlineData("attachment.DownloadUrl")]
    [InlineData("$\"/api/document/attachments/{id}/download\"")]
    public void The_search_knows_an_api_address(string address) => Assert.Matches(ApiAddress(), address);

    private static IEnumerable<(string Name, string Text)> PageSources() =>
        Directory.EnumerateFiles(Path.Combine(Web, "Components"), "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".razor", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal))
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file)));

    [GeneratedRegex("""(?:createAuthenticatedObjectUrl|downloadAuthenticatedFile)",\s*(?<address>\$?"[^"]*"|[^,;]+)""")]
    private static partial Regex FileCall();

    [GeneratedRegex(@"DownloadUrl|/api/")]
    private static partial Regex ApiAddress();

    [GeneratedRegex("""MapGet\("/download/([a-z-]+)/""")]
    private static partial Regex Served();

    [GeneratedRegex(@"\$""/download/([a-z-]+)/")]
    private static partial Regex Used();

    private static string ThisFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
