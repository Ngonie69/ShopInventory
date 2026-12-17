using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Blazored.LocalStorage;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>The API's list of documents the van sales app created. Transport only.</summary>
public interface IVanSalesDocumentService
{
    Task<VanSalesInvoicesResponse> GetInvoicesAsync(
        VanSalesDocumentFilter filter,
        CancellationToken cancellationToken = default);

    /// <summary>Null when the API has no such invoice.</summary>
    Task<VanSalesInvoiceDetailModel?> GetInvoiceAsync(
        string reference,
        CancellationToken cancellationToken = default);

    Task<VanSalesCreditNotesResponse> GetCreditNotesAsync(
        VanSalesDocumentFilter filter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Close an online van sale that never signed as not a sale. Null when it is closed; otherwise the API's
    /// own sentence saying why not.
    /// </summary>
    Task<string?> CloseUnsignedSaleAsync(
        string reference,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sign an online van sale the handset left unsigned, and post it to SAP. The API's own sentence either way.
    /// </summary>
    Task<VanSalesSignAndPostResult> SignAndPostAsync(
        string reference,
        CancellationToken cancellationToken = default);
}

/// <remarks>
/// Throws on a refusal, with the API's own sentence, rather than answering an empty list: an empty van
/// invoice list is a real answer on a quiet day, and one that means "the request failed" must not look like
/// it.
/// </remarks>
public class VanSalesDocumentService(
    HttpClient httpClient,
    ILogger<VanSalesDocumentService> logger,
    ILocalStorageService localStorage,
    CustomAuthStateProvider authStateProvider
) : IVanSalesDocumentService
{
    private const string BaseUrl = "api/van-sales";

    public async Task<VanSalesInvoicesResponse> GetInvoicesAsync(
        VanSalesDocumentFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = BuildQuery(
            ("fromDate", filter.FromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("toDate", filter.ToDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("repUserId", filter.RepUserId?.ToString()),
            ("state", filter.State),
            ("search", filter.Search),
            ("page", filter.Page.ToString(CultureInfo.InvariantCulture)),
            ("pageSize", filter.PageSize.ToString(CultureInfo.InvariantCulture)),
            ("channel", filter.Channel));

        using var response = await SendAuthenticatedAsync(
            () => httpClient.GetAsync($"{BaseUrl}/invoices{query}", cancellationToken));

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                await ExtractErrorMessageAsync(response, "The van sales invoices could not be loaded."));
        }

        return await response.Content.ReadFromJsonAsync<VanSalesInvoicesResponse>(cancellationToken)
               ?? new VanSalesInvoicesResponse();
    }

    public async Task<VanSalesInvoiceDetailModel?> GetInvoiceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAuthenticatedAsync(
            () => httpClient.GetAsync($"{BaseUrl}/invoices/{Uri.EscapeDataString(reference)}", cancellationToken));

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                await ExtractErrorMessageAsync(response, "The invoice could not be loaded."));
        }

        return await response.Content.ReadFromJsonAsync<VanSalesInvoiceDetailModel>(cancellationToken);
    }

    public async Task<string?> CloseUnsignedSaleAsync(
        string reference,
        string reason,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAuthenticatedAsync(() => httpClient.PostAsJsonAsync(
                $"{BaseUrl}/invoices/{Uri.EscapeDataString(reference)}/close",
                new { reason },
                cancellationToken));

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return "Only an administrator may close a van sale as not a sale.";
            }

            return await ExtractErrorMessageAsync(response, "The sale could not be closed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Error closing van sale {Reference} as not a sale", reference);
            return "The close could not reach the API. Try again in a moment.";
        }
    }

    public async Task<VanSalesSignAndPostResult> SignAndPostAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAuthenticatedAsync(() => httpClient.PostAsync(
                $"{BaseUrl}/invoices/{Uri.EscapeDataString(reference)}/sign-and-post",
                content: null,
                cancellationToken));

            if (response.IsSuccessStatusCode)
            {
                var answer = await response.Content.ReadFromJsonAsync<SignAndPostAnswer>(cancellationToken);
                return new VanSalesSignAndPostResult(true, answer?.Message ?? "The sale is signed.");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return new VanSalesSignAndPostResult(
                    false, "Only an administrator may sign and post a van sale from the office.");
            }

            return new VanSalesSignAndPostResult(
                false, await ExtractErrorMessageAsync(response, "The sale could not be signed."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The API may have signed it before the answer was lost. The drawer re-reads the sale either way.
            logger.LogError(ex, "Error signing and posting van sale {Reference}", reference);
            return new VanSalesSignAndPostResult(
                false, "No answer came back from the API. Open the sale again to see whether it was signed.");
        }
    }

    /// <summary>The part of the API's answer the drawer shows.</summary>
    private sealed record SignAndPostAnswer(string? Message);

    public async Task<VanSalesCreditNotesResponse> GetCreditNotesAsync(
        VanSalesDocumentFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = BuildQuery(
            ("fromDate", filter.FromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("toDate", filter.ToDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("state", filter.State),
            ("search", filter.Search),
            ("page", filter.Page.ToString(CultureInfo.InvariantCulture)),
            ("pageSize", filter.PageSize.ToString(CultureInfo.InvariantCulture)),
            ("origin", filter.Origin),
            ("includeCancelled", filter.IncludeCancelled ? null : "false"));

        using var response = await SendAuthenticatedAsync(
            () => httpClient.GetAsync($"{BaseUrl}/credit-notes{query}", cancellationToken));

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                await ExtractErrorMessageAsync(response, "The van sales credit notes could not be loaded."));
        }

        return await response.Content.ReadFromJsonAsync<VanSalesCreditNotesResponse>(cancellationToken)
               ?? new VanSalesCreditNotesResponse();
    }

    private Task<HttpResponseMessage> SendAuthenticatedAsync(Func<Task<HttpResponseMessage>> sendAsync)
        => ApiTokenAuthentication.SendAsync(httpClient, authStateProvider, localStorage, sendAsync, logger);

    private static string BuildQuery(params (string Name, string? Value)[] parameters)
    {
        var pairs = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}")
            .ToList();

        return pairs.Count == 0 ? string.Empty : "?" + string.Join("&", pairs);
    }

    private static async Task<string> ExtractErrorMessageAsync(HttpResponseMessage response, string fallback)
    {
        var content = await response.Content.ReadAsStringAsync();

        if (string.IsNullOrWhiteSpace(content))
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(content);

            if (document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(detail.GetString()))
            {
                return detail.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Not problem details. The fallback still says something.
        }

        return fallback;
    }
}
