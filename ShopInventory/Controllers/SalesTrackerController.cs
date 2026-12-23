using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.Features.SalesTracker;
using ShopInventory.Features.SalesTracker.Commands.SaveCounterMonthTargets;
using ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;
using ShopInventory.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;
using ShopInventory.Features.SalesTracker.Queries.GetCounterMonthTargets;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTracker;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Services;

namespace ShopInventory.Controllers;

/// <summary>
/// The shop and vending sales tracker: each shop and vending centre against its month's target, day by
/// day and cumulatively, with vendor productivity and the new Shamiso flavours — and the daily and final
/// monthly emails that carry it.
/// </summary>
[Route("api/sales-tracker")]
[Authorize(Roles = "Admin")]
[Produces("application/json")]
public sealed class SalesTrackerController(ISender mediator) : ApiControllerBase
{
    /// <summary>The tracker for the month to <paramref name="date"/>; yesterday when no date is given.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(SalesTrackerReport), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get([FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetSalesTrackerQuery(date?.Date ?? Yesterday()), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>The tracker as the workbook the email attaches.</summary>
    [HttpGet("workbook")]
    [Produces(SalesTrackerWorkbook.ContentType)]
    public async Task<IActionResult> Workbook([FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetSalesTrackerQuery(date?.Date ?? Yesterday()), cancellationToken);
        return result.Match(
            tracker => File(SalesTrackerWorkbook.Build(tracker), SalesTrackerWorkbook.ContentType, SalesTrackerWorkbook.FileName(tracker)),
            Problem);
    }

    /// <summary>The email exactly as it would be sent, as HTML, without sending it.</summary>
    [HttpGet("email-preview")]
    [Produces("text/html")]
    public async Task<IActionResult> EmailPreview([FromQuery] string? cadence, [FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var kind = cadence?.Trim().ToLowerInvariant() ?? SalesTrackerEmailCadence.Daily;
        if (!SalesTrackerEmailCadence.IsKnown(kind))
        {
            return Problem([Common.Errors.Errors.SalesTracker.UnknownCadence(kind)]);
        }

        var asOf = SalesTrackerEmailCadence.AsOf(kind, date, Today());
        var result = await mediator.Send(new GetSalesTrackerQuery(asOf), cancellationToken);
        return result.Match(
            tracker => Content(
                SalesTrackerEmailBody.Build(tracker, SalesTrackerEmailCadence.Title(kind, tracker.IsFinal), AuditService.ToCAT(tracker.GeneratedAtUtc)),
                "text/html"),
            Problem);
    }

    /// <summary>A month's targets, with every shop and vending centre that could be given one.</summary>
    [HttpGet("targets")]
    [ProducesResponseType(typeof(CounterMonthTargets), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTargets([FromQuery] DateTime? month, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetCounterMonthTargetsQuery(month ?? Today()), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Replaces a month's targets: each outlet listed is set, any other the month had is cleared.</summary>
    [HttpPut("targets")]
    [ProducesResponseType(typeof(CounterMonthTargets), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveTargets([FromBody] SaveCounterMonthTargetsRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveCounterMonthTargetsCommand(request.Month, request.Targets ?? [], UserClaimReader.GetUserId(User), request.ProductLineUnits),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Whether the daily and monthly emails are on, who gets them, and what they last sent.</summary>
    [HttpGet("email-schedule")]
    [ProducesResponseType(typeof(SalesTrackerEmailSchedule), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetEmailSchedule(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetSalesTrackerEmailScheduleQuery(), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Switches the daily and monthly emails and saves who gets them.</summary>
    [HttpPut("email-schedule")]
    [ProducesResponseType(typeof(SalesTrackerEmailSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateEmailSchedule([FromBody] UpdateSalesTrackerEmailScheduleRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new UpdateSalesTrackerEmailScheduleCommand(User.Identity?.Name, request.DailyEnabled, request.MonthlyEnabled, request.Recipients ?? [], request.Cc, request.Bcc),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Emails the tracker now: daily for a day (today so far by default), or monthly for a month (last month by default).</summary>
    [HttpPost("email")]
    [ProducesResponseType(typeof(SalesTrackerEmailResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SendEmail([FromBody] SendSalesTrackerEmailRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SendSalesTrackerEmailCommand(
                request.Cadence?.Trim().ToLowerInvariant() ?? SalesTrackerEmailCadence.Daily,
                Scheduled: false,
                request.AsOf,
                request.Recipients,
                User.Identity?.Name),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    private static DateTime Today() => AuditService.ToCAT(DateTime.UtcNow).Date;

    private static DateTime Yesterday() => Today().AddDays(-1);
}
