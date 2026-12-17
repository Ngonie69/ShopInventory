using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.Features.RepBudgets;
using ShopInventory.Features.RepBudgets.Commands.ReadRepBudgetWorkbook;
using ShopInventory.Features.RepBudgets.Commands.SaveRepBudgetChain;
using ShopInventory.Features.RepBudgets.Commands.SendRepBudgetEmail;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetReport;
using ShopInventory.Features.RepBudgets.Queries.GetRepBudgetSetup;
using ShopInventory.Services;

namespace ShopInventory.Controllers;

/// <summary>
/// The sales rep budgets: each key-account store against its month's budget, from SAP's invoices less credit
/// notes, chain by chain and rep by rep — the budgets themselves, read from the budget workbooks or set by
/// hand, and the daily email that carries them.
/// </summary>
/// <remarks>
/// A rep reads only the chains they own. Admins and managers read every rep. Setting the budgets and the
/// email schedule is the admins' alone, as on the sales tracker: a manager reads the business and changes
/// nothing. The roles are written out on each action because scripts/check_api_write_gates.py reads them
/// as literals.
/// </remarks>
[Route("api/rep-budgets")]
[Authorize(Roles = "Admin,Manager,SalesRep,Sales")]
[Produces("application/json")]
public sealed class RepBudgetsController(ISender mediator, IRepBudgetSales sales, ILogger<RepBudgetsController> logger) : ApiControllerBase
{
    /// <summary>The report for the month to <paramref name="date"/>; yesterday when no date is given. A rep gets their own chains.</summary>
    [HttpGet("report")]
    [ProducesResponseType(typeof(RepBudgetReport), StatusCodes.Status200OK)]
    public async Task<IActionResult> Report([FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(date, cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>The report as the workbook the email attaches.</summary>
    [HttpGet("report/workbook")]
    [Produces(RepBudgetWorkbook.ContentType)]
    public async Task<IActionResult> Workbook([FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var result = await ReadAsync(date, cancellationToken);
        return result.Match(
            report => File(RepBudgetWorkbook.Build(report), RepBudgetWorkbook.ContentType, RepBudgetWorkbook.FileName(report)),
            Problem);
    }

    /// <summary>Every chain, its stores and their budgets for the month, with the users who can own a chain.</summary>
    [HttpGet("setup")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(RepBudgetSetup), StatusCodes.Status200OK)]
    public async Task<IActionResult> Setup([FromQuery] DateTime? month, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetRepBudgetSetupQuery(month ?? Today()), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Creates or changes a chain, and replaces its stores and its budgets for the month.</summary>
    [HttpPut("chains")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(RepBudgetSetup), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveChain([FromBody] SaveRepBudgetChainRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SaveRepBudgetChainCommand(
                request.ChainId,
                request.Name ?? string.Empty,
                request.RepUserId,
                request.SortOrder,
                request.IsActive ?? true,
                request.Month,
                request.Stores ?? [],
                User.Identity?.Name),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Reads a month's store budgets out of a budget workbook and matches its stores; saves nothing.</summary>
    [HttpPost("workbook")]
    [Authorize(Roles = "Admin")]
    [RequestSizeLimit(8 * 1024 * 1024)]
    [ProducesResponseType(typeof(RepBudgetWorkbookImport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReadWorkbook([FromBody] ReadRepBudgetWorkbookRequest request, CancellationToken cancellationToken)
    {
        byte[] content;
        try
        {
            content = Convert.FromBase64String(request.ContentBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            return Problem([Common.Errors.Errors.RepBudgets.WorkbookUnreadable]);
        }

        var result = await mediator.Send(new ReadRepBudgetWorkbookCommand(content, request.Month, request.ChainId), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Every SAP customer's code and name, for matching a store to its account.</summary>
    [HttpGet("customers")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(IReadOnlyList<RepBudgetCustomer>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Customers(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await sales.CustomersAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Rep budget customer list could not be read from SAP");
            return Problem([Common.Errors.Errors.RepBudgets.SapFailed(ex.Message)]);
        }
    }

    /// <summary>Whether the daily email is on, who gets it, and the day it last went out for.</summary>
    [HttpGet("email-schedule")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(RepBudgetEmailSchedule), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetEmailSchedule(CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetRepBudgetEmailScheduleQuery(), cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Switches the daily email and saves who gets it.</summary>
    [HttpPut("email-schedule")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(RepBudgetEmailSchedule), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateEmailSchedule([FromBody] UpdateRepBudgetEmailScheduleRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new UpdateRepBudgetEmailScheduleCommand(User.Identity?.Name, request.Enabled, request.SendToReps, request.Recipients ?? []),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>Emails the report now, to a day (yesterday by default): to the addresses given, or as the schedule sends it.</summary>
    [HttpPost("email")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(RepBudgetEmailResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SendEmail([FromBody] SendRepBudgetEmailRequest request, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new SendRepBudgetEmailCommand(Scheduled: false, request.AsOf, request.Recipients, User.Identity?.Name),
            cancellationToken);
        return result.Match(Ok, Problem);
    }

    /// <summary>The management copy of the email as it would be sent, as HTML, without sending it.</summary>
    [HttpGet("email-preview")]
    [Authorize(Roles = "Admin")]
    [Produces("text/html")]
    public async Task<IActionResult> EmailPreview([FromQuery] DateTime? date, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetRepBudgetReportQuery(date?.Date ?? Yesterday()), cancellationToken);
        return result.Match(
            report => Content(RepBudgetEmailBody.Build(report, "All reps", AuditService.ToCAT(report.GeneratedAtUtc)), "text/html"),
            Problem);
    }

    /// <summary>The report to the day asked for, cut to the caller's own chains unless they are an Admin or a Manager.</summary>
    private async Task<ErrorOr<RepBudgetReport>> ReadAsync(DateTime? date, CancellationToken cancellationToken)
    {
        var day = date?.Date ?? Yesterday();
        if (day > Today())
        {
            return Common.Errors.Errors.RepBudgets.FutureDay;
        }

        var everyone = User.IsInRole("Admin") || User.IsInRole("Manager");
        Guid? only = everyone ? null : UserClaimReader.GetUserId(User) ?? Guid.Empty;
        return await mediator.Send(new GetRepBudgetReportQuery(day, only), cancellationToken);
    }

    private static DateTime Today() => AuditService.ToCAT(DateTime.UtcNow).Date;

    private static DateTime Yesterday() => Today().AddDays(-1);
}
