using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ShopInventory.Web.Middleware;

namespace ShopInventory.Tests;

/// <summary>
/// A page's styles, fonts and scripts come from this site. A stylesheet on another host keeps the page blank until
/// that host answers, which with the internet link down took 21 seconds.
/// </summary>
public sealed partial class WebPagesLoadNothingFromOtherHostsTests
{
    private static readonly string Web = Path.GetFullPath(Path.Combine(ThisFolder(), "..", "ShopInventory.Web"));

    [Fact]
    public void No_page_sheet_or_printed_document_loads_from_another_host()
    {
        var files = new[] { "Components", "Services", "wwwroot" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Web, folder), "*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".razor" or ".cs" or ".css" or ".html")
            .ToList();
        Assert.True(files.Count > 200, $"only {files.Count} files were read");

        var loads = files
            .SelectMany(file => FromAnotherHost().Matches(File.ReadAllText(file)).Select(match => $"{Path.GetFileName(file)}: {match.Value}"))
            .ToList();

        Assert.Empty(loads);
    }

    [Theory]
    [InlineData("<link rel=\"stylesheet\" href=\"https://cdn.jsdelivr.net/x.css\" />")]
    [InlineData("<link\n href=\"https://fonts.googleapis.com/css2\"\n rel=\"stylesheet\">")]
    [InlineData("<script src=\"https://unpkg.com/x.js\"></script>")]
    [InlineData("@import url('https://fonts.googleapis.com/css2');")]
    [InlineData("src: url(https://fonts.gstatic.com/x.woff2)")]
    public void The_search_finds_what_it_looks_for(string text) => Assert.Matches(FromAnotherHost(), text);

    [Fact]
    public void App_razor_fingerprints_every_sheet_and_script_so_browsers_keep_them()
    {
        var app = File.ReadAllText(Path.Combine(Web, "Components", "App.razor"));
        var addresses = SheetOrScript().Matches(app).Select(match => match.Groups["address"].Value).ToList();

        Assert.True(addresses.Count > 15, $"only {addresses.Count} were found");
        Assert.All(addresses, address => Assert.StartsWith("@Assets[", address));
    }

    [Fact]
    public void Every_font_a_sheet_or_document_names_is_there_and_its_address_carries_a_version()
    {
        var lib = Path.Combine(Web, "wwwroot", "lib");
        var sheets = new[] { "fonts/fonts.css", "bootstrap-icons/bootstrap-icons.min.css", "phosphor/regular.css", "phosphor/fill.css" }
            .Select(sheet => Path.Combine(lib, sheet));
        var fonts = sheets
            .SelectMany(sheet => FontAddress().Matches(File.ReadAllText(sheet)).Select(match => (Folder: Path.GetDirectoryName(sheet)!, Address: match.Groups[1].Value)))
            .Concat(FontAddress().Matches(File.ReadAllText(Path.Combine(Web, "Services", "MobileOrderDocumentBuilder.cs")))
                .Select(match => (Folder: Path.Combine(Web, "wwwroot"), Address: match.Groups[1].Value.TrimStart('/'))))
            .Distinct()
            .ToList();

        Assert.Equal(13, fonts.Count);
        Assert.All(fonts, font =>
        {
            Assert.True(File.Exists(Path.Combine(font.Folder, font.Address.Split('?')[0])), $"{font.Address} is missing");
            Assert.Matches(@"-v\d+-|\?.+", font.Address);
        });
    }

    [Theory]
    [InlineData("/lib/fonts/inter-v21-latin.woff2", 200, FontCacheMiddleware.CacheControl)]
    [InlineData("/lib/fonts/inter-v21-latin.woff2", 304, FontCacheMiddleware.CacheControl)]
    [InlineData("/lib/fonts/gone.woff2", 404, "no-cache")]
    [InlineData("/lib/leaflet/leaflet.js", 200, "no-cache")]
    public async Task Only_a_font_that_was_found_is_kept(string path, int status, string expected)
    {
        var response = new StartableResponse();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Request.Path = path;

        await new FontCacheMiddleware(inner =>
        {
            inner.Response.StatusCode = status;
            inner.Response.Headers.CacheControl = "no-cache";
            return Task.CompletedTask;
        }).InvokeAsync(context);
        await response.StartAsync();

        Assert.Equal(expected, context.Response.Headers.CacheControl.ToString());
    }

    /// <summary>A link or script tag, an import, or a url() naming another host. Page links and images are not loads that hold up a page.</summary>
    [GeneratedRegex("""<link\b[^>]*\bhref=\\?["'](https?:)?//|<script\b[^>]*\bsrc=\\?["'](https?:)?//|@import\s+(url\()?\s*["']?(https?:)?//|url\(\s*["']?https?://""")]
    private static partial Regex FromAnotherHost();

    [GeneratedRegex("""<link(?=[^>]*rel="stylesheet")[^>]*?href="(?<address>@Assets\["[^"]+"\]|[^"]*)"|<script src="(?<address>@Assets\["[^"]+"\]|[^"]*)"\s*""")]
    private static partial Regex SheetOrScript();

    [GeneratedRegex("""url\(["']?([^"')]+\.woff2[^"')]*)["']?\)""")]
    private static partial Regex FontAddress();

    private static string ThisFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private sealed class StartableResponse : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _starting = [];

        public override void OnStarting(Func<object, Task> callback, object state) => _starting.Add((callback, state));

        public async Task StartAsync()
        {
            foreach (var (callback, state) in _starting)
            {
                await callback(state);
            }
        }
    }
}
