using ShopInventory.Web.Models;
using System.Net.Http.Json;

namespace ShopInventory.Web.Services;

public interface IQuotationService
{
    Task<QuotationListResponse?> GetQuotationsAsync(int page = 1, int pageSize = 20, QuotationStatus? status = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null);
    Task<QuotationListResponse?> GetQuotationsFromSAPAsync(int page = 1, int pageSize = 20, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null);
    Task<QuotationDto?> GetQuotationByIdAsync(int id);
    Task<QuotationDto?> GetQuotationFromSAPByDocEntryAsync(int docEntry);
    Task<QuotationDto?> GetQuotationByNumberAsync(string quotationNumber);
    Task<byte[]?> GetQuotationPdfAsync(int id);
    Task<byte[]?> GetQuotationPdfFromSAPAsync(int docEntry);
    Task<QuotationDto?> ApplyStandardVatAsync(int id);
    Task<QuotationDto?> RepriceQuotationAsync(int id, CreateQuotationRequest request);
    Task<QuotationDto?> CreateQuotationAsync(CreateQuotationRequest request);
    Task<QuotationDto?> UpdateQuotationAsync(int id, CreateQuotationRequest request);
    Task<QuotationDto?> UpdateStatusAsync(int id, QuotationStatus status, string? comments = null);
    Task<QuotationDto?> ApproveAsync(int id);
    Task<QuotationConversionResult> ConvertToSalesOrderAsync(int id);
    Task<QuotationConversionResult> ConvertSapQuotationToSalesOrderAsync(int docEntry);
    Task<bool> DeleteQuotationAsync(int id);
}

/// <summary>The sales order a conversion made, or the reason it was refused.</summary>
public sealed record QuotationConversionResult(SalesOrderDto? SalesOrder, string? Error);

public class QuotationService : IQuotationService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<QuotationService> _logger;

    public QuotationService(HttpClient httpClient, ILogger<QuotationService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<QuotationListResponse?> GetQuotationsAsync(int page = 1, int pageSize = 20,
        QuotationStatus? status = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null)
    {
        try
        {
            var queryParams = new List<string> { $"page={page}", $"pageSize={pageSize}" };

            if (status.HasValue)
                queryParams.Add($"status={(int)status.Value}");
            if (!string.IsNullOrEmpty(cardCode))
                queryParams.Add($"cardCode={Uri.EscapeDataString(cardCode)}");
            if (fromDate.HasValue)
                queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
            if (toDate.HasValue)
                queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");

            var url = $"api/quotation?{string.Join("&", queryParams)}";
            _logger.LogInformation("Fetching quotations from API: {Url}", url);

            var response = await _httpClient.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("API returned error: {StatusCode} - {Content}", response.StatusCode, content);
                return null;
            }

            var result = System.Text.Json.JsonSerializer.Deserialize<QuotationListResponse>(content, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            _logger.LogInformation("Deserialized {Count} quotations, TotalCount: {TotalCount}",
                result?.Quotations?.Count ?? 0, result?.TotalCount ?? 0);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching quotations");
            return null;
        }
    }

    public async Task<QuotationListResponse?> GetQuotationsFromSAPAsync(int page = 1, int pageSize = 20,
        string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null)
    {
        try
        {
            var queryParams = new List<string> { $"page={page}", $"pageSize={pageSize}" };

            if (!string.IsNullOrEmpty(cardCode))
                queryParams.Add($"cardCode={Uri.EscapeDataString(cardCode)}");
            if (fromDate.HasValue)
                queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
            if (toDate.HasValue)
                queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");

            var url = $"api/quotation/sap?{string.Join("&", queryParams)}";
            _logger.LogInformation("Fetching quotations from SAP API: {Url}", url);

            var response = await _httpClient.GetAsync(url);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("SAP API returned error: {StatusCode} - {Content}", response.StatusCode, content);
                return null;
            }

            var result = System.Text.Json.JsonSerializer.Deserialize<QuotationListResponse>(content, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            _logger.LogInformation("Fetched {Count} quotations from SAP", result?.Quotations?.Count ?? 0);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching quotations from SAP");
            return null;
        }
    }

    public async Task<QuotationDto?> GetQuotationByIdAsync(int id)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<QuotationDto>($"api/quotation/{id}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching quotation {Id}", id);
            return null;
        }
    }

    public async Task<QuotationDto?> GetQuotationFromSAPByDocEntryAsync(int docEntry)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<QuotationDto>($"api/quotation/sap/{docEntry}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching SAP quotation {DocEntry}", docEntry);
            return null;
        }
    }

    public async Task<QuotationDto?> GetQuotationByNumberAsync(string quotationNumber)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<QuotationDto>($"api/quotation/number/{Uri.EscapeDataString(quotationNumber)}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching quotation by number {QuotationNumber}", quotationNumber);
            return null;
        }
    }

    public async Task<byte[]?> GetQuotationPdfAsync(int id)
    {
        try
        {
            var response = await _httpClient.GetAsync($"api/quotation/{id}/pdf");
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsByteArrayAsync();
            }

            _logger.LogWarning("Failed to download quotation PDF for {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading quotation PDF for {Id}", id);
            return null;
        }
    }

    public async Task<byte[]?> GetQuotationPdfFromSAPAsync(int docEntry)
    {
        try
        {
            var response = await _httpClient.GetAsync($"api/quotation/sap/{docEntry}/pdf");
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsByteArrayAsync();
            }

            _logger.LogWarning("Failed to download SAP quotation PDF for {DocEntry}: {StatusCode}", docEntry, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading SAP quotation PDF for {DocEntry}", docEntry);
            return null;
        }
    }

    public async Task<QuotationDto?> ApplyStandardVatAsync(int id)
    {
        try
        {
            var response = await _httpClient.PostAsync($"api/quotation/{id}/apply-standard-vat", null);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<QuotationDto>();
            }

            _logger.LogWarning("Failed to apply standard VAT to quotation {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying standard VAT to quotation {Id}", id);
            return null;
        }
    }

    public async Task<QuotationDto?> RepriceQuotationAsync(int id, CreateQuotationRequest request)
    {
        try
        {
            var response = await _httpClient.PutAsJsonAsync($"api/quotation/{id}/reprice", request);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<QuotationDto>();
            }

            _logger.LogWarning("Failed to reprice quotation {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error repricing quotation {Id}", id);
            return null;
        }
    }

    public async Task<QuotationDto?> CreateQuotationAsync(CreateQuotationRequest request)
    {
        var clientRequestId = EnsureClientRequestId(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/quotation")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", clientRequestId);

        var response = await _httpClient.SendAsync(httpRequest);
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<QuotationDto>();
        }

        var errorBody = await response.Content.ReadAsStringAsync();
        _logger.LogWarning("Failed to create quotation: {StatusCode} - {Error}", response.StatusCode, errorBody);
        throw ApiErrorResponse.CreateHttpRequestException(
            response.StatusCode,
            errorBody,
            "We couldn't create this quotation right now. Please try again.");
    }

    private static string EnsureClientRequestId(CreateQuotationRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ClientRequestId))
        {
            request.ClientRequestId = request.ClientRequestId.Trim();
            return request.ClientRequestId;
        }

        request.ClientRequestId = Guid.NewGuid().ToString("N");
        return request.ClientRequestId;
    }

    public async Task<QuotationDto?> UpdateQuotationAsync(int id, CreateQuotationRequest request)
    {
        try
        {
            var response = await _httpClient.PutAsJsonAsync($"api/quotation/{id}", request);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<QuotationDto>();
            }
            _logger.LogWarning("Failed to update quotation {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating quotation {Id}", id);
            return null;
        }
    }

    public async Task<QuotationDto?> UpdateStatusAsync(int id, QuotationStatus status, string? comments = null)
    {
        try
        {
            var request = new UpdateQuotationStatusRequest { Status = status, Comments = comments };
            var response = await _httpClient.PatchAsJsonAsync($"api/quotation/{id}/status", request);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<QuotationDto>();
            }
            _logger.LogWarning("Failed to update quotation status {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating quotation status {Id}", id);
            return null;
        }
    }

    public async Task<QuotationDto?> ApproveAsync(int id)
    {
        try
        {
            var response = await _httpClient.PostAsync($"api/quotation/{id}/approve", null);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<QuotationDto>();
            }
            _logger.LogWarning("Failed to approve quotation {Id}: {StatusCode}", id, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error approving quotation {Id}", id);
            return null;
        }
    }

    public Task<QuotationConversionResult> ConvertToSalesOrderAsync(int id) =>
        ConvertAsync($"api/quotation/{id}/convert-to-sales-order", $"quotation {id}");

    public Task<QuotationConversionResult> ConvertSapQuotationToSalesOrderAsync(int docEntry) =>
        ConvertAsync($"api/quotation/sap/{docEntry}/convert-to-sales-order", $"SAP quotation {docEntry}");

    /// <summary>
    /// Carries the API's reason back to the page. A refused conversion is almost always something
    /// the user can act on (expired, already converted, created in SAP), and "please try again"
    /// on its own only invites the same click.
    /// </summary>
    private async Task<QuotationConversionResult> ConvertAsync(string path, string description)
    {
        const string fallback = "The quotation could not be converted to a sales order.";

        try
        {
            var response = await _httpClient.PostAsync(path, null);
            if (response.IsSuccessStatusCode)
            {
                var order = await response.Content.ReadFromJsonAsync<SalesOrderDto>();
                return order != null
                    ? new QuotationConversionResult(order, null)
                    : new QuotationConversionResult(null, fallback);
            }

            var body = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("Failed to convert {Quotation} to a sales order: {StatusCode}", description, response.StatusCode);
            return new QuotationConversionResult(null, ApiErrorResponse.GetFriendlyMessage(response.StatusCode, body, fallback));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error converting {Quotation} to a sales order", description);
            return new QuotationConversionResult(null, ApiErrorResponse.GetFriendlyMessage(ex, fallback));
        }
    }

    public async Task<bool> DeleteQuotationAsync(int id)
    {
        try
        {
            var response = await _httpClient.DeleteAsync($"api/quotation/{id}");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting quotation {Id}", id);
            return false;
        }
    }
}
