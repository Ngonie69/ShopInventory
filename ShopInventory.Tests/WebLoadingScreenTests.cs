using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ShopInventory.Tests;

/// <summary>
/// Holds what js/blazor-start.js relies on to take the loading screen away once, and only once a page is drawn.
/// </summary>
/// <remarks>
/// With enhanced navigation on, a page that changes its own address while the app is starting has the whole
/// document fetched again and merged over itself, and the loading screen comes back over a finished page.
/// These read the source; whether the screen really goes needs a browser.
/// </remarks>
public sealed partial class WebLoadingScreenTests
{
    private static readonly string Web = Path.GetFullPath(Path.Combine(ThisFolder(), "..", "ShopInventory.Web"));
    private static readonly string App = Read("Components", "App.razor");
    private static readonly string Start = Read("wwwroot", "js", "blazor-start.js");

    [Fact]
    public void Blazor_is_started_once_with_enhanced_navigation_off()
    {
        Assert.Contains("_framework/blazor.web.js\"]\" autostart=\"false\"", App);
        Assert.Contains("Blazor.start({ ssr: { disableDomPreservation: true } })", Start);

        var starts = Directory.EnumerateFiles(Path.Combine(Web, "wwwroot", "js"), "*.js")
            .Sum(file => Regex.Count(Comments().Replace(File.ReadAllText(file), ""), @"Blazor\.start\("));
        Assert.Equal(1, starts);
    }

    [Fact]
    public void The_app_draws_between_the_loading_screen_and_the_reconnect_dialog()
    {
        var loading = App.IndexOf("id=\"blazor-loading\"", StringComparison.Ordinal);
        var routes = App.IndexOf("<Routes ", StringComparison.Ordinal);
        var reconnect = App.IndexOf("<ReconnectModal />", StringComparison.Ordinal);
        Assert.True(0 < loading && loading < routes && routes < reconnect, $"found at {loading}, {routes}, {reconnect}");

        Assert.Contains("getElementById('blazor-loading')", Start);
        Assert.Contains("getElementById('components-reconnect-modal')", Start);
        Assert.Contains("id=\"components-reconnect-modal\"", Read("Components", "Layout", "ReconnectModal.razor"));
    }

    [Fact]
    public void No_page_asks_for_enhanced_navigation()
    {
        var pages = Directory.EnumerateFiles(Path.Combine(Web, "Components"), "*.razor", SearchOption.AllDirectories).ToList();
        Assert.True(pages.Count > 100, $"only {pages.Count} pages were read");

        Assert.Empty(pages.Where(page => EnhancedNavigation().IsMatch(File.ReadAllText(page))).Select(Path.GetFileName));
    }

    [GeneratedRegex(@"data-enhance|<EditForm[^>]*\sEnhance\b|StreamRendering")]
    private static partial Regex EnhancedNavigation();

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
    private static partial Regex Comments();

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Web, .. path]));

    private static string ThisFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
