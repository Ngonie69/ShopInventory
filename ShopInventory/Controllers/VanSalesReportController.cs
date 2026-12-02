using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Authentication;
using ShopInventory.Common.Security;
using ShopInventory.Features.VanSalesReports.Commands.CorrectVanRouteDayMileage;
using ShopInventory.Features.VanSalesReports.Commands.DeleteRoute;
using ShopInventory.Features.VanSalesReports.Commands.DeleteRouteStop;
using ShopInventory.Features.VanSalesReports.Commands.ReorderRouteStops;
using ShopInventory.Features.VanSalesReports.Commands.SaveRoute;
using ShopInventory.Features.VanSalesReports.Commands.SaveRouteStop;
using ShopInventory.Features.VanSalesReports.Commands.SaveVanMonthTargets;
using ShopInventory.Features.VanSalesReports.Commands.SaveVanTruckDayEntry;
using ShopInventory.Features.VanSalesReports.Queries.GetDepartureComplianceReport;
using ShopInventory.Features.VanSalesReports.Queries.GetRouteStops;
using ShopInventory.Features.VanSalesReports.Queries.GetRoutes;
using ShopInventory.Features.VanSalesReports.Commands.LinkVehicleBusinessPartner;
using ShopInventory.Features.VanSalesReports.Queries.GetFleetAudit;
using ShopInventory.Features.VanSalesReports.Queries.GetTelematicsVehicles;
using ShopInventory.Features.VanSalesReports.Queries.GetVanDailyTruckReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanManagementExtras;
using ShopInventory.Features.VanSalesReports.Queries.GetVanMonthTargets;
using ShopInventory.Features.VanSalesReports.Queries.GetVanReplenishmentReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanSalesCoverageReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanStockReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanSalesPerformanceReport;
using ShopInventory.Features.VanSalesReports.Queries.GetAdrPerformanceReport;
using ShopInventory.Features.VanSalesReports.Queries.GetOrderConversionReport;
using ShopInventory.Features.VanSalesReports.Queries.GetVanSalesAnalysis;
using ShopInventory.Features.DesktopIntegration.Queries.GetDesktopSalesAnalysis;
using ShopInventory.Models;
using ShopInventory.Services;
using ShopInventory.Features.VanSalesReports;

namespace ShopInventory.Controllers;

/// <summary>
/// Reporting over the vans, for the portal.
///
/// Separate from <c>VanSalesCompatibilityController</c> on purpose: that one exists to speak the
/// handset's legacy dialect, envelopes and snake_case and all, and is not free to change. This is a
/// plain API for the web app and should stay one.
/// </summary>
[ServiceFilter(typeof(VanSalesPortalReadAuditFilter))]
[Route("api/van-sales")]
[Authorize(Policy = "ApiAccess")]
[Produces("application/json")]
public class VanSalesReportController(IMediator mediator) : ApiControllerBase
{
    /// <summary>
    /// The departure compliance report: a row per rep per trading day, with CCR, PCR, AOV, the
    /// takings by tender and the day's mileage.
    /// </summary>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 30 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="userId">One rep, or every rep when omitted.</param>
    /// <param name="routeCode">
    /// One route. Days with no departure record are excluded when this is set, because nothing on a
    /// loose visit says which route it belonged to.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("compliance-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(DepartureComplianceReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetComplianceReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? routeCode = null,
        CancellationToken cancellationToken = default)
    {
        // Dates here are CAT trading days, not instants, so they are taken as given rather than
        // normalised to UTC the way the timesheet endpoints do it — the handler converts once, where
        // it knows which of the three tables needs which conversion.
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetDepartureComplianceReportQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                userId,
                routeCode),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The van sales performance report: what sold over a period, cut by territory and route, by rep,
    /// by item, and over time, with the price actually achieved per item and the shape of the drops.
    /// </summary>
    /// <remarks>
    /// Reads the same fact stream the compliance report does, so the two agree by construction on a
    /// period's gross takings and its productive calls.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 30 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="userId">One rep, or every rep when omitted.</param>
    /// <param name="routeCode">
    /// One route. Sales whose rep opened no departure record are excluded when this is set, for the
    /// same reason the compliance report excludes them — nothing on such a sale says it belonged here.
    /// </param>
    /// <param name="topItems">How many items to rank. Zero or less returns all of them.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("performance-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanSalesPerformanceReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetPerformanceReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? routeCode = null,
        [FromQuery] int topItems = 50,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetVanSalesPerformanceReportQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                userId,
                routeCode,
                topItems),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// How much of what the van sales reps and the ADRs ordered became actual van sales, by value and by
    /// product, split by who raised each order, with a projection and the areas to look at.
    /// </summary>
    /// <param name="fromDate">First CAT trading day an order was captured on, inclusive. Defaults to 30 days ago.</param>
    /// <param name="toDate">Last CAT trading day, inclusive. Defaults to today.</param>
    /// <param name="role">"Sales" or "ADR" narrows the orders to that raiser; omitted, both.</param>
    /// <param name="userId">Narrows the orders to one rep or ADR.</param>
    /// <param name="compare">Also measure the period before, for the deltas. On by default.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("order-conversion-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(OrderConversionReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetOrderConversionReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? role = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] bool compare = true,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetOrderConversionReportQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                role,
                userId,
                compare),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Each ADR's sales orders and van sales over a period, and the ADRs' share of every van's.
    /// </summary>
    /// <param name="fromDate">First CAT trading day, inclusive. Defaults to 30 days ago.</param>
    /// <param name="toDate">Last CAT trading day, inclusive. Defaults to today.</param>
    /// <param name="userId">
    /// Narrows the rows to one ADR and adds their shops, items and orders; the shares stay measured
    /// against every van.
    /// </param>
    /// <param name="topItems">How many of the one ADR's items to rank. Zero or less returns all of them.</param>
    /// <param name="compare">
    /// Also measure the period before, for the deltas beside each figure. On by default.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("adr-performance-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(AdrPerformanceReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetAdrPerformanceReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] int topItems = 25,
        [FromQuery] bool compare = true,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetAdrPerformanceReportQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                userId,
                topItems,
                compare),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The sales breakdown for the vans: takings by payment method, day, hour, van, customer, channel,
    /// rep and item, in the desktop sales analysis's shape.
    /// </summary>
    /// <remarks>
    /// Reads both tables a van sale lands in — offline uploads and online invoices — which the desktop
    /// analysis cannot, since an online van sale leaves no desktop sale.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 29 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="warehouseCode">One van's warehouse, or every van when omitted.</param>
    /// <param name="paymentMethod">One tender by its reporting name; "Not recorded" for sales that named none.</param>
    /// <param name="includeMargin">Adds SAP's booked gross profit to every item, which reads SAP.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("sales-analysis")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(DesktopSalesAnalysisResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetSalesAnalysis(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? warehouseCode = null,
        [FromQuery] string? paymentMethod = null,
        [FromQuery] bool includeMargin = false,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetVanSalesAnalysisQuery(
                fromDate?.Date ?? today.AddDays(-29),
                toDate?.Date ?? today,
                warehouseCode,
                paymentMethod,
                includeMargin),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The van sales coverage report: who the vans are reaching and who they are losing — the rate
    /// trends, the shops on the books that were not reached, outlet churn, the win-back register,
    /// route concentration and how the location record is holding up.
    /// </summary>
    /// <remarks>
    /// Reads further back than the period it reports on: the base's opening state needs a full lapse
    /// window behind it, and telling a genuinely new outlet from a returning one needs an unbounded
    /// look at when each shop first bought. Both are local reads.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 90 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="userId">One rep, or every rep when omitted.</param>
    /// <param name="routeCode">One route. Sales with no departure record are excluded when set.</param>
    /// <param name="lapseDays">
    /// How long a shop may go without buying before it counts as lapsed. Deliberately not the
    /// route-customer pages' dormancy threshold, which answers a narrower question about one shop.
    /// </param>
    /// <param name="granularity">How the churn and rate series are bucketed: Week or Month.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("coverage-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanSalesCoverageReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetCoverageReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? routeCode = null,
        [FromQuery] int lapseDays = 90,
        [FromQuery] VanSalesCoverageGranularity granularity = VanSalesCoverageGranularity.Month,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetVanSalesCoverageReportQuery(
                fromDate?.Date ?? today.AddDays(-90),
                toDate?.Date ?? today,
                userId,
                routeCode,
                lapseDays,
                granularity),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The van replenishment report: how well the depots are keeping the vans stocked, and which
    /// restock requests are stuck.
    /// </summary>
    /// <remarks>
    /// Reads the pending-transfer table rather than the daily stock snapshot. Snapshots are a
    /// desktop-app feature that van sales never write to, and the job that fills them is off by
    /// default — a report built on them would silently report nothing.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 30 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="vanWarehouseCode">One van's warehouse, or every van when omitted.</param>
    /// <param name="depotWarehouseCode">One depot's requests and vans, or every depot when omitted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("replenishment-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanReplenishmentReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetReplenishmentReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? vanWarehouseCode = null,
        [FromQuery] string? depotWarehouseCode = null,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetVanReplenishmentReportQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                vanWarehouseCode,
                depotWarehouseCode),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The van stock report: what each van was loaded with, what sold off it, what the next morning
    /// found, which lines are riding the round without selling, and what is about to expire.
    /// </summary>
    /// <remarks>
    /// Built on the morning stock snapshot, whose running quantity no van sales path maintains — so
    /// the load comes from the snapshot and what sold comes from the sales themselves. Reconciliation
    /// is morning to morning and is only computed across consecutive snapshots; a missing day is
    /// reported as a break rather than bridged.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 14 days back.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="vanWarehouseCode">One van's warehouse, or every van when omitted.</param>
    /// <param name="deadStockDays">Days carried without a sale before a line counts as dead.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("stock-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanStockReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetStockReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? vanWarehouseCode = null,
        [FromQuery] int deadStockDays = 14,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetVanStockReportQuery(
                fromDate?.Date ?? today.AddDays(-14),
                toDate?.Date ?? today,
                vanWarehouseCode,
                deadStockDays),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>The selling routes, for the report's filter and for assigning a van to one.</summary>
    /// <remarks>
    /// Route names are reference data, not attendance, and this endpoint has two unrelated callers:
    /// the compliance report's filter, and the user editor, where assigning a rep to a route is part
    /// of editing the user. Gating it on van attendance alone would have emptied the editor's route
    /// picker for everyone who administers users without overseeing vans — and silently, because the
    /// portal service swallows the failure and returns an empty list. Any one of these is enough.
    /// </remarks>
    /// <param name="includeInactive">Bring back retired routes too; they still head historical days.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("routes")]
    [RequirePermission(
        Permission.ViewVanSalesAttendance,
        Permission.ViewUsers,
        Permission.CreateMerchandiserAccounts)]
    [ProducesResponseType(typeof(List<RouteDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRoutes(
        [FromQuery] bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(new GetRoutesQuery(includeInactive), cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The vehicles the telematics provider knows about, for assigning one to a route.
    /// </summary>
    /// <remarks>
    /// Gated like the route writes rather than like the reports, because the only thing this
    /// feeds is the registration picker on the route editor. It carries no positions and no
    /// movements — only which vehicles exist and what each tracker can measure.
    /// </remarks>
    /// <param name="includeRetired">
    /// Bring back vehicles that have left the fleet. A route still naming one needs this, or the
    /// picker cannot show what the route is currently set to.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("telematics/vehicles")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(TelematicsVehiclesResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTelematicsVehicles(
        [FromQuery] bool includeRetired = false,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetTelematicsVehiclesQuery(includeRetired), cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// The fleet over a period: one row per vehicle, each carrying its own days.
    /// </summary>
    /// <remarks>
    /// The compliance report asks how each rep did; this asks what each truck did. Gated on van
    /// sales attendance like the other reports rather than on the route writes, because reading
    /// it changes nothing.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to 30 days ago.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to today.</param>
    /// <param name="registration">One vehicle; the whole fleet when omitted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("fleet-audit")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(FleetAuditResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFleetAudit(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? registration = null,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;

        var result = await mediator.Send(
            new GetFleetAuditQuery(
                fromDate?.Date ?? today.AddDays(-30),
                toDate?.Date ?? today,
                registration),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Links a vehicle to the van sales business partner whose takings it carries, or clears the
    /// link when the code is omitted.
    /// </summary>
    /// <remarks>
    /// A write, so gated like the route writes rather than like the reports. The code is checked
    /// against the canonical van account list — linking a truck to an ordinary customer would
    /// report that customer's whole trade as this van's takings.
    /// </remarks>
    /// <param name="registration">The vehicle's registration, in any spelling.</param>
    /// <param name="request">The van account code and its name, or an empty code to unlink.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("fleet/{registration}/business-partner")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(TelematicsVehicleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> LinkVehicleBusinessPartner(
        string registration,
        [FromBody] LinkVehicleBusinessPartnerRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new LinkVehicleBusinessPartnerCommand(
                registration, request.BusinessPartnerCode, request.BusinessPartnerName),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>Creates a route.</summary>
    /// <param name="request">The route's code, name, territory and truck.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// Every route and stop write takes users.edit or vansales.routes.manage. users.edit is what they
    /// borrowed first, because routes were edited beside users; the narrow permission lets a manager
    /// run the routes without also being able to edit every user account.
    /// </remarks>
    [HttpPost("routes")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(RouteDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateRoute(
        [FromBody] SaveRouteRequest request,
        CancellationToken cancellationToken)
    {
        return await SaveAsync(null, request, cancellationToken);
    }

    /// <summary>Updates a route.</summary>
    /// <param name="id">The route to update.</param>
    /// <param name="request">The route's code, name, territory and truck.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("routes/{id:int}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(RouteDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateRoute(
        int id,
        [FromBody] SaveRouteRequest request,
        CancellationToken cancellationToken)
    {
        return await SaveAsync(id, request, cancellationToken);
    }

    /// <summary>
    /// Deletes a route. The row is kept, out of every list, so its trading days stay linked and the
    /// seeder does not put it back; its code is free for reuse. Refused while vans are on it.
    /// </summary>
    /// <param name="id">The route to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpDelete("routes/{id:int}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRoute(
        int id,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new DeleteRouteCommand(id, UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match<IActionResult>(
            _ => NoContent(),
            errors => Problem(errors));
    }

    /// <summary>
    /// The areas the routes work — the published schedule, a row per stop.
    /// </summary>
    /// <remarks>
    /// Gated the same way as <see cref="GetRoutes"/> and for the same reason: this is reference data
    /// with more than one unrelated caller, and gating it on van attendance alone would empty the
    /// schedule for everyone who administers routes without overseeing vans, silently.
    /// </remarks>
    /// <param name="routeId">One route, or every route when omitted.</param>
    /// <param name="includeInactive">Bring back stops dropped from the plan too.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("route-stops")]
    [RequirePermission(
        Permission.ViewVanSalesAttendance,
        Permission.ViewUsers,
        Permission.CreateMerchandiserAccounts)]
    [ProducesResponseType(typeof(List<RouteStopDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRouteStops(
        [FromQuery] int? routeId = null,
        [FromQuery] bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetRouteStopsQuery(routeId, includeInactive),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>Adds an area to a route's plan.</summary>
    /// <param name="request">The route, the area, and when it is worked.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("route-stops")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(RouteStopDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateRouteStop(
        [FromBody] SaveRouteStopRequest request,
        CancellationToken cancellationToken)
    {
        return await SaveStopAsync(null, request, cancellationToken);
    }

    /// <summary>Edits an area on a route's plan.</summary>
    /// <param name="id">The stop to update.</param>
    /// <param name="request">The route, the area, and when it is worked.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("route-stops/{id:int}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(RouteStopDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateRouteStop(
        int id,
        [FromBody] SaveRouteStopRequest request,
        CancellationToken cancellationToken)
    {
        return await SaveStopAsync(id, request, cancellationToken);
    }

    /// <summary>Puts one weekday's — or one cycle week's — stops into the order the van works them.</summary>
    /// <param name="request">The heading, and its stops in their new order.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("route-stops/reorder")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(List<RouteStopDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReorderRouteStops(
        [FromBody] ReorderRouteStopsRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new ReorderRouteStopsCommand(
                request.RouteId,
                request.DayOfWeek,
                request.WeekNumber,
                request.AlternateSet,
                request.StopIds ?? [],
                UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>Drops an area from a route's plan. The row is kept and deactivated.</summary>
    /// <param name="id">The stop to drop.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpDelete("route-stops/{id:int}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteRouteStop(
        int id,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new DeleteRouteStopCommand(id, UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match<IActionResult>(
            _ => NoContent(),
            errors => Problem(errors));
    }

    /// <summary>
    /// The daily truck report: a row per route per day, and each route's period against its target.
    /// </summary>
    /// <remarks>
    /// What the office's daily workbook held, read from the handsets, the invoices and the office's
    /// own entries. Sales are US dollars and include VAT, unless <paramref name="beforeVat"/> asks for
    /// every amount before it. A live route has a row for every working day so far, traded or not, so
    /// a truck that reported nothing shows as that rather than as a gap.
    /// </remarks>
    /// <param name="fromDate">Inclusive CAT trading day. Defaults to the first of this month.</param>
    /// <param name="toDate">Inclusive CAT trading day. Defaults to the last of this month.</param>
    /// <param name="beforeVat">
    /// Every amount before VAT, as the management report counts: each sale less its own VAT, and the
    /// targets and account sales taken back at the standard rate. The response says so in <c>amountsBeforeVat</c>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("truck-report")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanDailyTruckReportResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetDailyTruckReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] bool beforeVat = false,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var result = await mediator.Send(
            new GetVanDailyTruckReportQuery(
                fromDate ?? monthStart,
                toDate ?? monthStart.AddMonths(1).AddDays(-1),
                beforeVat),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// What the management report needs beyond the truck report: a chosen set of products sold per
    /// truck per day, and the market breakages each truck brought back.
    /// </summary>
    /// <param name="fromDate">First trading day, CAT, inclusive. Defaults to the first of this month.</param>
    /// <param name="toDate">Last trading day, CAT, inclusive. Defaults to the last of this month.</param>
    /// <param name="items">Comma-separated item codes to count; none counts nothing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("management-extras")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanManagementExtrasResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetManagementExtras(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? items = null,
        CancellationToken cancellationToken = default)
    {
        var today = AuditService.ToCAT(DateTime.UtcNow).Date;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var result = await mediator.Send(
            new GetVanManagementExtrasQuery(
                fromDate ?? monthStart,
                toDate ?? monthStart.AddMonths(1).AddDays(-1),
                (items ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Records what the office knows about a truck's day: fuel issued, account sales and the area worked.
    /// </summary>
    /// <remarks>
    /// One entry per route per trading day, written over in place. Every field is taken as given, so a
    /// blank clears it, and saving all of them blank removes the entry. Gated like the route writes:
    /// these are the office's figures and the people who keep the routes keep them.
    /// </remarks>
    /// <param name="routeId">The route whose truck the day belongs to.</param>
    /// <param name="tradingDate">The CAT trading day, <c>yyyy-MM-dd</c>. Not in the future.</param>
    /// <param name="request">The figures.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("truck-days/{routeId:int}/{tradingDate:datetime}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(VanTruckDayEntryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveTruckDayEntry(
        int routeId,
        DateTime tradingDate,
        [FromBody] SaveVanTruckDayEntryRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveVanTruckDayEntryCommand(
                routeId,
                tradingDate,
                request.AreaName,
                request.FuelLitres,
                request.AccountSales,
                request.Notes,
                UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Every truck's sales target for one month: the month's own target where the office set one, and
    /// the daily target times the month's working days, which stands in where it did not.
    /// </summary>
    /// <param name="month">Any day of the month, <c>yyyy-MM-dd</c>. Defaults to this month.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("targets")]
    [RequirePermission(Permission.ViewVanSalesAttendance)]
    [ProducesResponseType(typeof(VanMonthTargetsResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetMonthTargets(
        [FromQuery] DateTime? month = null,
        CancellationToken cancellationToken = default)
    {
        var result = await mediator.Send(
            new GetVanMonthTargetsQuery(month ?? AuditService.ToCAT(DateTime.UtcNow).Date),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Sets the trucks' sales targets for one month, VAT included. Each listed truck's figure is taken as
    /// given: a blank or zero clears it, and the month then falls back to the truck's daily target. Trucks
    /// not listed are left alone. Kept per month, so changing one month never changes another.
    /// </summary>
    /// <param name="month">Any day of the month, <c>yyyy-MM-dd</c>.</param>
    /// <param name="request">The targets.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("targets/{month:datetime}")]
    [RequirePermission(Permission.EditUsers, Permission.ManageVanSalesRoutes)]
    [ProducesResponseType(typeof(VanMonthTargetsResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveMonthTargets(
        DateTime month,
        [FromBody] SaveVanMonthTargetsRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveVanMonthTargetsCommand(
                month,
                request.Targets ?? [],
                UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    /// <summary>
    /// Corrects the odometer readings a rep typed on one trading day. Admin only.
    /// </summary>
    /// <remarks>
    /// The day is corrected in place, so every report and the handset read the new figures, and each
    /// correction is kept with its reason and the readings it replaced. Both readings are sent as they
    /// should stand (a null clears one), beside the readings the page showed: if the day no longer
    /// holds those, the save is refused with 409 rather than written over a reading the rep has since
    /// entered. The reading in cannot be set while the day is open, because End Day writes it.
    /// </remarks>
    /// <param name="id">The trading day: <c>VanRouteDayId</c> on the compliance report's rows.</param>
    /// <param name="request">The readings, the readings the page showed, and why.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPut("route-days/{id:int}/mileage")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(VanRouteDayMileageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CorrectRouteDayMileage(
        int id,
        [FromBody] CorrectRouteDayMileageRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new CorrectVanRouteDayMileageCommand(
                id,
                request.StartingMileage,
                request.ClosingMileage,
                request.ExpectedStartingMileage,
                request.ExpectedClosingMileage,
                request.Reason,
                UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    private async Task<IActionResult> SaveStopAsync(
        int? id,
        SaveRouteStopRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveRouteStopCommand(
                id,
                request.RouteId,
                request.Name,
                request.DayOfWeek,
                request.WeekNumber,
                request.AlternateSet,
                request.Sequence,
                request.IsActive,
                UserClaimReader.GetUserId(User)),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }

    private async Task<IActionResult> SaveAsync(
        int? id,
        SaveRouteRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveRouteCommand(
                id,
                request.Code,
                request.Name,
                request.Territory,
                request.TruckRegNo,
                request.TemperatureMinC,
                request.TemperatureMaxC,
                request.TemperatureProbeChannel,
                request.IsActive,
                UserClaimReader.GetUserId(User),
                request.DailySalesTarget),
            cancellationToken);

        return result.Match(
            value => Ok(value),
            errors => Problem(errors));
    }
}

/// <summary>
/// A planned stop as the portal submits it.
/// </summary>
/// <remarks>
/// <c>DayOfWeek</c> and <c>WeekNumber</c> are both optional and mean different things by their
/// absence: no weekday is an upcountry run that commits to a week rather than a morning, and no week
/// is a round that repeats every week. Null in both is a stop with no schedule yet, which is a
/// legitimate state and not an error.
/// </remarks>
public record SaveRouteStopRequest(
    int RouteId,
    string Name,
    DayOfWeek? DayOfWeek = null,
    int? WeekNumber = null,
    int AlternateSet = 0,
    int? Sequence = null,
    bool IsActive = true);

/// <summary>
/// One heading's stops in their new order, as the portal submits them.
/// </summary>
/// <remarks>
/// The heading is named the same way a stop names it — day, week and alternative set, with the same
/// meanings for null. <c>StopIds</c> must be exactly the stops that heading holds; a partial list is
/// refused rather than applied, because it comes from a page that has gone stale.
/// </remarks>
public record ReorderRouteStopsRequest(
    int RouteId,
    List<int> StopIds,
    DayOfWeek? DayOfWeek = null,
    int? WeekNumber = null,
    int AlternateSet = 0);

/// <summary>
/// The van account a vehicle carries, as the portal submits it. An empty code unlinks.
/// </summary>
public record LinkVehicleBusinessPartnerRequest(
    string? BusinessPartnerCode,
    string? BusinessPartnerName);

/// <summary>
/// The office's figures for a truck's day, as the portal submits them. A null clears that figure.
/// </summary>
public record SaveVanTruckDayEntryRequest(
    string? AreaName = null,
    decimal? FuelLitres = null,
    decimal? AccountSales = null,
    string? Notes = null);

/// <summary>
/// A trading day's corrected odometer readings, as the portal submits them. A null clears a reading;
/// the two expected readings are what the page showed, and must still be what the day holds.
/// </summary>
public record CorrectRouteDayMileageRequest(
    int? StartingMileage,
    int? ClosingMileage,
    int? ExpectedStartingMileage,
    int? ExpectedClosingMileage,
    string? Reason);

/// <summary>A month's targets as the portal submits them.</summary>
public record SaveVanMonthTargetsRequest(List<VanRouteMonthTargetInput>? Targets);

/// <summary>A route as the portal submits it. There is no delete: a route names historical days.</summary>
public record SaveRouteRequest(
    string Code,
    string Name,
    string? Territory,
    string? TruckRegNo,
    bool IsActive = true,
    decimal? TemperatureMinC = null,
    decimal? TemperatureMaxC = null,
    byte? TemperatureProbeChannel = null,
    decimal? DailySalesTarget = null);
