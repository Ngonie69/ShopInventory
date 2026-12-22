using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ShopInventory.Web.Middleware;

namespace ShopInventory.Tests;

/// <summary>
/// The portal runs scripts from its own files only. The policy blocks anything else, so an inline script or
/// an on… attribute added to a page would do nothing in the browser and say so only in its console.
/// </summary>
public sealed partial class WebContentSecurityPolicyTests
{
    [Fact]
    public async Task Scripts_come_from_files_and_the_import_map_by_nonce()
    {
        var first = await PolicyAsync();
        var second = await PolicyAsync();

        var scripts = first.Policy.Split(';', StringSplitOptions.TrimEntries).Single(part => part.StartsWith("script-src", StringComparison.Ordinal));
        Assert.Equal($"script-src 'self' 'nonce-{first.Nonce}'", scripts);
        Assert.NotEqual(first.Nonce, second.Nonce);
    }

    [Fact]
    public void No_page_has_a_script_the_policy_would_block()
    {
        var web = Path.GetFullPath(Path.Combine(ThisFolder(), "..", "ShopInventory.Web"));
        var files = Directory.EnumerateFiles(Path.Combine(web, "Components"), "*.razor", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(web, "wwwroot"), "*.html", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(Path.Combine(web, "wwwroot", "js"), "*.js"))
            .ToList();
        Assert.True(files.Count > 100, $"only {files.Count} files were read");

        var blocked = files
            .SelectMany(file => Blocked().Matches(Comments().Replace(File.ReadAllText(file), "")).Select(match => $"{Path.GetFileName(file)}: {match.Value}"))
            .ToList();

        Assert.Empty(blocked);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img onerror=\"x()\" />")]
    [InlineData("InvokeVoidAsync(\"eval\", code)")]
    public void The_search_finds_what_it_looks_for(string text) => Assert.Matches(Blocked(), text);

    /// <summary>A script tag without a src, an on… attribute that is not Blazor's, or eval by interop.</summary>
    [GeneratedRegex("""<script(?![^>]*\ssrc=)[^>]*>|\son[a-z]+=\\?["'](?!@)|"eval"|javascript:""")]
    private static partial Regex Blocked();

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
    private static partial Regex Comments();

    private static async Task<(string Policy, string? Nonce)> PolicyAsync()
    {
        var response = new StartableResponse();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Request.Host = new HostString("sis.example.com");
        string? nonce = null;

        await new SecurityHeadersMiddleware(inner =>
        {
            nonce = SecurityHeadersMiddleware.ScriptNonceOf(inner);
            return Task.CompletedTask;
        }).InvokeAsync(context);
        await response.StartAsync();

        return (context.Response.Headers.ContentSecurityPolicy.ToString(), nonce);
    }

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
