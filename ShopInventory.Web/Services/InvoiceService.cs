using ShopInventory.Web.Models;
using ShopInventory.Web.Common.Http;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace ShopInventory.Web.Services;

public interface IInvoiceService
{
    Task<InvoiceListResponse?> GetInvoicesAsync(int page = 1, int pageSize = 20, int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, InvoicePageOptions? pageOptions = null);
    /// <param name="docEntry">The SAP document entry of the invoice.</param>
    /// <param name="inDocumentCurrency">
    /// Whether a ZiG invoice's amounts come back in ZiG, with <see cref="InvoiceDto.AmountsCurrency"/> set, and
    /// not in the US dollars SAP keeps them in.
    /// </param>
    Task<InvoiceDto?> GetInvoiceByDocEntryAsync(int docEntry, bool inDocumentCurrency = false);
    /// <param name="docNum">The SAP document number of the invoice.</param>
    /// <param name="inDocumentCurrency">As for <see cref="GetInvoiceByDocEntryAsync"/>.</param>
    Task<InvoiceDto?> GetInvoiceByDocNumAsync(int docNum, bool inDocumentCurrency = false);
    Task<FiscalizationResult> FiscalizeInvoiceAsync(int docEntry);
    Task<InvoiceDateResponse?> GetInvoicesByCustomerAsync(string cardCode, DateTime? fromDate = null, DateTime? toDate = null, int? page = null, int? pageSize = null, bool includeLines = false);

    /// <summary>
    /// Invoices still carrying a balance across a set of accounts, filtered by SAP. A ZiG invoice's amounts are
    /// in ZiG when <see cref="InvoiceDto.AmountsCurrency"/> says so.
    /// </summary>
    Task<InvoiceDateResponse?> GetOpenInvoicesByCustomersAsync(IEnumerable<string> cardCodes);
    Task<InvoiceDateResponse?> GetInvoicesByDateAsync(DateTime date);
    Task<InvoiceDateResponse?> GetInvoicesByDateRangeAsync(DateTime fromDate, DateTime toDate, int? page = null, int? pageSize = null);
    Task<(bool Success, string Message, InvoiceDto? Invoice, FiscalizationResult? Fiscalization)> CreateInvoiceAsync(CreateInvoiceRequest request);
    Task<byte[]?> GetInvoicePdfAsync(int docEntry, string? fiscalQrCode = null);

    /// <summary>
    /// Cancels a posted invoice, reversing it in full with a credit note that states the reason.
    /// </summary>
    /// <param name="docEntry">The SAP document entry of the invoice.</param>
    /// <param name="reason">One of the values <see cref="ICreditNoteService.GetReasonsAsync"/> returns.</param>
    /// <param name="comments">Free text added to the SAP header beside the reason.</param>
    /// <param name="clientRequestId">
    /// Idempotency key. Minted by the caller when the dialog opens and reused across retries, so a
    /// second attempt replays the first credit note rather than posting another one to SAP.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait, not the cancellation itself.</param>
    Task<CancelInvoiceOutcome> CancelInvoiceAsync(
        int docEntry,
        string reason,
        string? comments,
        string? clientRequestId = null,
        CancellationToken cancellationToken = default);
}

public class InvoiceService : IInvoiceService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<InvoiceService> _logger;

    public InvoiceService(HttpClient httpClient, ILogger<InvoiceService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<InvoiceListResponse?> GetInvoicesAsync(int page = 1, int pageSize = 20, int? docNum = null, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, bool? vanSalesOnly = null, InvoicePageOptions? pageOptions = null)
    {
        try
        {
            var queryParams = new List<string> { $"page={page}", $"pageSize={pageSize}" };
            if (docNum.HasValue)
                queryParams.Add($"docNum={docNum.Value}");
            if (!string.IsNullOrEmpty(cardCode))
                queryParams.Add($"cardCode={Uri.EscapeDataString(cardCode)}");
            if (fromDate.HasValue)
                queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
            if (toDate.HasValue)
                queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
            if (vanSalesOnly.HasValue)
                queryParams.Add($"vanSalesOnly={vanSalesOnly.Value.ToString().ToLowerInvariant()}");
            if (pageOptions is not null)
            {
                if (!string.IsNullOrWhiteSpace(pageOptions.Search))
                    queryParams.Add($"search={Uri.EscapeDataString(pageOptions.Search.Trim())}");
                if (!string.IsNullOrWhiteSpace(pageOptions.FiscalStatus))
                    queryParams.Add($"fiscalStatus={Uri.EscapeDataString(pageOptions.FiscalStatus)}");
                if (pageOptions.IncludeSummary)
                    queryParams.Add("includeSummary=true");
                if (pageOptions.Refresh)
                    queryParams.Add("refresh=true");
                if (pageOptions.FiscalisableOnly)
                    queryParams.Add("fiscalisableOnly=true");
            }

            var url = $"api/invoice/paged?{string.Join("&", queryParams)}";
            return await _httpClient.GetFromJsonAsync<InvoiceListResponse>(url);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching invoices for customer {CardCode}", cardCode);
            return null;
        }
    }

    public async Task<CancelInvoiceOutcome> CancelInvoiceAsync(
        int docEntry,
        string reason,
        string? comments,
        string? clientRequestId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var key = string.IsNullOrWhiteSpace(clientRequestId)
                ? Guid.NewGuid().ToString("N")
                : clientRequestId.Trim();

            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/invoice/{docEntry}/cancel")
            {
                Content = JsonContent.Create(new { Reason = reason, Comments = comments, ClientRequestId = key })
            };

            // Sent as a header as well as in the body: the API accepts either, and a proxy or a
            // retry that loses the body still carries the key that stops a second credit note.
            request.Headers.Add("Idempotency-Key", key);

            var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<CancelInvoiceResult>(cancellationToken);
                return new CancelInvoiceOutcome { Success = true, Result = result };
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "Failed to cancel invoice {DocEntry}: {StatusCode} - {Error}", docEntry, response.StatusCode, body);

            return new CancelInvoiceOutcome
            {
                Success = false,
                // The reason is in the ProblemDetails body, not the status code: an unknown
                // cancellation reason and an already-cancelled invoice both arrive as a 4xx, and
                // only the body says which — and, for the first, what SAP would have accepted.
                ErrorMessage = ProblemDetailReader.ReadMessage(body)
                    ?? $"The invoice could not be cancelled ({(int)response.StatusCode})."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling invoice {DocEntry}", docEntry);
            return new CancelInvoiceOutcome { Success = false, ErrorMessage = ex.Message };
        }
    }

    public async Task<InvoiceDto?> GetInvoiceByDocEntryAsync(int docEntry, bool inDocumentCurrency = false)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<InvoiceDto>(
                $"api/invoice/{docEntry}{(inDocumentCurrency ? "?inDocumentCurrency=true" : "")}");
        }
        catch
        {
            return null;
        }
    }

    public async Task<InvoiceDto?> GetInvoiceByDocNumAsync(int docNum, bool inDocumentCurrency = false)
    {
        using var response = await _httpClient.GetAsync(
            $"api/invoice/by-docnum/{docNum}{(inDocumentCurrency ? "?inDocumentCurrency=true" : "")}");

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogWarning(
                "Invoice lookup failed for DocNum {DocNum}. Status: {StatusCode}, Response: {ErrorContent}",
                docNum,
                (int)response.StatusCode,
                ApiErrorResponse.SanitizeForLog(errorContent));

            throw ApiErrorResponse.CreateHttpRequestException(
                response.StatusCode,
                errorContent,
                $"Could not look up invoice #{docNum}.");
        }

        return await response.Content.ReadFromJsonAsync<InvoiceDto>();
    }

    /// <summary>
    /// Asks the API to fiscalise one posted invoice: one press of Fiscalise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The request carries an <c>Idempotency-Key</c>, as every other write to <c>/api/invoice</c> from here
    /// does. Without one the API logged "No Idempotency-Key provided for business-critical path" on every
    /// press (2026-11-30 07:31, invoice 824078), and the same request arriving twice — a proxy or a
    /// connection retrying it — would be submitted twice.
    /// </para>
    /// <para>
    /// The key is fresh for each press, never one per invoice. This route answers 200 even when the
    /// fiscalisation failed (<c>Success: false</c>), and the API's idempotency middleware remembers any 2xx
    /// for an hour and answers a repeat of its key with "duplicate request". A per-invoice key would
    /// therefore refuse the next press after a failure for the rest of that hour, which is exactly when
    /// someone presses again. Two presses at once are already prevented by the callers, which disable the
    /// button while one is in flight.
    /// </para>
    /// </remarks>
    public async Task<FiscalizationResult> FiscalizeInvoiceAsync(int docEntry)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/invoice/{docEntry}/fiscalize");
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<FiscalizationResult>()
                    ?? new FiscalizationResult
                    {
                        Success = false,
                        Message = "The server returned an empty fiscalization response."
                    };
            }

            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError(
                "Invoice fiscalization failed for DocEntry {DocEntry}. Status: {StatusCode}, Response: {ErrorContent}",
                docEntry,
                response.StatusCode,
                ApiErrorResponse.SanitizeForLog(errorContent));

            throw ApiErrorResponse.CreateHttpRequestException(
                response.StatusCode,
                errorContent,
                "Failed to fiscalise invoice.");
        }
        catch (HttpRequestException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error fiscalizing invoice {DocEntry}", docEntry);
            throw;
        }
    }

    /// <summary>
    /// Invoices for one customer. <paramref name="includeLines"/> asks the API to expand the
    /// document lines; without it the response carries headers only, which is all a list needs.
    /// </summary>
    public async Task<InvoiceDateResponse?> GetInvoicesByCustomerAsync(string cardCode, DateTime? fromDate = null, DateTime? toDate = null, int? page = null, int? pageSize = null, bool includeLines = false)
    {
        try
        {
            var url = $"api/invoice/customer/{Uri.EscapeDataString(cardCode)}";
            var queryParams = new List<string>();
            if (fromDate.HasValue)
                queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
            if (toDate.HasValue)
                queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
            if (page.HasValue)
                queryParams.Add($"page={page.Value}");
            if (pageSize.HasValue)
                queryParams.Add($"pageSize={pageSize.Value}");
            if (includeLines)
                queryParams.Add("includeLines=true");
            if (queryParams.Count > 0)
                url += "?" + string.Join("&", queryParams);
            return await _httpClient.GetFromJsonAsync<InvoiceDateResponse>(url);
        }
        catch
        {
            return null;
        }
    }

    public async Task<InvoiceDateResponse?> GetOpenInvoicesByCustomersAsync(IEnumerable<string> cardCodes)
    {
        var codes = cardCodes
            .Where(cardCode => !string.IsNullOrWhiteSpace(cardCode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return null;
        }

        try
        {
            var query = string.Join("&", codes.Select(code => $"cardCodes={Uri.EscapeDataString(code)}"));
            return await _httpClient.GetFromJsonAsync<InvoiceDateResponse>($"api/invoice/open?{query}&inDocumentCurrency=true");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching open invoices for {CardCodes}", string.Join(",", codes));
            return null;
        }
    }

    public async Task<InvoiceDateResponse?> GetInvoicesByDateAsync(DateTime date)
    {
        try
        {
            // Use date-range endpoint with same date for from and to
            var dateStr = date.ToString("yyyy-MM-dd");
            return await _httpClient.GetFromJsonAsync<InvoiceDateResponse>($"api/invoice/date-range?fromDate={dateStr}&toDate={dateStr}");
        }
        catch
        {
            return null;
        }
    }

    public async Task<InvoiceDateResponse?> GetInvoicesByDateRangeAsync(DateTime fromDate, DateTime toDate, int? page = null, int? pageSize = null)
    {
        try
        {
            var from = fromDate.ToString("yyyy-MM-dd");
            var to = toDate.ToString("yyyy-MM-dd");
            var queryParams = new List<string>
            {
                $"fromDate={from}",
                $"toDate={to}"
            };
            if (page.HasValue)
                queryParams.Add($"page={page.Value}");
            if (pageSize.HasValue)
                queryParams.Add($"pageSize={pageSize.Value}");

            return await _httpClient.GetFromJsonAsync<InvoiceDateResponse>($"api/invoice/date-range?{string.Join("&", queryParams)}");
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Success, string Message, InvoiceDto? Invoice, FiscalizationResult? Fiscalization)> CreateInvoiceAsync(CreateInvoiceRequest request)
    {
        try
        {
            _logger.LogInformation("Sending invoice creation request for customer {CardCode} with {LineCount} lines",
                request.CardCode, request.Lines.Count);

            _logger.LogDebug(
                "Invoice request summary: Customer={CardCode}, Lines={LineCount}, Currency={Currency}, AutoAllocateBatches=true, AllocationStrategy=FEFO",
                request.CardCode,
                request.Lines.Count,
                request.DocCurrency);

            // Use auto-allocation with FEFO (First Expiry First Out) strategy
            // This ensures batches are automatically selected based on expiry dates
            var clientRequestId = EnsureClientRequestId(request);

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/invoice?autoAllocateBatches=true&allocationStrategy=FEFO")
            {
                Content = JsonContent.Create(request)
            };
            httpRequest.Headers.Add("Idempotency-Key", clientRequestId);

            var response = await _httpClient.SendAsync(httpRequest);

            _logger.LogInformation("Invoice API response: {StatusCode}", response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<InvoiceCreatedResponse>();
                _logger.LogInformation("Invoice created successfully: DocNum={DocNum}, DocEntry={DocEntry}",
                    result?.Invoice?.DocNum, result?.Invoice?.DocEntry);
                return (true, result?.Message ?? "Invoice created successfully", result?.Invoice, result?.Fiscalization);
            }

            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Invoice creation failed. Status: {StatusCode}, Response:\n{ErrorContent}",
                response.StatusCode, ApiErrorResponse.SanitizeForLog(errorContent));

            try
            {
                // Try to parse as batch validation error first (rich error structure)
                var friendlyBatchError = TryParseBatchValidationError(errorContent);
                if (friendlyBatchError != null)
                {
                    return (false, friendlyBatchError, null, null);
                }

                var errorMessage = ApiErrorResponse.GetFriendlyMessage(
                    response.StatusCode,
                    errorContent,
                    "Failed to create invoice");

                return (false, errorMessage, null, null);
            }
            catch (Exception parseEx)
            {
                _logger.LogWarning(parseEx, "Failed to parse error response");
                return (false, ApiErrorResponse.GetFriendlyMessage(
                    response.StatusCode,
                    errorContent,
                    "We couldn't create this invoice right now. Please try again."), null, null);
            }
        }
        catch (HttpRequestException httpEx)
        {
            _logger.LogError(httpEx, "HTTP error creating invoice. Status: {StatusCode}", httpEx.StatusCode);
            return (false, ApiErrorResponse.GetFriendlyMessage(
                httpEx,
                "We couldn't create this invoice right now. Please try again."), null, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error creating invoice");
            return (false, ApiErrorResponse.GetFriendlyMessage(
                ex,
                "We couldn't create this invoice right now. Please try again."), null, null);
        }
    }

    private static string EnsureClientRequestId(CreateInvoiceRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ClientRequestId))
        {
            request.ClientRequestId = request.ClientRequestId.Trim();
            return request.ClientRequestId;
        }

        request.ClientRequestId = Guid.NewGuid().ToString("N");
        return request.ClientRequestId;
    }

    /// <summary>
    /// Attempts to parse a batch validation error response into a user-friendly message, one line per item.
    /// Plain text: the page shows it as text, with its line breaks kept.
    /// Returns null if the response is not a batch validation error.
    /// </summary>
    internal string? TryParseBatchValidationError(string errorContent)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(errorContent);
            var root = doc.RootElement;

            // Check if this is a batch validation error
            if (!root.TryGetProperty("isValid", out var isValidProp) || isValidProp.GetBoolean())
                return null;

            if (!root.TryGetProperty("errors", out var errorsArray) || errorsArray.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;

            var sb = new System.Text.StringBuilder();
            sb.Append("Some items don't have enough stock to complete this invoice:");

            foreach (var err in errorsArray.EnumerateArray())
            {
                var itemCode = err.TryGetProperty("itemCode", out var ic) ? ic.GetString() : "Unknown";
                var warehouse = err.TryGetProperty("warehouseCode", out var wc) ? wc.GetString() : "";
                var requested = err.TryGetProperty("requestedQuantity", out var rq) ? rq.GetDecimal() : 0;
                var available = err.TryGetProperty("availableQuantity", out var aq) ? aq.GetDecimal() : 0;
                var suggestion = err.TryGetProperty("suggestedAction", out var sa) ? sa.GetString() : null;

                sb.Append($"\n\u2022 {itemCode}");

                if (!string.IsNullOrEmpty(warehouse))
                    sb.Append($" (warehouse: {warehouse})");

                sb.Append($": you requested {requested:G29}");
                sb.Append(available > 0 ? $", but only {available:G29} is available." : ", but none is available.");

                // Show suggested action in friendly terms
                if (!string.IsNullOrEmpty(suggestion))
                {
                    // Clean up the API-style suggestion to be more user-friendly
                    var friendlySuggestion = suggestion
                        .Replace("Reduce quantity to ", "Try reducing the quantity to ")
                        .Replace(" or transfer more stock", ", or ask for a stock transfer.");
                    sb.Append($" {friendlySuggestion}");
                }
            }

            sb.Append("\nPlease adjust the quantities and try again.");

            return sb.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error content is not a batch validation response");
            return null;
        }
    }

    public async Task<byte[]?> GetInvoicePdfAsync(int docEntry, string? fiscalQrCode = null)
    {
        try
        {
            var url = $"api/invoice/{docEntry}/pdf";
            if (!string.IsNullOrWhiteSpace(fiscalQrCode))
            {
                url = $"{url}?fiscalQrCode={Uri.EscapeDataString(fiscalQrCode)}";
            }

            var response = await _httpClient.GetAsync(url);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsByteArrayAsync();
            }

            _logger.LogWarning("Failed to download invoice PDF for DocEntry {DocEntry}: {StatusCode}",
                docEntry, response.StatusCode);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading invoice PDF for DocEntry {DocEntry}", docEntry);
            return null;
        }
    }
}
