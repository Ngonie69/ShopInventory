using System.Net.Mail;
using ErrorOr;
using MediatR;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Features.SalesTracker.Queries.GetSalesTrackerEmailSchedule;
using ShopInventory.Models;
using ShopInventory.Services;

namespace ShopInventory.Features.SalesTracker.Commands.UpdateSalesTrackerEmailSchedule;

/// <summary>Switches the daily and monthly sales tracker emails and saves who gets them.</summary>
public sealed record UpdateSalesTrackerEmailScheduleCommand(
    string? Actor,
    bool DailyEnabled,
    bool MonthlyEnabled,
    List<string> Recipients
) : IRequest<ErrorOr<SalesTrackerEmailSchedule>>;

/// <summary>The body of <c>PUT api/sales-tracker/email-schedule</c>.</summary>
public sealed record UpdateSalesTrackerEmailScheduleRequest(bool DailyEnabled, bool MonthlyEnabled, List<string>? Recipients);

public sealed class UpdateSalesTrackerEmailScheduleHandler(
    ApplicationDbContext db,
    IAuditService auditService,
    ILogger<UpdateSalesTrackerEmailScheduleHandler> logger)
    : IRequestHandler<UpdateSalesTrackerEmailScheduleCommand, ErrorOr<SalesTrackerEmailSchedule>>
{
    public const int MaxRecipients = 25;

    public async Task<ErrorOr<SalesTrackerEmailSchedule>> Handle(UpdateSalesTrackerEmailScheduleCommand command, CancellationToken cancellationToken)
    {
        var recipients = SalesTrackerEmailKeys.Addresses(string.Join(',', command.Recipients));
        if (recipients.FirstOrDefault(address => !IsAddress(address)) is { } bad)
        {
            return Errors.SalesTracker.InvalidAddress(bad);
        }

        if (recipients.Count > MaxRecipients)
        {
            return Error.Validation("SalesTracker.TooManyRecipients", $"At most {MaxRecipients} people can receive the sales tracker.");
        }

        if (recipients.Count == 0 && (command.DailyEnabled || command.MonthlyEnabled))
        {
            return Errors.SalesTracker.NoRecipients;
        }

        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.Enabled(SalesTrackerEmailCadence.Daily), "bool",
            command.DailyEnabled.ToString(), "Whether the daily sales tracker email goes out each day at 17:30.", cancellationToken);
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.Enabled(SalesTrackerEmailCadence.Monthly), "bool",
            command.MonthlyEnabled.ToString(), "Whether the final monthly sales report goes out on the 1st.", cancellationToken);
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.Recipients, "string",
            string.Join(", ", recipients), "Who receives the sales tracker emails, comma-separated.", cancellationToken);
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.UpdatedBy, "string",
            command.Actor, "Who last saved the sales tracker email schedule.", cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            await auditService.LogAsync(
                AuditActions.UpdateSalesTrackerEmailSchedule,
                "SalesTrackerEmail",
                "schedule",
                $"Daily {(command.DailyEnabled ? "on" : "off")}, monthly {(command.MonthlyEnabled ? "on" : "off")}, to {(recipients.Count == 0 ? "nobody" : string.Join(", ", recipients))}.",
                true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the sales tracker email schedule change");
        }

        return await GetSalesTrackerEmailScheduleHandler.LoadAsync(db, cancellationToken);
    }

    private static bool IsAddress(string address) =>
        MailAddress.TryCreate(address, out var parsed) && string.Equals(parsed.Address, address, StringComparison.OrdinalIgnoreCase);
}
