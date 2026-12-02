using ShopInventory.Web.Models;
using System.Net.Http.Json;

namespace ShopInventory.Web.Services;

public interface IVanSalesReportService
{
    Task<ReportResult<DepartureComplianceReportResponse>> GetComplianceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        CancellationToken cancellationToken = default);

    Task<ReportResult<VanSalesPerformanceReportResponse>> GetPerformanceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        int topItems = 50,
        CancellationToken cancellationToken = default);

    Task<ReportResult<AdrPerformanceReportResponse>> GetAdrPerformanceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        int topItems = 25,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The sales reps' and ADRs' orders followed to the van sales they became. <paramref name="role"/>
    /// is "Sales" or "ADR"; null for both.
    /// </summary>
    Task<ReportResult<OrderConversionReportResponse>> GetOrderConversionReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? role = null,
        Guid? userId = null,
        CancellationToken cancellationToken = default);

    Task<ReportResult<VanSalesCoverageReportResponse>> GetCoverageReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        int lapseDays = 90,
        VanSalesCoverageGranularity granularity = VanSalesCoverageGranularity.Month,
        CancellationToken cancellationToken = default);

    Task<ReportResult<VanReplenishmentReportResponse>> GetReplenishmentReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? vanWarehouseCode = null,
        string? depotWarehouseCode = null,
        CancellationToken cancellationToken = default);

    Task<ReportResult<VanStockReportResponse>> GetStockReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? vanWarehouseCode = null,
        int deadStockDays = 14,
        CancellationToken cancellationToken = default);

    Task<List<RouteDto>> GetRoutesAsync(bool includeInactive = false);

    /// <summary>The telematics fleet, for the truck registration picker on the route editor.</summary>
    Task<TelematicsVehiclesResponse> GetTelematicsVehiclesAsync(bool includeRetired = false);

    /// <summary>The fleet audit: one row per vehicle over a period, each carrying its own days.</summary>
    Task<FleetAuditResponse?> GetFleetAuditAsync(
        DateTime? fromDate = null, DateTime? toDate = null, string? registration = null);

    /// <summary>
    /// Links a vehicle to a van sales account, or clears the link with a null code. Returns the
    /// server's refusal rather than swallowing it: a duplicate account and a vehicle that is not
    /// in the fleet are both things a person can act on.
    /// </summary>
    Task<string?> LinkVehicleBusinessPartnerAsync(
        string registration, string? businessPartnerCode, string? businessPartnerName);

    /// <summary>Creates or updates a route. Returns the saved route, or the server's refusal.</summary>
    Task<(RouteDto? Route, string? Error)> SaveRouteAsync(RouteDto route);

    /// <summary>
    /// The daily truck report: a row per route per day and each route's period against its target.
    /// Null when the report could not be read, which is not the same as an empty one.
    /// </summary>
    Task<ReportResult<VanDailyTruckReportResponse>> GetDailyTruckReportAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// The daily truck report with every amount before VAT, which is how the management report counts. A
    /// report that comes back with VAT is a failure, not a report: its figures would be read as before VAT.
    /// </summary>
    Task<ReportResult<VanDailyTruckReportResponse>> GetDailyTruckReportBeforeVatAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// What the management report needs beyond the truck report: the chosen products sold per truck per
    /// day, before VAT, and the market breakages each truck brought back.
    /// </summary>
    Task<ReportResult<VanManagementExtrasResponse>> GetManagementExtrasAsync(
        DateTime fromDate, DateTime toDate, IReadOnlyCollection<string> itemCodes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the office's figures for a truck's day. Returns the entry as it now stands, or the
    /// server's refusal.
    /// </summary>
    Task<(VanTruckDayEntry? Entry, string? Error)> SaveTruckDayEntryAsync(
        int routeId, DateTime tradingDate, VanTruckDayEntryInput entry);

    /// <summary>Every truck's sales target for the month <paramref name="month"/> falls in.</summary>
    Task<ReportResult<VanMonthTargets>> GetMonthTargetsAsync(DateTime month, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves these trucks' targets for the month. Returns the month as it now stands, or the server's
    /// refusal in its own words.
    /// </summary>
    Task<(VanMonthTargets? Targets, string? Error)> SaveMonthTargetsAsync(
        DateTime month, IReadOnlyList<VanRouteMonthTargetInput> targets);

    /// <summary>
    /// Corrects the odometer readings a rep typed on one trading day. Admin only. Returns null on
    /// success, or the server's refusal in words a person can act on.
    /// </summary>
    Task<string?> CorrectRouteDayMileageAsync(int vanRouteDayId, MileageCorrectionInput correction);

    /// <summary>Deletes a route. Returns null on success, or the server's refusal.</summary>
    Task<string?> DeleteRouteAsync(int id);

    /// <summary>The areas the routes work. <paramref name="routeId"/> narrows it to one route.</summary>
    Task<List<RouteStopDto>> GetRouteStopsAsync(int? routeId = null, bool includeInactive = false);

    /// <summary>Adds or edits a stop. Returns the saved stop, or the server's refusal.</summary>
    Task<(RouteStopDto? Stop, string? Error)> SaveRouteStopAsync(RouteStopDto stop);

    /// <summary>Drops a stop from the plan. Returns null on success, or the server's refusal.</summary>
    Task<string?> DeleteRouteStopAsync(int id);

    /// <summary>
    /// Puts one heading's stops into a new order. <paramref name="stopIds"/> must be every stop that
    /// heading holds. Returns null on success, or the server's refusal.
    /// </summary>
    Task<string?> ReorderRouteStopsAsync(
        int routeId,
        DayOfWeek? dayOfWeek,
        int? weekNumber,
        int alternateSet,
        IReadOnlyList<int> stopIds);
}

/// <summary>
/// The portal's client for the van sales reporting endpoints.
/// </summary>
/// <remarks>
/// The URLs here are hand-written strings against a controller in another project, which is a known
/// way for this codebase to break quietly: a route that no longer exists returns 404, the catch below
/// swallows it, and the page reports "no data" as though the vans had a quiet month. Both paths are
/// checked against <c>VanSalesReportController</c> — <c>api/van-sales/compliance-report</c>,
/// <c>api/van-sales/performance-report</c>, <c>api/van-sales/adr-performance-report</c>,
/// <c>api/van-sales/order-conversion-report</c>,
/// <c>api/van-sales/coverage-report</c>,
/// <c>api/van-sales/replenishment-report</c>, <c>api/van-sales/stock-report</c> and
/// <c>api/van-sales/routes</c>, <c>api/van-sales/route-stops</c>,
/// <c>api/van-sales/route-stops/reorder</c>, <c>api/van-sales/telematics/vehicles</c>,
/// <c>api/van-sales/fleet-audit</c>, <c>api/van-sales/fleet/{registration}/business-partner</c>,
/// <c>api/van-sales/truck-report</c>, <c>api/van-sales/truck-days/{routeId}/{tradingDate}</c> and
/// <c>api/van-sales/route-days/{id}/mileage</c>
/// — and the exception is logged rather than only returned as null, so a wrong URL leaves a trail.
/// </remarks>
public class VanSalesReportService(HttpClient httpClient, ILogger<VanSalesReportService> logger)
    : IVanSalesReportService
{
    public async Task<ReportResult<DepartureComplianceReportResponse>> GetComplianceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>();

        // Dates only: these are CAT trading days, not instants. Sending a time component would
        // invite the API to treat them as UTC and shift the window.
        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (userId.HasValue) queryParams.Add($"userId={userId.Value}");
        if (!string.IsNullOrWhiteSpace(routeCode))
            queryParams.Add($"routeCode={Uri.EscapeDataString(routeCode)}");

        var url = queryParams.Count > 0
            ? $"api/van-sales/compliance-report?{string.Join("&", queryParams)}"
            : "api/van-sales/compliance-report";

        return await GetReportAsync<DepartureComplianceReportResponse>(url, "compliance report", cancellationToken);
    }

    public async Task<ReportResult<VanSalesPerformanceReportResponse>> GetPerformanceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        int topItems = 50,
        CancellationToken cancellationToken = default)
    {
        // Dates only, for the reason given above: these are CAT trading days, not instants.
        var queryParams = new List<string> { $"topItems={topItems}" };

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (userId.HasValue) queryParams.Add($"userId={userId.Value}");
        if (!string.IsNullOrWhiteSpace(routeCode))
            queryParams.Add($"routeCode={Uri.EscapeDataString(routeCode)}");

        var url = $"api/van-sales/performance-report?{string.Join("&", queryParams)}";

        return await GetReportAsync<VanSalesPerformanceReportResponse>(url, "performance report", cancellationToken);
    }

    public async Task<ReportResult<AdrPerformanceReportResponse>> GetAdrPerformanceReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        int topItems = 25,
        CancellationToken cancellationToken = default)
    {
        // Dates only: these are CAT trading days, not instants.
        var queryParams = new List<string> { $"topItems={topItems}" };

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (userId.HasValue) queryParams.Add($"userId={userId.Value}");

        var url = queryParams.Count > 0
            ? $"api/van-sales/adr-performance-report?{string.Join("&", queryParams)}"
            : "api/van-sales/adr-performance-report";

        return await GetReportAsync<AdrPerformanceReportResponse>(url, "ADR performance report", cancellationToken);
    }

    public async Task<ReportResult<OrderConversionReportResponse>> GetOrderConversionReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? role = null,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        // Dates only: these are CAT trading days, not instants.
        var queryParams = new List<string>();

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(role)) queryParams.Add($"role={Uri.EscapeDataString(role)}");
        if (userId.HasValue) queryParams.Add($"userId={userId.Value}");

        var url = queryParams.Count > 0
            ? $"api/van-sales/order-conversion-report?{string.Join("&", queryParams)}"
            : "api/van-sales/order-conversion-report";

        return await GetReportAsync<OrderConversionReportResponse>(url, "order conversion report", cancellationToken);
    }

    public async Task<ReportResult<VanSalesCoverageReportResponse>> GetCoverageReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? userId = null,
        string? routeCode = null,
        int lapseDays = 90,
        VanSalesCoverageGranularity granularity = VanSalesCoverageGranularity.Month,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>
        {
            $"lapseDays={lapseDays}",
            $"granularity={granularity}"
        };

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (userId.HasValue) queryParams.Add($"userId={userId.Value}");
        if (!string.IsNullOrWhiteSpace(routeCode))
            queryParams.Add($"routeCode={Uri.EscapeDataString(routeCode)}");

        var url = $"api/van-sales/coverage-report?{string.Join("&", queryParams)}";

        return await GetReportAsync<VanSalesCoverageReportResponse>(url, "coverage report", cancellationToken);
    }

    public async Task<ReportResult<VanReplenishmentReportResponse>> GetReplenishmentReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? vanWarehouseCode = null,
        string? depotWarehouseCode = null,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>();

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(vanWarehouseCode))
            queryParams.Add($"vanWarehouseCode={Uri.EscapeDataString(vanWarehouseCode)}");
        if (!string.IsNullOrWhiteSpace(depotWarehouseCode))
            queryParams.Add($"depotWarehouseCode={Uri.EscapeDataString(depotWarehouseCode)}");

        var url = queryParams.Count > 0
            ? $"api/van-sales/replenishment-report?{string.Join("&", queryParams)}"
            : "api/van-sales/replenishment-report";

        return await GetReportAsync<VanReplenishmentReportResponse>(url, "replenishment report", cancellationToken);
    }

    public async Task<ReportResult<VanStockReportResponse>> GetStockReportAsync(
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? vanWarehouseCode = null,
        int deadStockDays = 14,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string> { $"deadStockDays={deadStockDays}" };

        if (fromDate.HasValue) queryParams.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
        if (toDate.HasValue) queryParams.Add($"toDate={toDate.Value:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(vanWarehouseCode))
            queryParams.Add($"vanWarehouseCode={Uri.EscapeDataString(vanWarehouseCode)}");

        var url = $"api/van-sales/stock-report?{string.Join("&", queryParams)}";

        return await GetReportAsync<VanStockReportResponse>(url, "van stock report", cancellationToken);
    }

    public async Task<List<RouteDto>> GetRoutesAsync(bool includeInactive = false)
    {
        try
        {
            var url = $"api/van-sales/routes?includeInactive={includeInactive.ToString().ToLowerInvariant()}";
            return await httpClient.GetFromJsonAsync<List<RouteDto>>(url) ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching routes");
            return [];
        }
    }

    public async Task<TelematicsVehiclesResponse> GetTelematicsVehiclesAsync(bool includeRetired = false)
    {
        try
        {
            var url = "api/van-sales/telematics/vehicles"
                      + $"?includeRetired={includeRetired.ToString().ToLowerInvariant()}";

            return await httpClient.GetFromJsonAsync<TelematicsVehiclesResponse>(url)
                   ?? new TelematicsVehiclesResponse();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching the telematics fleet");

            // A reason rather than a bare empty list, so the route editor can say the vehicle
            // list could not be fetched instead of implying the fleet is empty. The registration
            // stays typeable either way.
            return new TelematicsVehiclesResponse
            {
                Reason = "The vehicle list could not be fetched. Type the registration instead."
            };
        }
    }

    public async Task<FleetAuditResponse?> GetFleetAuditAsync(
        DateTime? fromDate = null, DateTime? toDate = null, string? registration = null)
    {
        try
        {
            // Dates only: these are CAT trading days, not instants, for the reason the
            // compliance report gives above.
            var query = new List<string>();

            if (fromDate.HasValue) query.Add($"fromDate={fromDate.Value:yyyy-MM-dd}");
            if (toDate.HasValue) query.Add($"toDate={toDate.Value:yyyy-MM-dd}");
            if (!string.IsNullOrWhiteSpace(registration))
                query.Add($"registration={Uri.EscapeDataString(registration)}");

            var url = query.Count > 0
                ? $"api/van-sales/fleet-audit?{string.Join("&", query)}"
                : "api/van-sales/fleet-audit";

            return await httpClient.GetFromJsonAsync<FleetAuditResponse>(url);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching the fleet audit");
            return null;
        }
    }

    public async Task<string?> LinkVehicleBusinessPartnerAsync(
        string registration, string? businessPartnerCode, string? businessPartnerName)
    {
        try
        {
            var response = await httpClient.PutAsJsonAsync(
                $"api/van-sales/fleet/{Uri.EscapeDataString(registration)}/business-partner",
                new { businessPartnerCode, businessPartnerName });

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Linking {Registration} to {Account} failed with {Status}: {Detail}",
                registration, businessPartnerCode ?? "(none)", (int)response.StatusCode, problem);

            return problem;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error linking {Registration}", registration);
            return $"The link could not be saved: {ex.Message}";
        }
    }

    public async Task<(RouteDto? Route, string? Error)> SaveRouteAsync(RouteDto route)
    {
        try
        {
            var payload = new
            {
                code = route.Code,
                name = route.Name,
                territory = route.Territory,
                truckRegNo = route.TruckRegNo,
                isActive = route.IsActive,
                temperatureMinC = route.TemperatureMinC,
                temperatureMaxC = route.TemperatureMaxC,
                temperatureProbeChannel = route.TemperatureProbeChannel,
                dailySalesTarget = route.DailySalesTarget
            };

            var response = route.Id > 0
                ? await httpClient.PutAsJsonAsync($"api/van-sales/routes/{route.Id}", payload)
                : await httpClient.PostAsJsonAsync("api/van-sales/routes", payload);

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<RouteDto>(), null);
            }

            // The server refuses for reasons a person can act on — a duplicate code, or vans still on
            // a route being retired — so its message is surfaced rather than swallowed into a generic
            // failure. Unlike the read paths above, a failed save must never look like success.
            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Saving route {Code} failed with {Status}: {Detail}",
                route.Code, (int)response.StatusCode, problem);

            return (null, problem);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error saving route {Code}", route.Code);
            return (null, $"The route could not be saved: {ex.Message}");
        }
    }

    public async Task<ReportResult<VanDailyTruckReportResponse>> GetDailyTruckReportAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        // Dates only: these are CAT trading days, not instants.
        return await GetReportAsync<VanDailyTruckReportResponse>(
            $"api/van-sales/truck-report?fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}",
            "daily truck report",
            cancellationToken);
    }

    public async Task<ReportResult<VanDailyTruckReportResponse>> GetDailyTruckReportBeforeVatAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        var result = await GetReportAsync<VanDailyTruckReportResponse>(
            $"api/van-sales/truck-report?fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}&beforeVat=true",
            "daily truck report",
            cancellationToken);

        // An API older than the option ignores it and answers with VAT. Its figures under before-VAT
        // headings would be wrong by the VAT and look right, so they are refused, not shown.
        if (result.Value is { AmountsBeforeVat: false })
        {
            logger.LogWarning("The API answered the truck report before VAT with amounts that include VAT; it predates the beforeVat option.");
            return ReportResult<VanDailyTruckReportResponse>.Failure(
                "The server sent the van figures with VAT, and this report counts them before VAT. Update the API to the same version as the web app.");
        }

        return result;
    }

    public async Task<ReportResult<VanManagementExtrasResponse>> GetManagementExtrasAsync(
        DateTime fromDate, DateTime toDate, IReadOnlyCollection<string> itemCodes, CancellationToken cancellationToken = default)
    {
        var items = Uri.EscapeDataString(string.Join(",", itemCodes));

        return await GetReportAsync<VanManagementExtrasResponse>(
            $"api/van-sales/management-extras?fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}&items={items}",
            "product units and breakages",
            cancellationToken);
    }

    public async Task<(VanTruckDayEntry? Entry, string? Error)> SaveTruckDayEntryAsync(
        int routeId, DateTime tradingDate, VanTruckDayEntryInput entry)
    {
        try
        {
            var payload = new
            {
                areaName = entry.AreaName,
                fuelLitres = entry.FuelLitres,
                accountSales = entry.AccountSales,
                notes = entry.Notes
            };

            var response = await httpClient.PutAsJsonAsync(
                $"api/van-sales/truck-days/{routeId}/{tradingDate:yyyy-MM-dd}", payload);

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<VanTruckDayEntry>(), null);
            }

            // A refused figure is something a person can correct, so the server's own words are shown.
            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Saving the truck day entry for route {RouteId} on {TradingDate:yyyy-MM-dd} failed with {Status}: {Detail}",
                routeId, tradingDate, (int)response.StatusCode, problem);

            return (null, problem);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error saving the truck day entry for route {RouteId}", routeId);
            return (null, $"The figures could not be saved: {ex.Message}");
        }
    }

    public async Task<ReportResult<VanMonthTargets>> GetMonthTargetsAsync(DateTime month, CancellationToken cancellationToken = default) =>
        await GetReportAsync<VanMonthTargets>(
            $"api/van-sales/targets?month={month:yyyy-MM-01}",
            "sales targets",
            cancellationToken);

    public async Task<(VanMonthTargets? Targets, string? Error)> SaveMonthTargetsAsync(
        DateTime month, IReadOnlyList<VanRouteMonthTargetInput> targets)
    {
        try
        {
            var response = await httpClient.PutAsJsonAsync(
                $"api/van-sales/targets/{month:yyyy-MM-01}",
                new { targets = targets.Select(target => new { routeId = target.RouteId, salesTarget = target.SalesTarget }) });

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<VanMonthTargets>(), null);
            }

            // A refused figure is something a person can correct, so the server's own words are shown.
            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Saving the van sales targets for {Month:yyyy-MM} failed with {Status}: {Detail}",
                month, (int)response.StatusCode, problem);

            return (null, problem);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error saving the van sales targets for {Month:yyyy-MM}", month);
            return (null, $"The targets could not be saved: {ex.Message}");
        }
    }

    public async Task<string?> CorrectRouteDayMileageAsync(int vanRouteDayId, MileageCorrectionInput correction)
    {
        try
        {
            var payload = new
            {
                startingMileage = correction.StartingMileage,
                closingMileage = correction.ClosingMileage,
                expectedStartingMileage = correction.ExpectedStartingMileage,
                expectedClosingMileage = correction.ExpectedClosingMileage,
                reason = correction.Reason
            };

            var response = await httpClient.PutAsJsonAsync($"api/van-sales/route-days/{vanRouteDayId}/mileage", payload);

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            // A refused reading is something the Admin can put right, so the server's own words are shown.
            var problem = response.StatusCode == System.Net.HttpStatusCode.Forbidden
                ? "Only an Admin can correct mileage."
                : await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Correcting the mileage on van day {VanRouteDayId} failed with {Status}: {Detail}",
                vanRouteDayId, (int)response.StatusCode, problem);

            return problem;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error correcting the mileage on van day {VanRouteDayId}", vanRouteDayId);
            return $"The readings could not be saved: {ex.Message}";
        }
    }

    /// <summary>Reads one report, or the reason it could not be read. See <see cref="ReportReader"/>.</summary>
    private Task<ReportResult<T>> GetReportAsync<T>(string url, string what, CancellationToken cancellationToken)
        where T : class =>
        ReportReader.GetAsync<T>(httpClient, logger, url, what, cancellationToken);

    private static async Task<string> ReadProblemDetailAsync(HttpResponseMessage response)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemShape>();

            if (!string.IsNullOrWhiteSpace(problem?.Detail))
            {
                return problem.Detail;
            }

            return string.IsNullOrWhiteSpace(problem?.Title)
                ? $"The server refused the change ({(int)response.StatusCode})."
                : problem.Title;
        }
        catch
        {
            return $"The server refused the change ({(int)response.StatusCode}).";
        }
    }

    public async Task<List<RouteStopDto>> GetRouteStopsAsync(int? routeId = null, bool includeInactive = false)
    {
        try
        {
            var url = $"api/van-sales/route-stops?includeInactive={includeInactive.ToString().ToLowerInvariant()}";

            if (routeId is { } id)
            {
                url += $"&routeId={id}";
            }

            return await httpClient.GetFromJsonAsync<List<RouteStopDto>>(url) ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching route stops");
            return [];
        }
    }

    public async Task<(RouteStopDto? Stop, string? Error)> SaveRouteStopAsync(RouteStopDto stop)
    {
        try
        {
            var payload = new
            {
                routeId = stop.RouteId,
                name = stop.Name,
                dayOfWeek = stop.DayOfWeek,
                weekNumber = stop.WeekNumber,
                alternateSet = stop.AlternateSet,
                // Sequence is sent only when the caller has a position in mind. Null lets the server
                // append to the day, which is what adding a stop from the page means; sending 0 would
                // put every new stop ahead of the first one instead.
                sequence = stop.Sequence > 0 ? stop.Sequence : (int?)null,
                isActive = stop.IsActive
            };

            var response = stop.Id > 0
                ? await httpClient.PutAsJsonAsync($"api/van-sales/route-stops/{stop.Id}", payload)
                : await httpClient.PostAsJsonAsync("api/van-sales/route-stops", payload);

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<RouteStopDto>(), null);
            }

            // Surfaced rather than swallowed, for the reason SaveRouteAsync gives: the server refuses
            // for reasons a person can act on — the same area twice on one day — and a failed save
            // must never look like success.
            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Saving route stop {Name} failed with {Status}: {Detail}",
                stop.Name, (int)response.StatusCode, problem);

            return (null, problem);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error saving route stop {Name}", stop.Name);
            return (null, $"The stop could not be saved: {ex.Message}");
        }
    }

    public async Task<string?> DeleteRouteAsync(int id)
    {
        try
        {
            var response = await httpClient.DeleteAsync($"api/van-sales/routes/{id}");

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Deleting route {Id} failed with {Status}: {Detail}",
                id, (int)response.StatusCode, problem);

            return problem;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting route {Id}", id);
            return $"The route could not be deleted: {ex.Message}";
        }
    }

    public async Task<string?> DeleteRouteStopAsync(int id)
    {
        try
        {
            var response = await httpClient.DeleteAsync($"api/van-sales/route-stops/{id}");

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Dropping route stop {Id} failed with {Status}: {Detail}",
                id, (int)response.StatusCode, problem);

            return problem;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error dropping route stop {Id}", id);
            return $"The stop could not be dropped: {ex.Message}";
        }
    }

    public async Task<string?> ReorderRouteStopsAsync(
        int routeId,
        DayOfWeek? dayOfWeek,
        int? weekNumber,
        int alternateSet,
        IReadOnlyList<int> stopIds)
    {
        try
        {
            var payload = new
            {
                routeId,
                stopIds,
                dayOfWeek,
                weekNumber,
                alternateSet
            };

            var response = await httpClient.PostAsJsonAsync("api/van-sales/route-stops/reorder", payload);

            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            // The refusal a reader can act on here is the stale one — somebody else changed the plan
            // while this page was open — and its whole value is in being read, so it is surfaced
            // rather than swallowed into a silent no-op that leaves the order looking changed.
            var problem = await ReadProblemDetailAsync(response);

            logger.LogWarning(
                "Reordering the stops on route {RouteId} failed with {Status}: {Detail}",
                routeId, (int)response.StatusCode, problem);

            return problem;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reordering the stops on route {RouteId}", routeId);
            return $"The order could not be saved: {ex.Message}";
        }
    }

    /// <summary>Just enough of RFC 7807 to show the caller why. Mirrored by hand, like the rest.</summary>
    private sealed class ProblemShape
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }
}
