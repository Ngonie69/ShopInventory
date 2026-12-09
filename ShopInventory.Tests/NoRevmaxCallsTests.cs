using System.Text.RegularExpressions;

namespace ShopInventory.Tests;

/// <summary>
/// REVMax (device 22862, at 172.16.16.201) filed sales before the switch to the fiscalisation platform on
/// 2026-09-30. Its client and every path that called it were removed on 2026-12-08: nothing in the API or
/// the web app may ask REVMax anything again. This fails, naming file and line, on any line under
/// <c>ShopInventory/</c> or <c>ShopInventory.Web/</c> that names its address, its API, its client or one of
/// its routes. The cut-over hold-back (<c>RevmaxCutoverSettings</c>, <c>Revmax:LastFilingDate</c>) never asks
/// REVMax and is not flagged.
/// </summary>
public sealed class NoRevmaxCallsTests
{
    private static readonly string[] ScannedFolders = ["ShopInventory", "ShopInventory.Web"];

    private static readonly string[] ScannedExtensions = [".cs", ".razor", ".json", ".js"];

    private static readonly string[][] SkippedFolders =
    [
        ["bin"],
        ["obj"],
        ["node_modules"],
        ["wwwroot", "lib"],
    ];

    /// <summary>
    /// REVMax's address, its API's name, its client and the routes the client called. Route names too common
    /// to be REVMax's alone (GetInvoice, GetDayStatus, GetLicense, ZReport) are caught through
    /// <c>RevmaxAPI/</c>, which every one of its routes started with.
    /// </summary>
    internal static readonly Regex Forbidden = new(
        @"172\.16\.16\.201|RevmaxAPI|\bI?RevmaxClient\b|TransactMExt|\bTransactM(Async|Request|Response)?\b|\bGetCardDetails\b"
        + @"|\bGetUnProcessedInvoicesSummary\b|\bSetLicense\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Nothing_in_the_API_or_the_web_app_calls_REVMax()
    {
        var root = RepositoryRoot();
        var hits = new List<string>();
        var scanned = 0;

        foreach (var folder in ScannedFolders)
        {
            var path = Path.Combine(root, folder);
            Assert.True(Directory.Exists(path), $"{path} is not there to scan.");

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if (!ScannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
                    || IsSkipped(Path.GetRelativePath(path, file)))
                {
                    continue;
                }

                scanned++;
                var lineNumber = 0;
                foreach (var line in File.ReadLines(file))
                {
                    lineNumber++;
                    if (Forbidden.IsMatch(line))
                    {
                        hits.Add($"{Path.GetRelativePath(root, file)}:{lineNumber}: {line.Trim()}");
                    }
                }
            }
        }

        Assert.True(scanned > 100, $"Only {scanned} files were scanned; the scan is not looking where it should.");
        Assert.True(
            hits.Count == 0,
            "REVMax is retired and must not be called. Remove these lines:" + Environment.NewLine
            + string.Join(Environment.NewLine, hits));
    }

    [Theory]
    [InlineData("http://172.16.16.201:8001/")]
    [InlineData("api/RevmaxAPI/GetInvoice/123")]
    [InlineData("api/revmaxapi/ZReport")]
    [InlineData("private readonly IRevmaxClient _revmax;")]
    [InlineData("services.AddHttpClient<RevmaxClient>();")]
    [InlineData("await client.TransactMExtAsync(request);")]
    [InlineData("\"TransactM\"")]
    [InlineData("var request = new TransactMRequest();")]
    [InlineData("GetCardDetails")]
    [InlineData("GetUnProcessedInvoicesSummary")]
    [InlineData("SetLicense")]
    public void The_scan_recognises_a_call_to_REVMax(string line)
    {
        Assert.Matches(Forbidden, line);
    }

    [Theory]
    [InlineData("services.Configure<RevmaxCutoverSettings>(configuration.GetSection(RevmaxCutoverSettings.SectionName));")]
    [InlineData("\"Revmax\": { \"LastFilingDate\": \"2026-09-30\" }")]
    [InlineData("Revmax:LastFilingDate")]
    [InlineData("RevmaxCutoverFiscalizationService.HistoryUnavailableErrorCode")]
    [InlineData("public bool FiledByRevMax { get; init; }")]
    [InlineData("await sapClient.GetInvoiceByDocEntryAsync(docEntry, ct);")]
    [InlineData("var mode = TransactionMode.Online;")]
    public void The_scan_leaves_the_cut_over_and_REVMax_history_alone(string line)
    {
        Assert.DoesNotMatch(Forbidden, line);
    }

    private static bool IsSkipped(string relativePath)
    {
        var parts = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var skipped in SkippedFolders)
        {
            for (var start = 0; start + skipped.Length < parts.Length; start++)
            {
                if (skipped.Select((name, offset) => string.Equals(parts[start + offset], name, StringComparison.OrdinalIgnoreCase))
                    .All(match => match))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ShopInventory.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
