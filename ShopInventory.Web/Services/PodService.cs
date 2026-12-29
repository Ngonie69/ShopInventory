using Blazored.LocalStorage;
using ShopInventory.Web.Models;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;

namespace ShopInventory.Web.Services;

public interface IPodService
{
    Task<PodAttachmentListResponse?> GetAllPodsAsync(int page = 1, int pageSize = 20, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, string? search = null, string? uploadedByUsername = null, string? uploadedFromLocation = null, CancellationToken cancellationToken = default);
    Task<PodAttachmentListResponse?> GetAllPodsForAccountsAsync(int page, int pageSize, List<string> cardCodes, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default);
    Task<DocumentAttachmentListResponse?> GetInvoicePodsAsync(int docEntry);
    Task<BulkPodValidationResponse?> ValidateBulkPodsAsync(IEnumerable<int> docNums, CancellationToken cancellationToken = default);
    Task<BulkPodValidationResponse?> ValidateBulkSalesOrderPodsAsync(IEnumerable<int> salesOrderDocNums, CancellationToken cancellationToken = default);
    Task<(bool Success, string Message, DocumentAttachmentDto? Attachment)> UploadPodAsync(int docEntry, Stream fileStream, string fileName, string contentType, string? description = null, string? uploadedByUsername = null, bool isOneOfSeveral = false);
    Task<byte[]?> DownloadPodAsync(int docEntry, int attachmentId);
    Task<bool> DeletePodAsync(int attachmentId);
    Task<PodUploadStatusReport?> GetPodUploadStatusAsync(
        DateTime fromDate,
        DateTime toDate,
        bool includeCreditNoteActivity = false,
        CancellationToken cancellationToken = default);
    Task<PodDashboardModel?> GetPodDashboardAsync();
}

public class PodService : IPodService
{
    private const int AuthenticationRetryCount = 15;
    private static readonly TimeSpan AuthenticationRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly HttpClient _httpClient;
    private readonly ILogger<PodService> _logger;
    private readonly ILocalStorageService _localStorage;
    private readonly CustomAuthStateProvider _authStateProvider;

    public PodService(
        HttpClient httpClient,
        ILogger<PodService> logger,
        ILocalStorageService localStorage,
        CustomAuthStateProvider authStateProvider)
    {
        _httpClient = httpClient;
        _logger = logger;
        _localStorage = localStorage;
        _authStateProvider = authStateProvider;
    }

    private async Task EnsureAuthenticationAsync(CancellationToken cancellationToken = default)
    {
        // The token can still be unreadable for a moment after the circuit starts, so keep polling
        // for it rather than firing the request unauthenticated.
        for (var attempt = 0; attempt < AuthenticationRetryCount; attempt++)
        {
            var token = await ApiTokenAuthentication.ApplyAsync(_httpClient, _authStateProvider, _localStorage);
            if (!string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            if (attempt == AuthenticationRetryCount - 1)
            {
                _logger.LogWarning("POD auth token was unavailable after {AttemptCount} attempts", AuthenticationRetryCount);
                return;
            }

            await Task.Delay(AuthenticationRetryDelay, cancellationToken);
        }
    }

    /// <summary>
    /// Sends an authenticated request, renewing the access token and retrying once if the API
    /// rejects it. The request factory is invoked per attempt because a request message cannot be
    /// resent.
    /// </summary>
    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        Func<Task<HttpResponseMessage>> sendAsync,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticationAsync(cancellationToken);
        var response = await sendAsync();

        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // Renew the token the API just rejected instead of re-attaching the same one. When the
        // session cannot be renewed the 401 is genuine, so hand it back rather than retrying.
        var renewedToken = await ApiTokenAuthentication.RenewAfterUnauthorizedAsync(_httpClient, _authStateProvider, _logger);
        if (string.IsNullOrWhiteSpace(renewedToken))
        {
            return response;
        }

        response.Dispose();
        return await sendAsync();
    }

    private async Task<T?> GetAuthenticatedJsonAsync<T>(string url, CancellationToken cancellationToken = default)
    {
        using var response = await SendAuthenticatedAsync(() => _httpClient.GetAsync(url, cancellationToken), cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning(
                "POD API GET {Url} failed with status {StatusCode}. Response: {ResponseBody}",
                url,
                (int)response.StatusCode,
                errorBody);
            return default;
        }

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
    }

    public async Task<PodAttachmentListResponse?> GetAllPodsAsync(int page = 1, int pageSize = 20, string? cardCode = null, DateTime? fromDate = null, DateTime? toDate = null, string? search = null, string? uploadedByUsername = null, string? uploadedFromLocation = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureAuthenticationAsync(cancellationToken);
            var url = $"api/invoice/pods?page={page}&pageSize={pageSize}";
            if (!string.IsNullOrEmpty(cardCode))
                url += $"&cardCode={Uri.EscapeDataString(cardCode)}";
            if (fromDate.HasValue)
                url += $"&fromDate={fromDate.Value:yyyy-MM-dd}";
            if (toDate.HasValue)
                url += $"&toDate={toDate.Value:yyyy-MM-dd}";
            if (!string.IsNullOrEmpty(search))
                url += $"&search={Uri.EscapeDataString(search)}";
            if (!string.IsNullOrWhiteSpace(uploadedByUsername))
                url += $"&uploadedByUsername={Uri.EscapeDataString(uploadedByUsername)}";
            if (!string.IsNullOrWhiteSpace(uploadedFromLocation))
                url += $"&uploadedFromLocation={Uri.EscapeDataString(uploadedFromLocation)}";

            return await GetAuthenticatedJsonAsync<PodAttachmentListResponse>(url, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching all PODs");
            return null;
        }
    }

    public async Task<PodAttachmentListResponse?> GetAllPodsForAccountsAsync(int page, int pageSize, List<string> cardCodes, DateTime? fromDate = null, DateTime? toDate = null, CancellationToken cancellationToken = default)
    {
        if (cardCodes.Count == 0) return null;
        var joined = string.Join(",", cardCodes);
        return await GetAllPodsAsync(page, pageSize, joined, fromDate, toDate, cancellationToken: cancellationToken);
    }

    public async Task<DocumentAttachmentListResponse?> GetInvoicePodsAsync(int docEntry)
    {
        try
        {
            await EnsureAuthenticationAsync();
            var response = await _httpClient.GetFromJsonAsync<DocumentAttachmentListResponse>(
                $"api/invoice/{docEntry}/attachments");

            if (response?.Attachments != null)
            {
                response.Attachments = response.Attachments
                    .Where(a => IsPodAttachment(a))
                    .ToList();
                response.TotalCount = response.Attachments.Count;
            }

            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching PODs for invoice {DocEntry}", docEntry);
            return null;
        }
    }

    public async Task<BulkPodValidationResponse?> ValidateBulkPodsAsync(IEnumerable<int> docNums, CancellationToken cancellationToken = default)
        => await ValidateBulkPodsCoreAsync(docNums, null, cancellationToken);

    public async Task<BulkPodValidationResponse?> ValidateBulkSalesOrderPodsAsync(IEnumerable<int> salesOrderDocNums, CancellationToken cancellationToken = default)
        => await ValidateBulkPodsCoreAsync(null, salesOrderDocNums, cancellationToken);

    private async Task<BulkPodValidationResponse?> ValidateBulkPodsCoreAsync(
        IEnumerable<int>? docNums,
        IEnumerable<int>? salesOrderDocNums,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = new BulkPodValidationRequest
            {
                DocNums = (docNums ?? Enumerable.Empty<int>()).Where(docNum => docNum > 0).Distinct().ToList(),
                SalesOrderDocNums = (salesOrderDocNums ?? Enumerable.Empty<int>()).Where(docNum => docNum > 0).Distinct().ToList()
            };

            if (request.DocNums.Count == 0 && request.SalesOrderDocNums.Count == 0)
                return new BulkPodValidationResponse();

            using var response = await SendAuthenticatedAsync(
                () => _httpClient.PostAsJsonAsync("api/invoice/pods/validate-bulk", request, cancellationToken),
                cancellationToken);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<BulkPodValidationResponse>(cancellationToken);

            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning("Bulk POD validation failed: {StatusCode} {Error}", (int)response.StatusCode, error);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating bulk POD status");
            return null;
        }
    }

    /// <remarks>
    /// <c>isOneOfSeveral</c>: more than one file was chosen for this invoice. The API takes a second POD from
    /// one person within 15 seconds for the first sent twice, and answers with the first, unless it is told
    /// that this is another page.
    /// </remarks>
    public async Task<(bool Success, string Message, DocumentAttachmentDto? Attachment)> UploadPodAsync(
        int docEntry, Stream fileStream, string fileName, string contentType, string? description = null, string? uploadedByUsername = null, bool isOneOfSeveral = false)
    {
        try
        {
            // Buffer the browser's file into memory. Its stream is non-seekable and causes
            // MultipartFormDataContent to fail computing content-length; buffering also lets the
            // body be rebuilt if the send is retried.
            using var memoryStream = new MemoryStream();
            await fileStream.CopyToAsync(memoryStream);
            var fileBytes = memoryStream.ToArray();

            // Reused across a retry: a 401 is raised by the authorization middleware, which runs
            // before the API records the key, so the retry is processed as new work.
            var idempotencyKey = Guid.NewGuid().ToString("N");

            using var response = await SendAuthenticatedAsync(async () =>
            {
                using var content = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(fileBytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                content.Add(fileContent, "file", fileName);

                if (!string.IsNullOrWhiteSpace(description))
                {
                    content.Add(new StringContent(description), "description");
                }

                if (!string.IsNullOrWhiteSpace(uploadedByUsername))
                {
                    content.Add(new StringContent(uploadedByUsername), "uploadedByUsername");
                }

                if (isOneOfSeveral)
                {
                    content.Add(new StringContent("true"), "isAdditionalPage");
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, $"api/invoice/{docEntry}/pod")
                {
                    Content = content
                };
                request.Headers.Add("Idempotency-Key", idempotencyKey);
                return await _httpClient.SendAsync(request);
            });

            if (response.IsSuccessStatusCode)
            {
                var attachment = await response.Content.ReadFromJsonAsync<DocumentAttachmentDto>();
                return (true, "POD uploaded successfully", attachment);
            }

            var error = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("POD upload failed for invoice {DocEntry}: {StatusCode} {Error}", docEntry, (int)response.StatusCode, error);
            return (false, ApiErrorResponse.TryGetUserMessage(error) ?? $"Upload failed ({(int)response.StatusCode}). Please try again.", null);
        }
        catch (BrowserUploadException ex)
        {
            _logger.LogWarning("POD for invoice {DocEntry} did not reach the server: {Reason}", docEntry, ex.Message);
            return (false, ex.Message, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error uploading POD for invoice {DocEntry}", docEntry);
            return (false, "An error occurred while uploading the POD.", null);
        }
    }

    public async Task<byte[]?> DownloadPodAsync(int docEntry, int attachmentId)
    {
        try
        {
            using var response = await SendAuthenticatedAsync(
                () => _httpClient.GetAsync($"api/invoice/{docEntry}/attachments/{attachmentId}/download"));

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsByteArrayAsync();
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading POD {AttachmentId} for invoice {DocEntry}", attachmentId, docEntry);
            return null;
        }
    }

    public async Task<bool> DeletePodAsync(int attachmentId)
    {
        try
        {
            using var response = await SendAuthenticatedAsync(
                () => _httpClient.DeleteAsync($"api/document/attachments/{attachmentId}"));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting POD {AttachmentId}", attachmentId);
            return false;
        }
    }

    public async Task<PodUploadStatusReport?> GetPodUploadStatusAsync(
        DateTime fromDate,
        DateTime toDate,
        bool includeCreditNoteActivity = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureAuthenticationAsync(cancellationToken);
            var from = fromDate.ToString("yyyy-MM-dd");
            var to = toDate.ToString("yyyy-MM-dd");
            var includeCreditNoteActivityText = includeCreditNoteActivity ? "true" : "false";
            return await GetAuthenticatedJsonAsync<PodUploadStatusReport>(
                $"api/invoice/pod-upload-status?fromDate={from}&toDate={to}&includeCreditNoteActivity={includeCreditNoteActivityText}",
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching POD upload status report");
            return null;
        }
    }

    public async Task<PodDashboardModel?> GetPodDashboardAsync()
    {
        try
        {
            await EnsureAuthenticationAsync();
            return await GetAuthenticatedJsonAsync<PodDashboardModel>("api/invoice/pod-dashboard");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching POD dashboard");
            return null;
        }
    }

    private static bool IsPodAttachment(DocumentAttachmentDto attachment)
    {
        var label = $"{attachment.FileName} {attachment.Description}";
        return label.Contains("pod", StringComparison.OrdinalIgnoreCase)
            || label.Contains("proof of delivery", StringComparison.OrdinalIgnoreCase);
    }
}
