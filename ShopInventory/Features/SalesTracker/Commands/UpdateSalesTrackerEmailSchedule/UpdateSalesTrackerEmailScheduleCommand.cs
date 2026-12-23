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
/// <param name="Cc">Copied in, seen by everyone on the email; the saved ones stay when null.</param>
/// <param name="Bcc">Copied in, unseen by the others; the saved ones stay when null.</param>
public sealed record UpdateSalesTrackerEmailScheduleCommand(
    string? Actor,
    bool DailyEnabled,
    bool MonthlyEnabled,
    List<string> Recipients,
    List<string>? Cc = null,
    List<string>? Bcc = null
) : IRequest<ErrorOr<SalesTrackerEmailSchedule>>;

/// <summary>The body of <c>PUT api/sales-tracker/email-schedule</c>.</summary>
public sealed record UpdateSalesTrackerEmailScheduleRequest(bool DailyEnabled, bool MonthlyEnabled, List<string>? Recipients, List<string>? Cc = null, List<string>? Bcc = null);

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
        var saved = command.Cc is null || command.Bcc is null
            ? await GetSalesTrackerEmailScheduleHandler.LoadAsync(db, cancellationToken)
            : null;

        // An address named twice gets the one email, where it is seen most: To, then CC, then BCC.
        var cc = SalesTrackerEmailKeys.Addresses(string.Join(',', command.Cc ?? saved!.Cc))
            .Except(recipients, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var bcc = SalesTrackerEmailKeys.Addresses(string.Join(',', command.Bcc ?? saved!.Bcc))
            .Except(recipients.Concat(cc), StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> everyone = [.. recipients, .. cc, .. bcc];
        if (everyone.FirstOrDefault(address => !IsAddress(address)) is { } bad)
        {
            return Errors.SalesTracker.InvalidAddress(bad);
        }

        if (everyone.Count > MaxRecipients)
        {
            return Error.Validation("SalesTracker.TooManyRecipients", $"At most {MaxRecipients} people can receive the sales tracker, CC and BCC included.");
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
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.Cc, "string",
            string.Join(", ", cc), "Who is copied in on the sales tracker emails, comma-separated.", cancellationToken);
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.Bcc, "string",
            string.Join(", ", bcc), "Who is blind copied on the sales tracker emails, comma-separated.", cancellationToken);
        await SalesTrackerEmailKeys.StageAsync(db, SalesTrackerEmailKeys.UpdatedBy, "string",
            command.Actor, "Who last saved the sales tracker email schedule.", cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            await auditService.LogAsync(
                AuditActions.UpdateSalesTrackerEmailSchedule,
                "SalesTrackerEmail",
                "schedule",
                $"Daily {(command.DailyEnabled ? "on" : "off")}, monthly {(command.MonthlyEnabled ? "on" : "off")}, to {(recipients.Count == 0 ? "nobody" : string.Join(", ", recipients))}"
                    + (cc.Count == 0 ? string.Empty : $", cc {string.Join(", ", cc)}")
                    + (bcc.Count == 0 ? string.Empty : $", bcc {string.Join(", ", bcc)}")
                    + ".",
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
