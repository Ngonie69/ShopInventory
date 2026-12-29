using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Blazored.LocalStorage;
using Microsoft.Extensions.Logging;
using ShopInventory.Web.Models;

namespace ShopInventory.Web.Services;

/// <summary>
/// Service for accessing desktop integration data (invoices, transfers, reservations, queues)
/// </summary>
public interface IDesktopIntegrationService
{
    Task<DesktopCreditNoteResult> ContinueCreditNoteAsync(string reference, Guid id) => throw new NotSupportedException();
    Task<DesktopCreditForm> PrepareCreditNoteAsync(string reference) => throw new NotSupportedException();
    Task<List<DesktopCreditNoteResult>> GetCreditNotesAsync(string reference) => throw new NotSupportedException();
    Task<DesktopCreditNoteResult> CreateCreditNoteAsync(string reference, CreateDesktopCreditRequest request) => throw new NotSupportedException();
    Task<DesktopCreditNoteResult> ReconcileCreditNoteAsync(string reference, Guid id) => throw new NotSupportedException();
    Task<DesktopCreditNoteListResponse> ListCreditNotesAsync(DesktopCreditNoteListQuery query) => throw new NotSupportedException();
    Task<DesktopCreditNoteListRow> RetryCreditNoteSapAsync(Guid id) => throw new NotSupportedException();
    Task<DesktopCreditNoteListRow> MarkCreditNoteRaisedAsync(Guid id, int sapDocNum) => throw new NotSupportedException();
    Task<DesktopCreditNoteResult> ApproveCreditRequestAsync(Guid id, string? note) => throw new NotSupportedException();
    Task<DesktopCreditNoteResult> DeclineCreditRequestAsync(Guid id, string note) => throw new NotSupportedException();
    // Invoice Queue
    Task<(List<InvoiceQueueStatusDto>? Result, string? Error)> GetPendingQueueAsync(string? sourceSystem = null, int limit = 100);
    Task<(List<InvoiceQueueStatusDto>? Result, string? Error)> GetInvoicesRequiringReviewAsync(int limit = 50);
    Task<(InvoiceQueueStatsDto? Result, string? Error)> GetQueueStatsAsync();
    Task<bool> CancelQueuedInvoiceAsync(string externalReference);
    Task<bool> RetryQueuedInvoiceAsync(string externalReference);

    /// <summary>
    /// The same retry, answered with the API's own sentence when it refuses (null when the entry is back in
    /// line), for a caller that shows the operator why.
    /// </summary>
    Task<string?> RetryQueuedInvoiceWithReasonAsync(string externalReference, CancellationToken cancellationToken = default);

    // Inventory Transfer Queue
    Task<(List<InventoryTransferQueueStatusDto>? Result, string? Error)> GetPendingTransferQueueAsync(string? sourceSystem = null, int limit = 100);
    Task<(List<InventoryTransferQueueStatusDto>? Result, string? Error)> GetTransfersRequiringReviewAsync(int limit = 50);
    Task<(InventoryTransferQueueStatsDto? Result, string? Error)> GetTransferQueueStatsAsync();
    Task<bool> CancelQueuedTransferAsync(string externalReference);
    Task<bool> RetryQueuedTransferAsync(string externalReference);

    // Reservations
    Task<(List<StockReservationDto>? Result, string? Error)> GetReservationsAsync(string? sourceSystem = null, string? status = null, int page = 1, int pageSize = 50);
    Task<bool> CancelReservationAsync(string reservationId, string? reason = null);

    // Desktop Sales (offline invoicing)
    Task<DesktopSalesListResponse?> GetDesktopSalesAsync(string? warehouseCode = null, string? cardCode = null, string? consolidationStatus = null, DateTime? fromDate = null, DateTime? toDate = null, int page = 1, int pageSize = 50, string? sourceSystem = null, string? search = null);

    /// <summary>
    /// The same read, asked with the whole filter surface rather than the nine parameters above it.
    /// </summary>
    /// <remarks>
    /// The console's filter panel sets a dozen things at once — several warehouses, several statuses, an
    /// amount window, a sort — and a parameter list that long is a row of nulls at every call site that
    /// does not use it. The short form above delegates here, so there is one place the query string is
    /// built and the two forms cannot come to disagree.
    /// </remarks>
    Task<DesktopSalesListResponse?> GetDesktopSalesAsync(DesktopSalesQuery query);

    /// <summary>
    /// The same read, with the reason it failed when it did — see <see cref="ApiReadFailure"/>.
    /// </summary>
    /// <remarks>
    /// For the console, which shows the reason. The null-returning form above stays for callers that only
    /// want a count and have nowhere to put a sentence.
    /// </remarks>
    Task<(DesktopSalesListResponse? Result, string? Error)> ReadDesktopSalesAsync(
        DesktopSalesQuery query, CancellationToken cancellationToken = default);
    Task<(EndOfDayReportDto? Result, string? Error)> GetEndOfDayReportAsync(DateTime? reportDate = null);

    // Local Stock Snapshots
    Task<(LocalStockResultDto? Result, string? Error)> GetLocalStockAsync(string warehouseCode, DateTime? snapshotDate = null);
    Task<(List<string>? Result, string? Error)> GetMonitoredWarehousesAsync();

    // Replaces the whole list and returns it as saved. The API refuses an empty list.
    Task<(List<string>? Result, string? Error)> SaveMonitoredWarehousesAsync(
        IReadOnlyCollection<string> warehouses, CancellationToken cancellationToken = default);
    // Null fetches every monitored warehouse; a list fetches only those, as after one is added.
    Task<bool> TriggerStockFetchAsync(IReadOnlyCollection<string>? warehouses = null);

    // Returns the API's refusal verbatim — "a van cannot be refreshed", "fetch today's stock first",
    // "SAP could not be read" each tell the operator something different to do.
    Task<(WarehouseStockRefreshResultDto? Result, string? Error)> RefreshWarehouseStockAsync(
        string warehouseCode, CancellationToken cancellationToken = default);

    // Consolidates the day the page is showing, not whatever day the API's clock says it is, and
    // returns the API's refusal verbatim: "nothing to consolidate" is the common answer, and it has
    // to reach the operator as that rather than as "could not be started".
    Task<(DesktopConsolidationResultDto? Result, string? Error)> TriggerConsolidationAsync(
        DateTime consolidationDate, CancellationToken cancellationToken = default);

    // Posting held sales to SAP by hand. Both return the API's own refusal rather than a bool: every
    // one of them is a sentence the operator has to read — "not fiscalised yet", "already in SAP",
    // "somebody else is posting this" — and a false would collapse them all into "it didn't work".
    // withoutReceipt is the Admin's fiscal outage override; the API judges the account's role.
    Task<(DesktopSalePostResultDto? Result, string? Error)> PostSaleToSapAsync(
        string externalReference, bool withoutReceipt = false, CancellationToken cancellationToken = default);

    Task<(DesktopSalesBulkPostResultDto? Result, string? Error)> PostSalesToSapAsync(
        IReadOnlyList<string> externalReferences, bool withoutReceipt = false, CancellationToken cancellationToken = default);

    // Asking the fiscal device to sign a sale whose fiscalisation failed. Returns the API's own words for
    // the same reason the posts do: "the device could not be asked" and "the device refused ITEMNAME2"
    // call for different things.
    Task<(DesktopSaleFiscalisationRetryResultDto? Result, string? Error)> RetrySaleFiscalisationAsync(
        string externalReference, CancellationToken cancellationToken = default);

    // The same retry for a chosen set, one sale at a time through the endpoint above, with a row per sale.
    // progress is told how many have been answered so far; cancelling stops it between sales.
    Task<DesktopSalesBulkFiscalisationResultDto> RetrySalesFiscalisationAsync(
        IReadOnlyList<DesktopSaleFiscalisationTarget> sales,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);
}

public class DesktopIntegrationService : IDesktopIntegrationService
{
    private static string CreditNoteUrl(string reference) =>
        $"api/DesktopIntegration/sales/{Uri.EscapeDataString(reference)}/credit-notes";

    public Task<DesktopCreditForm> PrepareCreditNoteAsync(string reference) =>
        CreditRequestAsync<DesktopCreditForm>(HttpMethod.Get, CreditNoteUrl(reference) + "/prepare");
    public Task<List<DesktopCreditNoteResult>> GetCreditNotesAsync(string reference) =>
        CreditRequestAsync<List<DesktopCreditNoteResult>>(HttpMethod.Get, CreditNoteUrl(reference));
    public Task<DesktopCreditNoteResult> CreateCreditNoteAsync(string reference, CreateDesktopCreditRequest request) =>
        CreditRequestAsync<DesktopCreditNoteResult>(HttpMethod.Post, CreditNoteUrl(reference), request);
    public Task<DesktopCreditNoteResult> ReconcileCreditNoteAsync(string reference, Guid id) =>
        CreditRequestAsync<DesktopCreditNoteResult>(HttpMethod.Post, CreditNoteUrl(reference) + $"/{id}/reconcile");
    public Task<DesktopCreditNoteResult> ContinueCreditNoteAsync(string reference, Guid id) =>
        CreditRequestAsync<DesktopCreditNoteResult>(HttpMethod.Post, CreditNoteUrl(reference) + $"/{id}/continue");

    /// <summary>Every desktop credit, across all sales. Throws with the API's own words on refusal.</summary>
    public Task<DesktopCreditNoteListResponse> ListCreditNotesAsync(DesktopCreditNoteListQuery query)
    {
        var parts = new List<string> { $"page={query.Page}", $"pageSize={query.PageSize}" };
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
        }
        Add("fromDate", query.FromDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("toDate", query.ToDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add("warehouseCode", query.WarehouseCode);
        Add("sourceSystem", query.SourceSystem);
        Add("status", query.Status);
        Add("sapStatus", query.SapStatus);
        Add("search", query.Search);
        return CreditRequestAsync<DesktopCreditNoteListResponse>(
            HttpMethod.Get, "api/DesktopIntegration/credit-notes?" + string.Join("&", parts));
    }

    /// <summary>Sends a refused SAP credit memo again, now. Answers with where it stands afterwards.</summary>
    public Task<DesktopCreditNoteListRow> RetryCreditNoteSapAsync(Guid id) =>
        CreditRequestAsync<DesktopCreditNoteListRow>(HttpMethod.Post, $"api/DesktopIntegration/credit-notes/{id}/retry-sap");

    /// <summary>
    /// Records the SAP memo a person raised by hand for a credit that could not post itself. The API
    /// checks the memo in SAP first. Answers with the credit as it stands afterwards.
    /// </summary>
    public Task<DesktopCreditNoteListRow> MarkCreditNoteRaisedAsync(Guid id, int sapDocNum) =>
        CreditRequestAsync<DesktopCreditNoteListRow>(HttpMethod.Post,
            $"api/DesktopIntegration/credit-notes/{id}/mark-raised", new { sapDocNum });

    /// <summary>
    /// Approves a shop till's request for a credit, which issues it at once. Answers with the credit as it
    /// stands afterwards — usually with ZIMRA. Throws with the API's own words when it is refused,
    /// including when somebody else decided it first.
    /// </summary>
    public Task<DesktopCreditNoteResult> ApproveCreditRequestAsync(Guid id, string? note) =>
        CreditRequestAsync<DesktopCreditNoteResult>(HttpMethod.Post,
            $"api/DesktopIntegration/credit-notes/{id}/approve", new { note });

    /// <summary>Declines a shop till's request. The note is required: the till shows it to the operator.</summary>
    public Task<DesktopCreditNoteResult> DeclineCreditRequestAsync(Guid id, string note) =>
        CreditRequestAsync<DesktopCreditNoteResult>(HttpMethod.Post,
            $"api/DesktopIntegration/credit-notes/{id}/decline", new { note });

    private async Task<T> CreditRequestAsync<T>(HttpMethod method, string url, object? body = null)
    {
        // Built per attempt: a request message cannot be sent twice, and a rejected token is retried.
        using var response = await SendAuthenticatedAsync(async () =>
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = JsonContent.Create(body);
            return await _httpClient.SendAsync(request);
        });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadProblemDetailAsync(response, CancellationToken.None));
        return await response.Content.ReadFromJsonAsync<T>()
            ?? throw new InvalidOperationException("No credit-note result was returned. Reload the saved notes.");
    }
    private readonly HttpClient _httpClient;
    private readonly ILocalStorageService _localStorage;
    private readonly CustomAuthStateProvider _authStateProvider;
    private readonly ILogger<DesktopIntegrationService> _logger;

    public DesktopIntegrationService(HttpClient httpClient, ILogger<DesktopIntegrationService> logger, ILocalStorageService localStorage, CustomAuthStateProvider authStateProvider)
    {
        _httpClient = httpClient;
        _localStorage = localStorage;
        _authStateProvider = authStateProvider;
        _logger = logger;
    }

    public async Task<(List<InvoiceQueueStatusDto>? Result, string? Error)> GetPendingQueueAsync(string? sourceSystem = null, int limit = 100)
    {
        var url = $"api/DesktopIntegration/queue?limit={limit}";
        if (!string.IsNullOrEmpty(sourceSystem))
        {
            url += $"&sourceSystem={Uri.EscapeDataString(sourceSystem)}";
        }
        return await ReadAsync<List<InvoiceQueueStatusDto>>(url);
    }

    public async Task<(List<InvoiceQueueStatusDto>? Result, string? Error)> GetInvoicesRequiringReviewAsync(int limit = 50)
    {
        return await ReadAsync<List<InvoiceQueueStatusDto>>($"api/DesktopIntegration/queue/review?limit={limit}");
    }

    public async Task<(InvoiceQueueStatsDto? Result, string? Error)> GetQueueStatsAsync()
    {
        return await ReadAsync<InvoiceQueueStatsDto>("api/DesktopIntegration/queue/stats");
    }

    public async Task<(List<StockReservationDto>? Result, string? Error)> GetReservationsAsync(string? sourceSystem = null, string? status = null, int page = 1, int pageSize = 50)
    {
        var url = $"api/DesktopIntegration/reservations?page={page}&pageSize={pageSize}&activeOnly=false";
        if (!string.IsNullOrEmpty(sourceSystem))
        {
            url += $"&sourceSystem={Uri.EscapeDataString(sourceSystem)}";
        }
        if (!string.IsNullOrEmpty(status))
        {
            url += $"&status={Uri.EscapeDataString(status)}";
        }
        var (response, error) = await ReadAsync<ReservationListResponse>(url);
        return (response?.Reservations, error);
    }

    public async Task<bool> CancelQueuedInvoiceAsync(string externalReference)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.DeleteAsync($"api/DesktopIntegration/queue/{Uri.EscapeDataString(externalReference)}"));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling queued invoice {Reference}", externalReference);
            return false;
        }
    }

    public async Task<bool> RetryQueuedInvoiceAsync(string externalReference)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync($"api/DesktopIntegration/queue/{Uri.EscapeDataString(externalReference)}/retry", null));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrying queued invoice {Reference}", externalReference);
            return false;
        }
    }

    public async Task<string?> RetryQueuedInvoiceWithReasonAsync(
        string externalReference, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync(
                $"api/DesktopIntegration/queue/{Uri.EscapeDataString(externalReference)}/retry",
                null,
                cancellationToken));

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                return "You do not have permission to retry queued invoices.";
            }

            var (_, message) = await ReadProblemAsync(response, cancellationToken);
            return message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error retrying queued invoice {Reference}", externalReference);
            return "The retry could not reach the API. Try again in a moment.";
        }
    }

    public async Task<bool> CancelReservationAsync(string reservationId, string? reason = null)
    {
        try
        {
            var request = new { ReservationId = reservationId, Reason = reason ?? "Cancelled from web admin" };
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsJsonAsync("api/DesktopIntegration/reservations/cancel", request));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling reservation {Id}", reservationId);
            return false;
        }
    }

    #region Inventory Transfer Queue Methods

    public async Task<(List<InventoryTransferQueueStatusDto>? Result, string? Error)> GetPendingTransferQueueAsync(string? sourceSystem = null, int limit = 100)
    {
        var url = $"api/DesktopIntegration/transfer-queue?limit={limit}";
        if (!string.IsNullOrEmpty(sourceSystem))
        {
            url += $"&sourceSystem={Uri.EscapeDataString(sourceSystem)}";
        }
        return await ReadAsync<List<InventoryTransferQueueStatusDto>>(url);
    }

    public async Task<(List<InventoryTransferQueueStatusDto>? Result, string? Error)> GetTransfersRequiringReviewAsync(int limit = 50)
    {
        return await ReadAsync<List<InventoryTransferQueueStatusDto>>($"api/DesktopIntegration/transfer-queue/review?limit={limit}");
    }

    public async Task<(InventoryTransferQueueStatsDto? Result, string? Error)> GetTransferQueueStatsAsync()
    {
        return await ReadAsync<InventoryTransferQueueStatsDto>("api/DesktopIntegration/transfer-queue/stats");
    }

    public async Task<bool> CancelQueuedTransferAsync(string externalReference)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.DeleteAsync($"api/DesktopIntegration/transfer-queue/{Uri.EscapeDataString(externalReference)}"));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling queued transfer {Reference}", externalReference);
            return false;
        }
    }

    public async Task<bool> RetryQueuedTransferAsync(string externalReference)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync($"api/DesktopIntegration/transfer-queue/{Uri.EscapeDataString(externalReference)}/retry", null));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrying queued transfer {Reference}", externalReference);
            return false;
        }
    }

    #endregion

    #region Desktop Sales & Local Stock

    public Task<DesktopSalesListResponse?> GetDesktopSalesAsync(string? warehouseCode = null, string? cardCode = null, string? consolidationStatus = null, DateTime? fromDate = null, DateTime? toDate = null, int page = 1, int pageSize = 50, string? sourceSystem = null, string? search = null) =>
        GetDesktopSalesAsync(new DesktopSalesQuery
        {
            WarehouseCode = warehouseCode,
            CardCode = cardCode,
            ConsolidationStatus = consolidationStatus,
            FromDate = fromDate,
            ToDate = toDate,
            Page = page,
            PageSize = pageSize,
            SourceSystem = sourceSystem,
            Search = search
        });

    public async Task<DesktopSalesListResponse?> GetDesktopSalesAsync(DesktopSalesQuery query) =>
        (await ReadDesktopSalesAsync(query)).Result;

    public async Task<(DesktopSalesListResponse? Result, string? Error)> ReadDesktopSalesAsync(
        DesktopSalesQuery query, CancellationToken cancellationToken = default)
    {
        try
        {
            var queryParams = new List<string> { $"page={query.Page}", $"pageSize={query.PageSize}" };

            void One(string name, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    queryParams.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
                }
            }

            // Repeated rather than comma-joined, because that is what ASP.NET Core binds to a string[]
            // without a custom binder — `?warehouses=A&warehouses=B`. A blank is dropped rather than sent
            // as an empty key, which would filter to sales whose warehouse is the empty string.
            void Many(string name, IEnumerable<string>? values)
            {
                foreach (var value in values ?? [])
                {
                    One(name, value);
                }
            }

            One("warehouseCode", query.WarehouseCode);
            One("cardCode", query.CardCode);
            One("consolidationStatus", query.ConsolidationStatus);
            One("sourceSystem", query.SourceSystem);
            One("search", query.Search);
            One("paymentDifference", query.PaymentDifference);
            One("sort", query.Sort);

            Many("warehouses", query.Warehouses);
            Many("consolidationStatuses", query.ConsolidationStatuses);
            Many("fiscalizationStatuses", query.FiscalizationStatuses);
            Many("paymentMethods", query.PaymentMethods);
            Many("sourceSystems", query.SourceSystems);
            Many("currencies", query.Currencies);

            if (query.FromDate.HasValue)
                queryParams.Add($"fromDate={query.FromDate.Value:yyyy-MM-dd}");
            if (query.ToDate.HasValue)
                queryParams.Add($"toDate={query.ToDate.Value:yyyy-MM-dd}");
            if (query.MinTotal.HasValue)
                queryParams.Add($"minTotal={query.MinTotal.Value.ToString(CultureInfo.InvariantCulture)}");
            if (query.MaxTotal.HasValue)
                queryParams.Add($"maxTotal={query.MaxTotal.Value.ToString(CultureInfo.InvariantCulture)}");
            if (query.IncludeFacets)
                queryParams.Add("includeFacets=true");

            var url = $"api/DesktopIntegration/sales?{string.Join("&", queryParams)}";
            return await ReadAsync<DesktopSalesListResponse>(url, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting desktop sales");
            return (null, ApiReadFailure.ForException(ex, _httpClient.Timeout));
        }
    }

    public async Task<(EndOfDayReportDto? Result, string? Error)> GetEndOfDayReportAsync(DateTime? reportDate = null)
    {
        var url = "api/DesktopIntegration/end-of-day/report";
        if (reportDate.HasValue)
            url += $"?reportDate={reportDate.Value:yyyy-MM-dd}";

        // A day with no shop or vending sales has no report, and the API says so with a 404. That is an
        // empty day rather than a failed read — the page already draws "No report yet" for a null — and it
        // is an ordinary one now that a day on which only the vans sold is among them.
        return await ReadAsync<EndOfDayReportDto>(url, notFoundIsEmpty: true);
    }

    public async Task<(LocalStockResultDto? Result, string? Error)> GetLocalStockAsync(string warehouseCode, DateTime? snapshotDate = null)
    {
        var url = $"api/DesktopIntegration/stock/{Uri.EscapeDataString(warehouseCode)}/local";
        if (snapshotDate.HasValue)
            url += $"?snapshotDate={snapshotDate.Value:yyyy-MM-dd}";
        return await ReadAsync<LocalStockResultDto>(url, notFoundIsEmpty: true);
    }

    public async Task<(List<string>? Result, string? Error)> GetMonitoredWarehousesAsync()
    {
        return await ReadAsync<List<string>>("api/DesktopIntegration/stock/monitored-warehouses");
    }

    public async Task<(List<string>? Result, string? Error)> SaveMonitoredWarehousesAsync(
        IReadOnlyCollection<string> warehouses, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PutAsJsonAsync(
                "api/DesktopIntegration/stock/monitored-warehouses",
                new { Warehouses = warehouses },
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                return (null, await ReadProblemDetailAsync(response, cancellationToken));
            }

            var result = await response.Content.ReadFromJsonAsync<List<string>>(cancellationToken);
            return result is null
                ? (null, "The API saved the warehouses but returned nothing to show for it.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the monitored warehouses");
            return (null, $"The warehouses could not be saved from here: {ex.Message}");
        }
    }

    public async Task<bool> TriggerStockFetchAsync(IReadOnlyCollection<string>? warehouses = null)
    {
        try
        {
            var response = warehouses is null
                ? await SendAuthenticatedAsync(() => _httpClient.PostAsync("api/DesktopIntegration/stock/fetch-daily", null))
                : await SendAuthenticatedAsync(() => _httpClient.PostAsJsonAsync(
                    "api/DesktopIntegration/stock/fetch-daily", new { Warehouses = warehouses }));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error triggering stock fetch");
            return false;
        }
    }

    public async Task<(WarehouseStockRefreshResultDto? Result, string? Error)> RefreshWarehouseStockAsync(
        string warehouseCode, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync(
                $"api/DesktopIntegration/stock/{Uri.EscapeDataString(warehouseCode)}/refresh",
                null,
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                return (null, await ReadProblemDetailAsync(response, cancellationToken));
            }

            var result = await response.Content.ReadFromJsonAsync<WarehouseStockRefreshResultDto>(cancellationToken);
            return result is null
                ? (null, "The API refreshed the warehouse but returned nothing to show for it.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing stock for {WarehouseCode} from SAP", warehouseCode);
            return (null, $"The refresh could not be completed from here: {ex.Message}");
        }
    }

    public async Task<(DesktopConsolidationResultDto? Result, string? Error)> TriggerConsolidationAsync(
        DateTime consolidationDate, CancellationToken cancellationToken = default)
    {
        try
        {
            // Sent as a bare date. A DateTime would carry the Web server's offset and could land on
            // the neighbouring day once the API reads it.
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsJsonAsync(
                "api/DesktopIntegration/end-of-day/consolidate",
                new { ConsolidationDate = consolidationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                return (null, await ReadProblemDetailAsync(response, cancellationToken));
            }

            var result = await response.Content.ReadFromJsonAsync<DesktopConsolidationResultDto>(cancellationToken);
            return result is null
                ? (null, "The API accepted the consolidation but returned nothing to show for it.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error consolidating desktop sales for {Date:yyyy-MM-dd}", consolidationDate);

            // A run posts one invoice per customer and can outlive the client's timeout, so this is not
            // phrased as a failure. A second run is safe: each customer's invoice is guarded by its
            // CONSOL key, so a customer already posted is not posted twice.
            return (null,
                $"The consolidation could not be completed from here: {ex.Message}. Refresh to see what "
                + "reached SAP before running it again.");
        }
    }

    /// <remarks>
    /// <c>withoutReceipt</c> is Admin only: post a sale that has no fiscal receipt yet, during a fiscal
    /// outage. The API checks the account's role itself.
    /// </remarks>
    public async Task<(DesktopSalePostResultDto? Result, string? Error)> PostSaleToSapAsync(
        string externalReference, bool withoutReceipt = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync(
                $"api/DesktopIntegration/sales/{Uri.EscapeDataString(externalReference)}/post"
                + (withoutReceipt ? "?withoutReceipt=true" : string.Empty),
                null,
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                // The API's own words. Every refusal on this route names the sale and says what is
                // wrong with it — not fiscalised, already in SAP, being posted by somebody else — and
                // a generic "the post failed" would throw away the only part the operator can act on.
                return (null, await ReadProblemDetailAsync(response, cancellationToken));
            }

            var result = await response.Content.ReadFromJsonAsync<DesktopSalePostResultDto>(cancellationToken);
            return result is null
                ? (null, "The API accepted the post but returned nothing to show for it.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error posting desktop sale {ExternalReference} to SAP", externalReference);
            return (null, $"The post could not be sent: {ex.Message}");
        }
    }

    public async Task<(DesktopSaleFiscalisationRetryResultDto? Result, string? Error)> RetrySaleFiscalisationAsync(
        string externalReference, CancellationToken cancellationToken = default)
    {
        var (result, _, error) = await SendFiscalisationRetryAsync(externalReference, cancellationToken);
        return (result, error);
    }

    /// <remarks>
    /// <para>
    /// One request per sale, in order, never side by side. The API has no batch route for this and should
    /// not need one: each retry asks the device first and submits under the sale's one reference, and two
    /// in flight at once against the same device are exactly the race the sweep's
    /// <c>DisallowConcurrentExecution</c> exists to avoid.
    /// </para>
    /// <para>
    /// A device that cannot be asked stops its own sales, not the batch. The API answers
    /// <c>SaleFiscalisationUncheckable</c> when the look-up failed and nothing was sent; asking that device
    /// again for every other sale it signs would wait out its timeout once per sale, the way the sweep used
    /// to before it learned to stop. Sales are signed by the device for their source and warehouse
    /// (<c>FiscalReceiptSource.ForSale</c>), so that pair is what is skipped. Sales on other devices go on.
    /// </para>
    /// </remarks>
    public async Task<DesktopSalesBulkFiscalisationResultDto> RetrySalesFiscalisationAsync(
        IReadOnlyList<DesktopSaleFiscalisationTarget> sales,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var rows = new List<DesktopSaleFiscalisationRowDto>(sales.Count);
        var silentDevices = new HashSet<(string?, string?)>();

        foreach (var sale in sales)
        {
            var device = (sale.SourceSystem, sale.WarehouseCode?.ToUpperInvariant());

            if (cancellationToken.IsCancellationRequested)
            {
                rows.Add(new(sale.ExternalReferenceId, DesktopSaleFiscalisationRowOutcomes.NotSent, null,
                    "Not sent: the page was closed before this sale was reached."));
            }
            else if (silentDevices.Contains(device))
            {
                rows.Add(new(sale.ExternalReferenceId, DesktopSaleFiscalisationRowOutcomes.NotSent, null,
                    "Not sent: its fiscal device could not be asked about an earlier sale in this batch. "
                    + "Retry once the device answers."));
            }
            else
            {
                // Not on the caller's token. Cancelling stops the batch between sales; aborting a request
                // the device may be signing would only lose its answer, and the sale would look unsigned.
                var (result, code, error) = await SendFiscalisationRetryAsync(sale.ExternalReferenceId, CancellationToken.None);

                if (result is not null)
                {
                    rows.Add(new(sale.ExternalReferenceId, result.Outcome, result.FiscalReceiptNumber, result.Message));
                }
                else
                {
                    if (code == UncheckableCode)
                    {
                        silentDevices.Add(device);
                    }

                    rows.Add(new(
                        sale.ExternalReferenceId,
                        code switch
                        {
                            UncheckableCode => DesktopSaleFiscalisationRowOutcomes.Unreachable,
                            NotFiscalisableCode => DesktopSaleFiscalisationRowOutcomes.Refused,
                            _ => DesktopSaleFiscalisationRowOutcomes.Failed
                        },
                        null,
                        WithoutReferencePrefix(error, sale.ExternalReferenceId)));
                }
            }

            progress?.Report(rows.Count);
        }

        return new DesktopSalesBulkFiscalisationResultDto(rows);
    }

    private const string UncheckableCode = "DesktopSales.SaleFiscalisationUncheckable";
    private const string NotFiscalisableCode = "DesktopSales.SaleNotFiscalisable";

    /// <summary>
    /// The API words each refusal "{reference}: {reason}". A results table already has a column for the
    /// reference, so the row says only the reason.
    /// </summary>
    private static string? WithoutReferencePrefix(string? message, string reference) =>
        message is not null && message.StartsWith(reference + ": ", StringComparison.Ordinal)
            ? message[(reference.Length + 2)..]
            : message;

    private async Task<(DesktopSaleFiscalisationRetryResultDto? Result, string? Code, string? Error)> SendFiscalisationRetryAsync(
        string externalReference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsync(
                $"api/DesktopIntegration/sales/{Uri.EscapeDataString(externalReference)}/fiscalise",
                null,
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                var (code, message) = await ReadProblemAsync(response, cancellationToken);
                return (null, code, message);
            }

            var result = await response.Content.ReadFromJsonAsync<DesktopSaleFiscalisationRetryResultDto>(cancellationToken);
            return result is null
                ? (null, null, "The API accepted the retry but returned nothing to show for it.")
                : (result, null, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrying fiscalisation of desktop sale {ExternalReference}", externalReference);

            // Not phrased as a failure to fiscalise: the device may have signed while the reply was lost.
            // Pressing Retry again is safe, because the device is asked for an existing receipt first.
            return (null, null,
                $"The retry could not be completed from here: {ex.Message}. Refresh to see whether the sale "
                + "now has a receipt; retrying again will not sign it twice.");
        }
    }

    public async Task<(DesktopSalesBulkPostResultDto? Result, string? Error)> PostSalesToSapAsync(
        IReadOnlyList<string> externalReferences, bool withoutReceipt = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendAuthenticatedAsync(() => _httpClient.PostAsJsonAsync(
                "api/DesktopIntegration/sales/post-batch",
                new { ExternalReferenceIds = externalReferences, WithoutReceipt = withoutReceipt },
                cancellationToken));

            if (!response.IsSuccessStatusCode)
            {
                return (null, await ReadProblemDetailAsync(response, cancellationToken));
            }

            var result = await response.Content.ReadFromJsonAsync<DesktopSalesBulkPostResultDto>(cancellationToken);
            return result is null
                ? (null, "The API accepted the batch but returned nothing to show for it.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error posting {Count} desktop sales to SAP", externalReferences.Count);

            // A batch can outlive the client's timeout while still posting, so this is deliberately
            // not phrased as a failure. Re-pressing is safe — the sales that made it replay their
            // documents rather than raising a second — and saying so is more useful than an error.
            return (null,
                $"The batch could not be completed from here: {ex.Message}. Refresh to see what reached SAP, "
                + "then post whatever is still awaiting close — anything already posted will not be posted twice.");
        }
    }

    /// <summary>
    /// GETs a JSON body, or says in one sentence why it could not — see <see cref="ApiReadFailure"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every read in this service used to be a <c>GetFromJsonAsync</c> inside a catch that returned null, so a
    /// page could not tell an outage from an empty queue, and said "check that the API is running" or simply
    /// showed nothing. Sent and read in two steps because <c>GetFromJsonAsync</c> throws away the body of a
    /// refusal, and the body is where the API says why.
    /// </para>
    /// <para>
    /// <paramref name="notFoundIsEmpty"/> is for a read whose 404 is an answer — "no snapshot for that day" —
    /// and returns <c>(null, null)</c> for it. Only a 404 carrying the API's problem body counts. A bare 404 is
    /// the Web asking for a route that does not exist, and reading that as "nothing there" is the very failure
    /// this helper exists to stop hiding.
    /// </para>
    /// </remarks>
    private async Task<(T? Result, string? Error)> ReadAsync<T>(
        string url, bool notFoundIsEmpty = false, CancellationToken cancellationToken = default) where T : class
    {
        try
        {
            using var response = await SendAuthenticatedAsync(() => _httpClient.GetAsync(url, cancellationToken));

            if (notFoundIsEmpty
                && response.StatusCode == HttpStatusCode.NotFound
                && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                return (null, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError(
                    "Error reading {Url}: the API answered {StatusCode} {Body}",
                    url, (int)response.StatusCode, ApiErrorResponse.SanitizeForLog(body));
                return (null, ApiReadFailure.ForStatus(response.StatusCode, body));
            }

            var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken);
            return result is null
                ? (null, "The API answered with an empty reply.")
                : (result, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading {Url}", url);
            return (null, ApiReadFailure.ForException(ex, _httpClient.Timeout));
        }
    }

    /// <remarks>
    /// Prefers <c>detail</c> over <c>title</c>: the API's ProblemDetails carries the domain error's
    /// own sentence in detail, while title is the generic status name.
    /// </remarks>
    private static async Task<string> ReadProblemDetailAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemShape>(cancellationToken);

            if (!string.IsNullOrWhiteSpace(problem?.Detail))
            {
                return problem.Detail;
            }

            return string.IsNullOrWhiteSpace(problem?.Title)
                ? $"The API refused the post ({(int)response.StatusCode})."
                : problem.Title;
        }
        catch
        {
            return $"The API refused the post ({(int)response.StatusCode}).";
        }
    }

    /// <summary>
    /// The API's error code and its sentence for the operator.
    /// </summary>
    /// <remarks>
    /// Not <see cref="ReadProblemDetailAsync"/>, which takes <c>detail</c> first. A refusal raised as a
    /// validation error — <c>SaleNotFiscalisable</c> is one — comes back as a validation problem whose
    /// <c>detail</c> is only "The request contains validation errors." and whose reason is in the
    /// <c>errors</c> dictionary, so that reader showed the operator the boilerplate and not the reason.
    /// </remarks>
    private static async Task<(string? Code, string Message)> ReadProblemAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var fallback = $"The API refused the retry ({(int)response.StatusCode}).";

        try
        {
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;

            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;

            var code = Text("code");

            if (root.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in errors.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in entry.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(item.GetString()))
                            {
                                return (code ?? entry.Name, item.GetString()!);
                            }
                        }
                    }
                }
            }

            var detail = Text("detail");
            if (!string.IsNullOrWhiteSpace(detail))
            {
                return (code, detail);
            }

            var title = Text("title");
            return (code, string.IsNullOrWhiteSpace(title) ? fallback : title);
        }
        catch
        {
            return (null, fallback);
        }
    }

    private sealed class ProblemShape
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }

    #endregion

    /// <summary>
    /// As the signed-in user for as long as the session can be renewed: a valid access token is
    /// attached first, and one the API rejects is renewed and the call sent once more.
    /// </summary>
    private Task<HttpResponseMessage> SendAuthenticatedAsync(Func<Task<HttpResponseMessage>> sendAsync)
        => ApiTokenAuthentication.SendAsync(_httpClient, _authStateProvider, _localStorage, sendAsync, _logger);
}

#region DTOs

public class InvoiceQueueStatusDto
{
    public int QueueId { get; set; }
    public string ExternalReference { get; set; } = string.Empty;
    public string ReservationId { get; set; } = string.Empty;
    public string CustomerCode { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public int RetryCount { get; set; }
    public int MaxRetries { get; set; }
    public string? LastError { get; set; }
    public string? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public string? FiscalDeviceNumber { get; set; }
    public string? FiscalReceiptNumber { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public string SourceSystem { get; set; } = string.Empty;
    public string? WarehouseCode { get; set; }
    public decimal TotalAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int WaitTimeSeconds { get; set; }
    public bool IsComplete { get; set; }
    public bool IsFailed { get; set; }
    public bool CanRetry { get; set; }
    public bool CanCancel { get; set; }
}

public class InvoiceQueueStatsDto
{
    public int TotalQueued { get; set; }
    public int Pending { get; set; }
    public int Processing { get; set; }
    public int Completed { get; set; }
    public int Failed { get; set; }
    public int RequiresReview { get; set; }
    public int Cancelled { get; set; }
    // The API counts a seventh status the mirror was missing, so
    // Pending + Processing + Completed + Failed + RequiresReview + Cancelled
    // came up short of TotalQueued by however many invoices had been
    // fiscalized. /desktop-transactions shows the split against the total.
    public int Fiscalized { get; set; }
    public DateTime? OldestPendingAge { get; set; }
    public decimal TotalAmountPending { get; set; }
}

public class StockReservationDto
{
    public string ReservationId { get; set; } = string.Empty;
    public string ExternalReferenceId { get; set; } = string.Empty;
    public string SourceSystem { get; set; } = string.Empty;
    public string DocumentType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CardCode { get; set; } = string.Empty;
    public string? CardName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CreatedBy { get; set; }
    public int? SAPDocEntry { get; set; }
    public int? SAPDocNum { get; set; }
    public List<StockReservationLineDto> Lines { get; set; } = new();
}

public class StockReservationLineDto
{
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public string WarehouseCode { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
}

public class ReservationListResponse
{
    public List<StockReservationDto> Reservations { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public class InventoryTransferQueueStatusDto
{
    public int QueueId { get; set; }
    public string ExternalReference { get; set; } = string.Empty;
    public string FromWarehouse { get; set; } = string.Empty;
    public string ToWarehouse { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public int RetryCount { get; set; }
    public int MaxRetries { get; set; }
    public string? LastError { get; set; }
    public string? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public string SourceSystem { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public int LineCount { get; set; }
    public bool IsTransferRequest { get; set; }
    public int WaitTimeSeconds { get; set; }
    public bool IsComplete { get; set; }
    public bool IsFailed { get; set; }
    public bool CanRetry { get; set; }
    public bool CanCancel { get; set; }
}

public class InventoryTransferQueueStatsDto
{
    public int TotalQueued { get; set; }
    public int Pending { get; set; }
    public int Processing { get; set; }
    public int Completed { get; set; }
    public int Failed { get; set; }
    public int RequiresReview { get; set; }
    public int Cancelled { get; set; }
    public DateTime? OldestPendingAge { get; set; }
    public decimal TotalQuantityPending { get; set; }
}

// Desktop Sales DTOs

/// <summary>
/// Everything <c>GET /api/DesktopIntegration/sales</c> can be narrowed by.
/// </summary>
/// <remarks>
/// The plural properties are the repeatable query parameters — <c>?warehouses=A&amp;warehouses=B</c> — and
/// each stands beside a singular one the API has always had. A caller may set either; the API folds them
/// together, so this does not have to choose.
///
/// An empty <see cref="SourceSystems"/> is not "every channel": the API's default scope leaves out the
/// receipt carriers written for online van sales, whose money is already listed as its own SAP invoice.
/// Naming any channel turns that default off.
/// </remarks>
public sealed record DesktopSalesQuery
{
    public string? WarehouseCode { get; init; }
    public string? CardCode { get; init; }
    public string? ConsolidationStatus { get; init; }
    public string? SourceSystem { get; init; }
    public string? Search { get; init; }

    public IReadOnlyList<string>? Warehouses { get; init; }
    public IReadOnlyList<string>? ConsolidationStatuses { get; init; }
    public IReadOnlyList<string>? FiscalizationStatuses { get; init; }
    public IReadOnlyList<string>? PaymentMethods { get; init; }
    public IReadOnlyList<string>? SourceSystems { get; init; }

    /// <summary>Currency codes; the API reads "ZWG" and "ZiG" as one, so either lists every ZiG sale.</summary>
    public IReadOnlyList<string>? Currencies { get; init; }

    public DateTime? FromDate { get; init; }
    public DateTime? ToDate { get; init; }

    public decimal? MinTotal { get; init; }
    public decimal? MaxTotal { get; init; }

    /// <summary>"any", "exact", "under" or "over" — what was tendered against what was rung up.</summary>
    public string? PaymentDifference { get; init; }

    /// <summary>"newest", "oldest", "total-desc", "total-asc" or "customer".</summary>
    public string? Sort { get; init; }

    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;

    /// <summary>
    /// Ask for the per-group counts and the unfiltered total for the period.
    /// </summary>
    /// <remarks>
    /// Six extra grouped counts on the API side, so it is off unless the caller draws them. The console's
    /// filter panel does; the vending page, which reads this endpoint for two totals, does not.
    /// </remarks>
    public bool IncludeFacets { get; init; }
}

public class DesktopSalesListResponse
{
    public List<DesktopSaleDto> Sales { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public bool HasMore { get; set; }

    /// <summary>
    /// What this period holds before the page's own filters narrowed it — the denominator behind
    /// "filtered from N". Sent only when the request asked for facets; zero otherwise.
    /// </summary>
    public int UnfilteredCount { get; set; }

    /// <summary>
    /// What each filter group would return, counted with that group's own selection lifted.
    /// </summary>
    /// <remarks>
    /// Null when the request did not ask for them, which is every caller but the console. A reader must
    /// therefore treat null as "not asked" rather than "nothing matches" — see the filter panel on
    /// /desktop-sales, which draws chips from these and falls back to a bare label with no count.
    /// </remarks>
    public DesktopSalesFacetsDto? Facets { get; set; }
}

/// <summary>Mirrors the API's <c>DesktopSalesFacets</c>.</summary>
public class DesktopSalesFacetsDto
{
    public List<DesktopSalesFacetDto> Consolidation { get; set; } = new();
    public List<DesktopSalesFacetDto> Fiscalization { get; set; } = new();
    public List<DesktopSalesFacetDto> Warehouse { get; set; } = new();
    public List<DesktopSalesFacetDto> PaymentMethod { get; set; } = new();
    public List<DesktopSalesFacetDto> SourceSystem { get; set; } = new();
    public List<DesktopSalesFacetDto> Currency { get; set; } = new();
}

/// <summary>
/// One value a filter group could be set to, and how many sales would still match if it were.
/// </summary>
/// <remarks>
/// <see cref="Value"/> is the stored value, not a label: a warehouse code, a tender as the till spelled
/// it, or an enum name. The page decides what to call it, and sends it straight back as a filter.
///
/// A column that is empty comes back as <see cref="DesktopSalesFilterValues.Blank"/> rather than as the
/// empty string, so that a chip built on it can be pressed — see that constant.
/// </remarks>
public class DesktopSalesFacetDto
{
    public string Value { get; set; } = string.Empty;
    public int Count { get; set; }
}

/// <summary>
/// Reserved filter values, mirroring the API's <c>DesktopSalesFilterValues</c>.
/// </summary>
/// <remarks>
/// The word has to be identical on both sides. It is written out here rather than shared because this
/// project has no reference to the API's, the way every DTO above it is hand-mirrored.
/// </remarks>
public static class DesktopSalesFilterValues
{
    /// <summary>The column is empty: a sale whose till recorded no tender, or a row with no source.</summary>
    public const string Blank = "(blank)";
}

public class DesktopSaleDto
{
    public int Id { get; set; }

    /// <summary>
    /// The short number a person names this sale by — <c>INV10427</c> — as the API formatted it, and as
    /// the till printed it on the customer's receipt.
    /// </summary>
    /// <remarks>
    /// Read <see cref="Number"/> rather than this, which is empty when the answer came from an API that
    /// predates the field.
    /// </remarks>
    public string SaleNumber { get; set; } = string.Empty;

    /// <summary>
    /// The sale number to show, falling back to building one from <see cref="Id"/>.
    /// </summary>
    /// <remarks>
    /// The API owns the format and sends it formatted, so that what a receipt prints and what this
    /// console displays cannot drift apart. The fallback exists only for the minutes of a rolling
    /// deploy when the Web is ahead of the API: without it the identifier every row now leads with
    /// would render blank, which reads as a broken page rather than an old API.
    /// </remarks>
    public string Number => string.IsNullOrWhiteSpace(SaleNumber) ? $"INV{Id}" : SaleNumber;

    public string ExternalReferenceId { get; set; } = string.Empty;
    public string? SourceSystem { get; set; }
    public string CardCode { get; set; } = string.Empty;
    public string? CardName { get; set; }
    public DateTime DocDate { get; set; }

    /// <summary>
    /// The day SAP records this sale under (posting, due and document date) when the till chose one
    /// other than the day it was sold. Null posts on <see cref="DocDate"/>. Only possible while an admin
    /// allows it — Settings → SAP Connection.
    /// </summary>
    public DateTime? PostingDate { get; set; }

    public decimal TotalAmount { get; set; }
    public decimal VatAmount { get; set; }
    public string Currency { get; set; } = "ZWG";
    public string FiscalizationStatus { get; set; } = string.Empty;
    public string? FiscalReceiptNumber { get; set; }

    // --- The receipt the device issued ---
    //
    // Sent by the API's DesktopSaleListItemDto and, until the drawer grew a QR panel, dropped on the
    // floor here. The sale's receipt is the only place these live: it was signed under the sale's own
    // external reference rather than a SAP document number, so the invoice this sale becomes carries
    // no QR of its own to fall back on.
    //
    // Every one of these is nullable because the API's is. A `string` here against a `string?` there
    // makes System.Text.Json throw on the whole response, and the page reports "no data" rather than
    // the one field that disagreed.

    public string? FiscalQRCode { get; set; }
    public string? FiscalVerificationCode { get; set; }
    public string? FiscalDeviceNumber { get; set; }
    public string? FiscalDayNo { get; set; }

    /// <summary>What the device said when it did not sign, if it did not.</summary>
    public string? FiscalError { get; set; }

    public int FiscalizationAttempts { get; set; }

    public string ConsolidationStatus { get; set; } = string.Empty;
    public int? ConsolidationId { get; set; }
    public string WarehouseCode { get; set; } = string.Empty;
    public string? PaymentMethod { get; set; }
    public string? PaymentReference { get; set; }
    public decimal AmountPaid { get; set; }

    /// <summary>The account id the sale was captured under, as the column holds it.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>
    /// Who that account belongs to, resolved by the API. Null when the id names no account any more.
    /// </summary>
    /// <remarks>
    /// Kept alongside the id rather than replacing it: the id is what support matches against the
    /// till's own logs, and an API that predates this field must still render the drawer.
    /// </remarks>
    public string? CreatedByName { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// The van shop or vending vendor who bought, as the sale recorded them. The id is null once the
    /// customer has been deleted; all three are null on a sale to an SAP business partner.
    /// </summary>
    public int? RouteCustomerId { get; set; }
    public string? RouteCustomerCode { get; set; }
    public string? RouteCustomerName { get; set; }

    // --- Where the sale got to on its way to SAP ---

    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public DateTime? PostedAt { get; set; }
    public int PostingAttempts { get; set; }
    public string? LastPostingError { get; set; }
    public string? PaymentStatus { get; set; }
    public int? PaymentSapDocNum { get; set; }

    /// <summary>Every SAP payment that settled the sale: one for each method it was paid in.</summary>
    public List<int> PaymentSapDocNums { get; set; } = [];

    /// <summary>
    /// Why this sale may not be posted on request, or null when it may be.
    /// </summary>
    /// <remarks>
    /// Decided by the API, deliberately. The rule is a real one — which sources post per sale, which
    /// reach SAP through the consolidation, when an unfiscalised sale must not be invoiced — and a
    /// copy of it here would be a second rule able to offer a button the API then refuses.
    /// </remarks>
    public string? PostRefusal { get; set; }

    /// <summary>
    /// When the API will send this sale to SAP again, while it is held after a post whose outcome is
    /// unknown; null when it is not held, or when the API predates the field.
    /// </summary>
    public DateTime? PostHeldUntilUtc { get; set; }

    /// <summary>Whether the console should offer this sale a "Post to SAP" button.</summary>
    /// <remarks>
    /// Derived from <see cref="PostRefusal"/> rather than read off the wire, so the button and the
    /// reason beside it cannot disagree.
    /// </remarks>
    public bool CanPostToSap => string.IsNullOrWhiteSpace(PostRefusal);

    /// <summary>
    /// Whether an Admin may post this sale before it has a fiscal receipt, during a fiscal outage.
    /// Decided by the API; false when the API predates the field.
    /// </summary>
    public bool CanPostWithoutReceipt { get; set; }

    /// <summary>
    /// When this sale reached SAP before its fiscal receipt; null when it was signed first.
    /// </summary>
    public DateTime? PostedBeforeReceiptAt { get; set; }

    /// <summary>In SAP, and still owed its fiscal receipt.</summary>
    public bool IsReceiptOwed =>
        PostedBeforeReceiptAt is not null &&
        !string.Equals(FiscalizationStatus, "Success", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why this sale may not be fiscalised again on request, or null when it may. Decided by the API
    /// for the same reason <see cref="PostRefusal"/> is.
    /// </summary>
    /// <remarks>
    /// Null also when the API predates the field, so <see cref="CanRetryFiscalisation"/> additionally
    /// requires a failed or pending status rather than offering Retry on every row an older API sends.
    /// </remarks>
    public string? FiscaliseRefusal { get; set; }

    /// <summary>Whether the console should offer this sale a "Retry fiscalisation" button.</summary>
    public bool CanRetryFiscalisation =>
        string.IsNullOrWhiteSpace(FiscaliseRefusal) &&
        (string.Equals(FiscalizationStatus, "Failed", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(FiscalizationStatus, "Pending", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How much of this sale has been credited back, tax-inclusive like <see cref="TotalAmount"/>; 0 when
    /// nothing has.
    /// </summary>
    /// <remarks>
    /// The API has sent this on every row since the till needed it; the mirror did not carry it, so the
    /// list showed a credited sale at what it was rung up for. Only credits that gave something back are
    /// in it — a till credit ZIMRA accepted, a SAP memo not cancelled.
    /// </remarks>
    public decimal CreditedAmount { get; set; }

    /// <summary>The numbers of the credits behind <see cref="CreditedAmount"/>; empty when none.</summary>
    public List<string> CreditNoteNumbers { get; set; } = new();

    /// <summary><see cref="TotalAmount"/> less <see cref="CreditedAmount"/>: what the sale stands at.</summary>
    public decimal NetOfCredits => TotalAmount - CreditedAmount;

    /// <summary>Whether the credits give back the whole sale, to the cent — the API's own rule.</summary>
    public bool IsFullyCredited => CreditedAmount > 0m && CreditedAmount >= Math.Abs(TotalAmount) - 0.01m;

    /// <summary>
    /// How the sale was paid: each tender of a sale paid several ways (<see cref="PaymentMethod"/>
    /// <c>Split</c>) with its amount net of change, or one payment of its tender for its total. Empty only
    /// from an API older than split payments.
    /// </summary>
    public List<DesktopSalePaymentDto> Payments { get; set; } = new();

    /// <summary>Whether the sale was paid with several tenders.</summary>
    public bool IsSplitPayment => Payments.Count > 1
        || string.Equals(PaymentMethod?.Trim(), "Split", StringComparison.OrdinalIgnoreCase);

    public List<DesktopSaleLineDto> Lines { get; set; } = new();
}

/// <summary>One way a sale was paid. Mirrors the API's <c>DesktopSalePaymentDto</c>.</summary>
public class DesktopSalePaymentDto
{
    public string? PaymentMethod { get; set; }
    public string? PaymentReference { get; set; }

    /// <summary>What this tender paid toward the sale, net of change.</summary>
    public decimal Amount { get; set; }

    /// <summary>What was handed over in it, when more than the amount; cash on a split sale only.</summary>
    public decimal? Tendered { get; set; }
}

/// <summary>
/// What retrying one sale's fiscalisation did. Mirrors the API's <c>DesktopSaleFiscalisationRetryResult</c>.
/// </summary>
public class DesktopSaleFiscalisationRetryResultDto
{
    public string ExternalReferenceId { get; set; } = string.Empty;

    /// <summary>"Fiscalised" or "AlreadyFiscalised".</summary>
    public string Outcome { get; set; } = string.Empty;

    public string? FiscalReceiptNumber { get; set; }
    public string? Message { get; set; }
}

/// <summary>A sale to retry, with what decides which fiscal device signs it.</summary>
public sealed record DesktopSaleFiscalisationTarget(
    string ExternalReferenceId,
    string? SourceSystem,
    string? WarehouseCode);

/// <summary>
/// The outcomes of one sale in a batch retry. The first two are the API's own; the rest say why the API
/// did not sign it.
/// </summary>
public static class DesktopSaleFiscalisationRowOutcomes
{
    public const string Fiscalised = "Fiscalised";
    public const string AlreadyFiscalised = "AlreadyFiscalised";

    /// <summary>The device was asked to sign and did not.</summary>
    public const string Failed = "Failed";

    /// <summary>The device could not be asked whether it already holds the receipt, so nothing was sent.</summary>
    public const string Unreachable = "Unreachable";

    /// <summary>The API will not retry this sale — already fiscalised, signed elsewhere, still at the till.</summary>
    public const string Refused = "Refused";

    /// <summary>Not asked: its device had already failed to answer in this batch.</summary>
    public const string NotSent = "NotSent";
}

public sealed record DesktopSaleFiscalisationRowDto(
    string ExternalReferenceId,
    string Outcome,
    string? FiscalReceiptNumber,
    string? Message)
{
    public bool HasReceipt =>
        Outcome is DesktopSaleFiscalisationRowOutcomes.Fiscalised or DesktopSaleFiscalisationRowOutcomes.AlreadyFiscalised;
}

public sealed record DesktopSalesBulkFiscalisationResultDto(IReadOnlyList<DesktopSaleFiscalisationRowDto> Results)
{
    public int Requested => Results.Count;
    public int WithReceipt => Results.Count(r => r.HasReceipt);
    public int Count(string outcome) => Results.Count(r => r.Outcome == outcome);
}

/// <summary>
/// What posting one sale to SAP did. Mirrors the API's <c>DesktopSalePostResult</c>.
/// </summary>
public class DesktopSalePostResultDto
{
    public string ExternalReferenceId { get; set; } = string.Empty;

    /// <summary>One of <see cref="DesktopSalePostOutcomes"/>.</summary>
    public string Outcome { get; set; } = string.Empty;

    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// The values <see cref="DesktopSalePostResultDto.Outcome"/> takes, spelled as the API spells them.
/// </summary>
/// <remarks>
/// Constants rather than an enum on this side. The API sends these as strings, and an enum would
/// turn a value this build has not heard of into a deserialization failure — losing the whole batch's
/// outcomes over one row.
/// </remarks>
public static class DesktopSalePostOutcomes
{
    public const string Posted = "Posted";
    public const string AlreadyInSap = "AlreadyInSap";
    public const string InProgress = "InProgress";
    public const string Failed = "Failed";
    public const string NotPostable = "NotPostable";
}

/// <summary>
/// The values <c>DesktopSaleDto.PaymentStatus</c> takes, as the API writes them.
/// </summary>
/// <remarks>
/// Mirrored from the API's <c>DesktopSalePaymentStatuses</c>, which lives in a project this one does
/// not reference. Anything not listed here is a status this build predates, and the page renders it
/// as "not settled yet" rather than falling over — the settlement line is context, not the reason
/// the drawer was opened.
/// </remarks>
public static class DesktopSalePaymentStatuses
{
    public const string Posted = "Posted";

    /// <summary>Paid several ways, and only some of those payments are in SAP.</summary>
    public const string PartlyPosted = "PartlyPosted";

    /// <summary>SAP already showed the invoice settled, so no payment was sent.</summary>
    public const string PostedUnconfirmed = "PostedUnconfirmed";

    public const string Failed = "Failed";

    /// <summary>The tender has no SAP payment means, or a swipe has no configured card code.</summary>
    public const string Unmapped = "Unmapped";
}

/// <summary>
/// What a bulk post did, sale by sale. Mirrors the API's <c>DesktopSalesBulkPostResult</c>.
/// </summary>
/// <remarks>
/// The counts are recomputed from <see cref="Results"/> rather than read off the wire, for the same
/// reason the API derives them: a summary that can disagree with the rows beneath it eventually does.
/// </remarks>
public class DesktopSalesBulkPostResultDto
{
    public List<DesktopSalePostResultDto> Results { get; set; } = new();

    public int Requested => Results.Count;
    public int Posted => Count(DesktopSalePostOutcomes.Posted);
    public int AlreadyInSap => Count(DesktopSalePostOutcomes.AlreadyInSap);
    public int InProgress => Count(DesktopSalePostOutcomes.InProgress);
    public int Failed => Count(DesktopSalePostOutcomes.Failed);
    public int NotPostable => Count(DesktopSalePostOutcomes.NotPostable);

    /// <summary>Everything SAP now holds, however it got there.</summary>
    public int InSap => Posted + AlreadyInSap;

    private int Count(string outcome) =>
        Results.Count(result => string.Equals(result.Outcome, outcome, StringComparison.Ordinal));
}

/// <summary>
/// What <c>POST end-of-day/consolidate</c> answers: the API's <c>ConsolidateDailySalesResult</c>,
/// less the per-customer groups, which the page does not show.
/// </summary>
public class DesktopConsolidationResultDto
{
    public DateTime ConsolidationDate { get; set; }
    public int TotalSalesProcessed { get; set; }
    public int SuccessfulPostings { get; set; }
    public int FailedPostings { get; set; }
}

public class DesktopSaleLineDto
{
    public int LineNum { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    public string WarehouseCode { get; set; } = string.Empty;
    public string? TaxCode { get; set; }
    public decimal DiscountPercent { get; set; }

    /// <summary>How many of <see cref="Quantity"/> have been credited back; 0 when none have.</summary>
    public decimal CreditedQuantity { get; set; }

    /// <summary>
    /// What was credited back on this line, tax-inclusive like the sale's credited total — and so not on
    /// the basis of <see cref="LineTotal"/>, which a till sale holds before tax.
    /// </summary>
    public decimal CreditedAmount { get; set; }
}

// End of Day Report DTOs

/// <summary>
/// The day's sales, and the money on them, as the API reports them.
/// </summary>
/// <remarks>
/// The tills sell in ZiG as well as USD. The top-level money fields are every currency added together
/// and kept only for older readers: show <see cref="CurrencyTotals"/> instead.
/// </remarks>
public class EndOfDayReportDto
{
    public DateTime ReportDate { get; set; }
    public DateTime GeneratedAt { get; set; }
    public int TotalSalesCount { get; set; }

    /// <summary>All currencies added together; do not show as money. See <see cref="CurrencyTotals"/>.</summary>
    public decimal TotalSalesAmount { get; set; }

    /// <summary>All currencies added together; do not show as money. See <see cref="CurrencyTotals"/>.</summary>
    public decimal TotalVatAmount { get; set; }

    /// <summary>All currencies added together; do not show as money. See <see cref="CurrencyTotals"/>.</summary>
    public decimal TotalAmountPaid { get; set; }

    /// <summary>
    /// What has been credited back on the day's sales, tax-inclusive like <see cref="TotalSalesAmount"/>.
    /// Counted against the day of the sale, not the day the credit was raised. All currencies added
    /// together; do not show as money.
    /// </summary>
    public decimal TotalCreditedAmount { get; set; }

    /// <summary>
    /// <see cref="TotalSalesAmount"/> less <see cref="TotalCreditedAmount"/>, as the API states it. All
    /// currencies added together; do not show as money.
    /// </summary>
    public decimal TotalNetOfCredits { get; set; }

    /// <summary>The day's money, one entry per currency: USD first, then by name. Empty from an older API.</summary>
    public List<EndOfDayCurrencyTotalDto> CurrencyTotals { get; set; } = new();

    /// <summary>How many of the day's sales have had anything credited back.</summary>
    public int CreditedSalesCount { get; set; }

    /// <summary>How many of those were credited back in full.</summary>
    public int FullyCreditedSalesCount { get; set; }

    public int PostedInvoiceCount { get; set; }
    public int UnpostedInvoiceCount { get; set; }
    public List<BPSummaryDto> BusinessPartnerSummaries { get; set; } = new();
    public List<UnpostedSaleDto> UnpostedSales { get; set; } = new();

    /// <summary>
    /// SAP's booked gross profit on the posted sales here; null when none is costed yet. All currencies
    /// added together; do not show as money.
    /// </summary>
    public decimal? GrossProfit { get; set; }

    /// <summary>The value before VAT <see cref="GrossProfit"/> was measured on; all currencies added together.</summary>
    public decimal? CostedNetAmount { get; set; }

    /// <summary>How many of the sales <see cref="GrossProfit"/> was measured on.</summary>
    public int CostedSalesCount { get; set; }

    /// <summary><see cref="GrossProfit"/> as a percentage of <see cref="CostedNetAmount"/>, as the API states it.</summary>
    public decimal? MarginPercent { get; set; }

    /// <summary>Whether SAP's booked gross profit could be read; null from an older API.</summary>
    public ShopInventory.Web.Features.Reports.Queries.GetManagementSalesReport.ManagementMarginStatus? Margin { get; set; }
}

/// <summary>The day's money in one currency. Mirrors the API's <c>EndOfDayCurrencyTotalDto</c>.</summary>
public class EndOfDayCurrencyTotalDto
{
    /// <summary>The currency, as the API keys it: "USD", "ZIG".</summary>
    public string Currency { get; set; } = string.Empty;

    public int SalesCount { get; set; }
    public decimal TotalSalesAmount { get; set; }
    public decimal TotalVatAmount { get; set; }
    public decimal TotalAmountPaid { get; set; }
    public decimal TotalCreditedAmount { get; set; }

    /// <summary><see cref="TotalSalesAmount"/> less <see cref="TotalCreditedAmount"/>, as the API states it.</summary>
    public decimal TotalNetOfCredits { get; set; }

    public int CreditedSalesCount { get; set; }
    public int FullyCreditedSalesCount { get; set; }

    /// <summary>SAP's booked gross profit on these sales; null when none is costed yet.</summary>
    public decimal? GrossProfit { get; set; }

    /// <summary>The value before VAT <see cref="GrossProfit"/> was measured on.</summary>
    public decimal? CostedNetAmount { get; set; }

    /// <summary>How many of these sales <see cref="GrossProfit"/> was measured on.</summary>
    public int CostedSalesCount { get; set; }

    /// <summary><see cref="GrossProfit"/> as a percentage of <see cref="CostedNetAmount"/>, as the API states it.</summary>
    public decimal? MarginPercent { get; set; }
}

public class BPSummaryDto
{
    public string CardCode { get; set; } = string.Empty;
    public string? CardName { get; set; }

    /// <summary>The currency every amount on this row is in; blank from an older API.</summary>
    public string Currency { get; set; } = string.Empty;
    public int SalesCount { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal TotalVat { get; set; }
    public decimal TotalPaid { get; set; }

    /// <summary>What has been credited back on this customer's sales of the day, tax-inclusive.</summary>
    public decimal CreditedAmount { get; set; }

    /// <summary><see cref="TotalAmount"/> less <see cref="CreditedAmount"/>, as the API states it.</summary>
    public decimal NetOfCredits { get; set; }

    /// <summary>SAP's booked gross profit on the posted sales here; null when none is costed yet.</summary>
    public decimal? GrossProfit { get; set; }

    /// <summary>The value before VAT <see cref="GrossProfit"/> was measured on.</summary>
    public decimal? CostedNetAmount { get; set; }

    /// <summary>How many of the sales <see cref="GrossProfit"/> was measured on.</summary>
    public int CostedSalesCount { get; set; }

    /// <summary><see cref="GrossProfit"/> as a percentage of <see cref="CostedNetAmount"/>, as the API states it.</summary>
    public decimal? MarginPercent { get; set; }
}

public class UnpostedSaleDto
{
    public int SaleId { get; set; }
    public string ExternalReferenceId { get; set; } = string.Empty;
    public string CardCode { get; set; } = string.Empty;
    public string? CardName { get; set; }

    /// <summary>The currency <see cref="Amount"/> is in; blank from an older API.</summary>
    public string Currency { get; set; } = string.Empty;

    public decimal Amount { get; set; }
    public string? FiscalReceiptNumber { get; set; }
    public string ConsolidationStatus { get; set; } = string.Empty;
    public string? Reason { get; set; }
}

// Local Stock DTOs

/// <summary>Mirrors the API's <c>RefreshWarehouseStockResult</c>.</summary>
public class WarehouseStockRefreshResultDto
{
    public string WarehouseCode { get; set; } = string.Empty;
    public DateTime LedgerDay { get; set; }
    public int ItemsChecked { get; set; }
    public int ItemsCorrected { get; set; }
    public int ItemsAdded { get; set; }
    public DateTime RefreshedAt { get; set; }
    public bool SnapshotRefetched { get; set; }
    public int RowsFetched { get; set; }
    public bool ByTransfer { get; set; }
    public int TransfersApplied { get; set; }
    public int TransfersToday { get; set; }
    public int TransfersNotApplied { get; set; }
}

public class LocalStockResultDto
{
    public string WarehouseCode { get; set; } = string.Empty;
    public DateTime SnapshotDate { get; set; }
    public string SnapshotStatus { get; set; } = string.Empty;
    public List<LocalStockItemDto> Items { get; set; } = new();
    public string? LastError { get; set; }
}

public class LocalStockItemDto
{
    public string ItemCode { get; set; } = string.Empty;
    public string? ItemDescription { get; set; }
    public string WarehouseCode { get; set; } = string.Empty;
    public decimal AvailableQuantity { get; set; }
    public decimal OriginalQuantity { get; set; }
    public decimal TransferAdjustment { get; set; }

    /// <summary>Units sales took off the item on the snapshot day, net of returns.</summary>
    public decimal SoldToday { get; set; }

    /// <summary>
    /// Units the tills have sold that SAP has not invoiced yet. SAP still counts them, so they must not
    /// be moved out of the warehouse. Null on a past snapshot: it is the position now.
    /// </summary>
    public decimal? SoldNotInSap { get; set; }
    public List<LocalStockBatchDto> Batches { get; set; } = new();
}

public class LocalStockBatchDto
{
    public string? BatchNumber { get; set; }
    public decimal AvailableQuantity { get; set; }
    public decimal OriginalQuantity { get; set; }
    public DateTime? ExpiryDate { get; set; }
}

#endregion
