using System.Globalization;
using System.Net.Mail;
using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Errors;
using ShopInventory.Data;
using ShopInventory.Models;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.RepBudgets;

/// <summary>Whether the daily budget email is on, who gets it, and the day it last went out for.</summary>
/// <param name="SendToReps">Each rep with an email address on their account gets their own chains.</param>
/// <param name="Recipients">Management, who get every rep.</param>
public sealed record RepBudgetEmailSchedule(
    bool Enabled,
    bool SendToReps,
    List<string> Recipients,
    DateTime? LastSentFor,
    string? UpdatedBy,
    DateTime? UpdatedAtUtc);

/// <summary>The body of <c>PUT api/rep-budgets/email-schedule</c>.</summary>
public sealed record UpdateRepBudgetEmailScheduleRequest(bool Enabled, bool SendToReps, List<string>? Recipients);

public sealed record GetRepBudgetEmailScheduleQuery : IRequest<ErrorOr<RepBudgetEmailSchedule>>;

public sealed record UpdateRepBudgetEmailScheduleCommand(string? CallerName, bool Enabled, bool SendToReps, List<string> Recipients)
    : IRequest<ErrorOr<RepBudgetEmailSchedule>>;

/// <summary>Where the schedule is kept: the system settings, under its own category.</summary>
internal static class RepBudgetEmailKeys
{
    public const string Category = "RepBudgetEmail";
    public const string Enabled = "RepBudgetEmail.Enabled";
    public const string SendToReps = "RepBudgetEmail.SendToReps";
    public const string Recipients = "RepBudgetEmail.Recipients";
    public const string UpdatedBy = "RepBudgetEmail.UpdatedBy";
    public const string LastSent = "RepBudgetEmail.LastSent";

    public static async Task<RepBudgetEmailSchedule> LoadAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var rows = (await db.SystemConfigs
                .AsNoTracking()
                .Where(config => config.Category == Category)
                .Select(config => new { config.Key, config.Value, config.UpdatedAt })
                .ToListAsync(cancellationToken))
            .ToDictionary(config => config.Key, config => (config.Value, config.UpdatedAt));

        bool Flag(string key) => rows.TryGetValue(key, out var row) && bool.TryParse(row.Value, out var on) && on;
        string? Text(string key) => rows.TryGetValue(key, out var row) && !string.IsNullOrWhiteSpace(row.Value) ? row.Value.Trim() : null;

        DateTime? lastSent = Text(LastSent) is { } text
            && DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : null;

        return new RepBudgetEmailSchedule(
            Flag(Enabled),
            Flag(SendToReps),
            Addresses(Text(Recipients)),
            lastSent,
            Text(UpdatedBy),
            rows.TryGetValue(UpdatedBy, out var updated) ? updated.UpdatedAt : null);
    }

    public static async Task StageAsync(
        ApplicationDbContext db, string key, string valueType, string? value, string description, CancellationToken cancellationToken)
    {
        var row = await db.SystemConfigs.FirstOrDefaultAsync(config => config.Key == key, cancellationToken);
        if (row is null)
        {
            row = new SystemConfigEntity { Key = key, ValueType = valueType, Category = Category, Description = description, IsEditable = true };
            db.SystemConfigs.Add(row);
        }

        row.Value = value;
        row.UpdatedAt = DateTime.UtcNow;
    }

    public static List<string> Addresses(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static bool IsAddress(string address) =>
        MailAddress.TryCreate(address, out var parsed) && string.Equals(parsed.Address, address, StringComparison.OrdinalIgnoreCase);
}

public sealed class GetRepBudgetEmailScheduleHandler(ApplicationDbContext db)
    : IRequestHandler<GetRepBudgetEmailScheduleQuery, ErrorOr<RepBudgetEmailSchedule>>
{
    public async Task<ErrorOr<RepBudgetEmailSchedule>> Handle(GetRepBudgetEmailScheduleQuery request, CancellationToken cancellationToken) =>
        await RepBudgetEmailKeys.LoadAsync(db, cancellationToken);
}

public sealed class UpdateRepBudgetEmailScheduleHandler(ApplicationDbContext db, IAuditService auditService, ILogger<UpdateRepBudgetEmailScheduleHandler> logger)
    : IRequestHandler<UpdateRepBudgetEmailScheduleCommand, ErrorOr<RepBudgetEmailSchedule>>
{
    public async Task<ErrorOr<RepBudgetEmailSchedule>> Handle(UpdateRepBudgetEmailScheduleCommand request, CancellationToken cancellationToken)
    {
        var recipients = RepBudgetEmailKeys.Addresses(string.Join(',', request.Recipients));
        if (recipients.FirstOrDefault(address => !RepBudgetEmailKeys.IsAddress(address)) is { } wrong)
        {
            return Errors.RepBudgets.InvalidEmail(wrong);
        }

        if (request.Enabled && recipients.Count == 0 && !request.SendToReps)
        {
            return Errors.RepBudgets.NoRecipients;
        }

        await RepBudgetEmailKeys.StageAsync(db, RepBudgetEmailKeys.Enabled, "bool", request.Enabled.ToString(), "Whether the daily sales rep budget email is sent.", cancellationToken);
        await RepBudgetEmailKeys.StageAsync(db, RepBudgetEmailKeys.SendToReps, "bool", request.SendToReps.ToString(), "Whether each rep gets their own chains in the daily budget email.", cancellationToken);
        await RepBudgetEmailKeys.StageAsync(db, RepBudgetEmailKeys.Recipients, "string", string.Join(", ", recipients), "Who gets every rep's chains in the daily budget email.", cancellationToken);
        await RepBudgetEmailKeys.StageAsync(db, RepBudgetEmailKeys.UpdatedBy, "string", request.CallerName, "Who last changed the budget email.", cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            await auditService.LogAsync(
                AuditActions.UpdateRepBudgetEmailSchedule,
                "RepBudgetEmail",
                "daily",
                $"Rep budget email {(request.Enabled ? "on" : "off")}, reps {(request.SendToReps ? "included" : "not included")}, management: {(recipients.Count == 0 ? "nobody" : string.Join(", ", recipients))}",
                true,
                null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the rep budget email schedule change");
        }

        return await RepBudgetEmailKeys.LoadAsync(db, cancellationToken);
    }
}
