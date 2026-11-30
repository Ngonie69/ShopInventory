using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Services;
using Xunit;

namespace ShopInventory.Tests;

/// <summary>
/// What the Web sends when someone presses Fiscalise.
/// </summary>
/// <remarks>
/// On 2026-11-30 at 07:31 a press for invoice 824078 reached the API with no Idempotency-Key, the only write to
/// <c>/api/invoice</c> from the Web that sent none.
/// </remarks>
public sealed class WebInvoiceFiscaliseKeyTests
{
    [Fact]
    public async Task A_press_carries_an_idempotency_key()
    {
        var api = new Api();

        var result = await Service(api).FiscalizeInvoiceAsync(2438750);

        Assert.True(result.Success);
        var request = Assert.Single(api.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/invoice/2438750/fiscalize", request.Path);
        Assert.False(string.IsNullOrWhiteSpace(request.IdempotencyKey));
    }

    [Fact]
    public async Task Each_press_has_its_own_key_so_a_failed_one_does_not_refuse_the_next()
    {
        // The route answers 200 when fiscalisation fails, and the API remembers a 2xx key for an hour.
        // A key per invoice would have the next press answered "duplicate request" for that hour.
        var api = new Api("{\"success\":false,\"message\":\"SAP could not be reached, so nothing was fiscalised.\"}");
        var service = Service(api);

        Assert.False((await service.FiscalizeInvoiceAsync(2438750)).Success);
        await service.FiscalizeInvoiceAsync(2438750);

        Assert.Equal(2, api.Requests.Count);
        Assert.NotEqual(api.Requests[0].IdempotencyKey, api.Requests[1].IdempotencyKey);
    }

    private static InvoiceService Service(Api api)
        => new(new HttpClient(api) { BaseAddress = new Uri("https://api.example/") }, NullLogger<InvoiceService>.Instance);

    private sealed class Api(string body = "{\"success\":true,\"message\":\"Fiscalised.\"}") : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? IdempotencyKey)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
