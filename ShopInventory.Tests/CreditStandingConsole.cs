using System.Net;
using System.Text;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Features.CreditNoteApprovals;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// The fiscal platform's <c>GET /api/receipts/credit-standing</c>, answering a number with the body it sends for it,
/// read through the real client and reader. A number it has no body for is NotFound.
/// </summary>
internal sealed class CreditStandingConsole(params (string InvoiceNo, string Body)[] answers) : HttpMessageHandler
{
    /// <summary>
    /// Invoice 661791 (USD 1,120.35) from a platform that reads ZIMRA's total: REVMax filed it, nobody
    /// registered it, and ZIMRA shows all of it credited by a note the platform has no document for.
    /// </summary>
    public const string CreditedInFullAtZimra = """
        {"origin":"Legacy","invoiceNo":"661791","deviceId":3180,"receiptGlobalNo":100,"currency":"USD",
         "originalTotal":1120.35,"totalCredited":1120.35,"unlistedCredit":1120.35,"remaining":0,"isRegistered":false,
         "credits":[{"documentNo":"Other credits at ZIMRA","sapDocNum":null,"amount":1120.35,"filedByRevMax":true,"unlisted":true}],
         "detail":null}
        """;

    /// <summary>The same invoice from a platform released before that: not registered, so not found.</summary>
    public const string OldConsoleNotFound = """
        {"origin":"NotFound","invoiceNo":"661791","deviceId":0,"receiptGlobalNo":0,"currency":null,
         "originalTotal":0,"totalCredited":0,"remaining":0,"credits":[],
         "detail":"Invoice 661791 was not filed by this console, and no legacy original is registered under it."}
        """;

    /// <summary>And registered there, with one of SAP's two memos among the credits it knows.</summary>
    public const string OldConsoleRegistered = """
        {"origin":"Legacy","invoiceNo":"661791","deviceId":3180,"receiptGlobalNo":100,"currency":"USD",
         "originalTotal":1120.35,"totalCredited":400.00,"remaining":720.35,
         "credits":[{"documentNo":"3180-60001","sapDocNum":60001,"amount":400.00,"filedByRevMax":true}],
         "detail":null}
        """;

    /// <summary>What was asked, in order, as the platform reads the query string.</summary>
    public List<(string? InvoiceNo, string? Currency, string? Total)> Asked { get; } = [];

    public IPlatformCreditStanding Reader()
    {
        var settings = Options.Create(new FiscalisationSettings
        {
            Enabled = true,
            BaseUrl = "https://fiscal.example/",
            ApiKey = "installed-key"
        });
        var http = new HttpClient(this) { BaseAddress = new Uri(settings.Value.BaseUrl) };
        return new PlatformCreditStandingReader(
            new FiscalisationApiClient(http, settings, NullLogger<FiscalisationApiClient>.Instance), settings);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("/api/receipts/credit-standing", request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var invoiceNo = query["invoiceNo"];
        Asked.Add((invoiceNo, query["currency"], query["total"]));

        var body = answers.FirstOrDefault(answer => answer.InvoiceNo == invoiceNo).Body
                   ?? $$"""{"origin":"NotFound","invoiceNo":"{{invoiceNo}}","credits":[],"detail":"No receipt for {{invoiceNo}}."}""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
    }
}
