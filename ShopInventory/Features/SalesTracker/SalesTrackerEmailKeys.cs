using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.SalesTracker;

/// <summary>The two sales tracker emails and the days each covers.</summary>
public static class SalesTrackerEmailCadence
{
    /// <summary>Every day at 17:30: the month so far, to today.</summary>
    public const string Daily = "daily";

    /// <summary>On the 1st: the month just ended, final.</summary>
    public const string Monthly = "monthly";

    /// <summary>In the order the job tries them.</summary>
    public static readonly string[] All = [Daily, Monthly];

    public static bool IsKnown(string? cadence) => cadence is Daily or Monthly;

    /// <summary>
    /// The last day an email covers. Daily: <paramref name="asked"/>, else today, so far. Monthly: the last day
    /// of <paramref name="asked"/>'s month, else of last month — but never past yesterday, so a monthly report
    /// asked for the month still running is that month to date.
    /// </summary>
    public static DateTime AsOf(string cadence, DateTime? asked, DateTime todayCat)
    {
        if (cadence == Daily)
        {
            return (asked ?? todayCat).Date;
        }

        var yesterday = todayCat.Date.AddDays(-1);
        var month = SalesTrackerCalendar.MonthOf(asked ?? SalesTrackerCalendar.MonthOf(todayCat).AddDays(-1));
        var last = month.AddMonths(1).AddDays(-1);
        return last <= yesterday ? last : yesterday;
    }

    public static string Title(string cadence, bool isFinal) => cadence switch
    {
        Monthly when isFinal => "Monthly sales report",
        Monthly => "Monthly sales report (to date)",
        _ => "Daily sales tracker"
    };
}

/// <summary>Where the sales tracker emails keep their schedule and what they last sent, in <c>SystemConfigs</c>.</summary>
/// <remarks>Until an admin saves it no row exists and both emails are off.</remarks>
internal static class SalesTrackerEmailKeys
{
    public const string Category = "SalesTrackerEmail";
    public const string Recipients = "SalesTrackerEmail.Recipients";
    public const string Cc = "SalesTrackerEmail.Cc";
    public const string Bcc = "SalesTrackerEmail.Bcc";
    public const string UpdatedBy = "SalesTrackerEmail.UpdatedBy";

    public static string Enabled(string cadence) => $"SalesTrackerEmail.Enabled.{cadence}";

    /// <summary>The last day an email of the cadence was sent for, so a rerun never sends a day twice.</summary>
    public static string LastSent(string cadence) => $"SalesTrackerEmail.LastSent.{cadence}";

    public static async Task<Dictionary<string, (string? Value, DateTime UpdatedAt)>> ReadAsync(
        ApplicationDbContext db, CancellationToken cancellationToken) =>
        (await db.SystemConfigs
            .AsNoTracking()
            .Where(config => config.Category == Category)
            .Select(config => new { config.Key, config.Value, config.UpdatedAt })
            .ToListAsync(cancellationToken))
        .ToDictionary(config => config.Key, config => (config.Value, config.UpdatedAt));

    /// <summary>Stages a value; the caller saves.</summary>
    public static async Task StageAsync(
        ApplicationDbContext db, string key, string valueType, string? value, string description, CancellationToken cancellationToken)
    {
        var row = await db.SystemConfigs.FirstOrDefaultAsync(config => config.Key == key, cancellationToken);
        if (row is null)
        {
            row = new SystemConfigEntity
            {
                Key = key,
                ValueType = valueType,
                Category = Category,
                Description = description,
                IsEditable = true
            };
            db.SystemConfigs.Add(row);
        }

        row.Value = value;
        row.UpdatedAt = DateTime.UtcNow;
    }

    public static bool Flag(IReadOnlyDictionary<string, (string? Value, DateTime UpdatedAt)> rows, string key) =>
        rows.TryGetValue(key, out var row) && bool.TryParse(row.Value, out var on) && on;

    public static string? Text(IReadOnlyDictionary<string, (string? Value, DateTime UpdatedAt)> rows, string key) =>
        rows.TryGetValue(key, out var row) && !string.IsNullOrWhiteSpace(row.Value) ? row.Value.Trim() : null;

    public static DateTime? Date(IReadOnlyDictionary<string, (string? Value, DateTime UpdatedAt)> rows, string key) =>
        rows.TryGetValue(key, out var row)
        && DateTime.TryParseExact(row.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    public static string DateValue(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static List<string> Addresses(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
