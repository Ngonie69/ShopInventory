using ErrorOr;
using MediatR;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

/// <summary>
/// Emails the sales tracker: <c>daily</c> for the month to a day (today, so far, when none is given), or
/// <c>monthly</c> for a whole month (last month when none is given), final once the month is over.
/// </summary>
/// <param name="Scheduled">The job's send: only when switched on, once per day or month, to the saved recipients, CC and BCC.</param>
/// <param name="Recipients">Send to these alone instead of the saved recipients, CC and BCC; ignored on a scheduled send.</param>
/// <param name="Cadence">"daily" or "monthly".</param>
/// <param name="AsOf">The day the tracker runs to; the cadence's usual day when left out.</param>
/// <param name="CallerName">Who asked for a hand send, for the audit trail.</param>
public sealed record SendSalesTrackerEmailCommand(
    string Cadence,
    bool Scheduled,
    DateTime? AsOf = null,
    List<string>? Recipients = null,
    string? CallerName = null
) : IRequest<ErrorOr<SalesTrackerEmailResult>>;

/// <summary>The body of <c>POST api/sales-tracker/email</c>.</summary>
public sealed record SendSalesTrackerEmailRequest(string? Cadence, DateTime? AsOf, List<string>? Recipients);

/// <summary>Who the tracker went to, anyone copied in included, or why a scheduled send did nothing.</summary>
public sealed record SalesTrackerEmailResult(
    string Cadence,
    DateTime AsOf,
    List<string> SentTo,
    List<string> Failed,
    bool Skipped,
    string? SkipReason);
