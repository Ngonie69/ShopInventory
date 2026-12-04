using System.Net;
using System.Text;
using System.Text.Json;
using ShopInventory.Services;

namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>Which email, if any, one look at the documents session calls for.</summary>
internal enum SessionDownEmail
{
    None = 0,

    /// <summary>The session has been down longer than <c>SessionDownEmailAfterMinutes</c>.</summary>
    Down = 1,

    /// <summary>Still down a day after the last email.</summary>
    Reminder = 2,

    /// <summary>Ready again after an outage the administrators were emailed about.</summary>
    BackUp = 3
}

/// <summary>
/// The emails already sent about the current outage, as kept in
/// <c>CustomerDocuments.SessionDownEscalation</c>. Null when there is no outage.
/// </summary>
internal sealed record SessionDownEscalationState(
    DateTime DownSinceUtc,
    DateTime? LastEmailedUtc,
    int EmailsSent)
{
    public static SessionDownEscalationState? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SessionDownEscalationState>(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this);
}

/// <summary>
/// When a documents session that is down is worth an email, rather than only the in-app alert.
/// </summary>
/// <remarks>
/// <para>
/// Once an outage has lasted <c>SessionDownEmailAfterMinutes</c> (two hours), once; then again every
/// <c>SessionDownReminderHours</c> (a day) while it lasts; and once more when it is over. An outage
/// shorter than the first wait — a gateway restart, a phone briefly offline — is never mailed, and so
/// its end is not mailed either.
/// </para>
/// <para>
/// A pure function, so the alert and its tests share the one rule.
/// </para>
/// </remarks>
internal static class SessionDownEscalation
{
    public static (SessionDownEmail Kind, SessionDownEscalationState? Next) Decide(
        SessionDownEscalationState? state,
        bool down,
        DateTime? downSinceUtc,
        DateTime nowUtc,
        TimeSpan emailAfter,
        TimeSpan remindEvery)
    {
        if (!down)
        {
            return state?.LastEmailedUtc is null
                ? (SessionDownEmail.None, null)
                : (SessionDownEmail.BackUp, null);
        }

        var since = downSinceUtc ?? state?.DownSinceUtc ?? nowUtc;

        // A different outage from the one remembered — its end was not seen — starts over.
        if (state is null || state.DownSinceUtc != since)
        {
            state = new SessionDownEscalationState(since, null, 0);
        }

        if (state.LastEmailedUtc is not { } lastEmailed)
        {
            return nowUtc - since >= emailAfter
                ? (SessionDownEmail.Down, state with { LastEmailedUtc = nowUtc, EmailsSent = 1 })
                : (SessionDownEmail.None, state);
        }

        return nowUtc - lastEmailed >= remindEvery
            ? (SessionDownEmail.Reminder, state with { LastEmailedUtc = nowUtc, EmailsSent = state.EmailsSent + 1 })
            : (SessionDownEmail.None, state);
    }

    /// <summary>The subject and HTML body for <paramref name="kind"/>.</summary>
    /// <param name="kind">Which email to write.</param>
    /// <param name="snapshot">The reading that called for it.</param>
    /// <param name="nowUtc">When it is sent.</param>
    /// <param name="downSinceUtc">When the outage began: for <see cref="SessionDownEmail.BackUp"/>, the one just ended.</param>
    public static (string Subject, string Body) Compose(
        SessionDownEmail kind,
        DocumentsSessionSnapshot snapshot,
        DateTime downSinceUtc,
        DateTime nowUtc)
    {
        var lasted = DocumentsSessionWording.Duration(nowUtc - downSinceUtc);
        var sinceCat = $"{AuditService.ToCAT(downSinceUtc):ddd dd MMM yyyy HH:mm} CAT";
        var name = snapshot.DisplayName;

        string subject;
        string colour;
        string heading;

        // Already HTML: every piece of text is encoded as it goes in.
        var paragraphs = new List<string>();

        if (kind == SessionDownEmail.BackUp)
        {
            subject = $"WhatsApp is back: session '{name}' is ready again after {lasted}";
            colour = "#16a34a";
            heading = "WhatsApp is back";
            paragraphs.Add(Html($"WhatsApp session '{name}' is ready again. It could not send from {sinceCat}, for {lasted}."));
            paragraphs.Add(Html(
                "Customer documents that waited go out on their own, within the hourly and daily caps. A morning "
                + "sales report that was missed is not sent again by itself. Daily Sales on WhatsApp in Settings "
                + "sends yesterday's; an earlier day can be sent through the API with its trading date."));
        }
        else
        {
            subject = kind == SessionDownEmail.Reminder
                ? $"Still down after {lasted}: WhatsApp customer invoices and sales reports are not being sent"
                : $"WhatsApp is down: customer invoices and sales reports have not been sent for {lasted}";
            colour = "#dc2626";
            heading = kind == SessionDownEmail.Reminder ? "WhatsApp is still down" : "WhatsApp is down";
            paragraphs.Add(Html($"{DocumentsSessionWording.Problem(snapshot)}. Nothing has been sendable on WhatsApp since {sinceCat}, {lasted} ago."));
            paragraphs.Add(Html(DocumentsSessionWording.Consequence));
            paragraphs.Add("<strong>To fix it:</strong> " + Html(DocumentsSessionWording.Fix(snapshot)));
            paragraphs.Add(Html(
                "You will be emailed again each day while it lasts, and once when it is back. Administrators "
                + "also have it in the notification bell, and /api/health shows it as the whatsapp check."));
        }

        var body = new StringBuilder()
            .Append("<!DOCTYPE html><html><body style=\"font-family:Arial,sans-serif;background:#f4f4f4;margin:0;padding:20px\">")
            .Append("<div style=\"max-width:640px;margin:0 auto;background:#fff;border-radius:8px;overflow:hidden\">")
            .Append("<div style=\"background:").Append(colour).Append(";color:#fff;padding:20px 24px\"><h2 style=\"margin:0;font-size:1.2rem\">")
            .Append(Html(heading))
            .Append("</h2></div><div style=\"padding:20px 24px;font-size:.9rem;line-height:1.5\">");

        foreach (var paragraph in paragraphs)
        {
            body.Append("<p>").Append(paragraph).Append("</p>");
        }

        body.Append("<table style=\"border-collapse:collapse;font-size:.85rem;margin-top:8px\">");
        Row(body, "Session", name ?? "(none)");
        Row(body, "Status", snapshot.Status ?? snapshot.Condition.ToString());
        Row(body, "Since", sinceCat);
        Row(body, "Checked", $"{AuditService.ToCAT(snapshot.CheckedAtUtc):ddd dd MMM yyyy HH:mm} CAT");
        body.Append("</table></div>")
            .Append("<div style=\"padding:12px 24px;background:#f9fafb;font-size:.75rem;color:#6b7280\">")
            .Append("An automated alert from Shop Inventory. Do not reply to this email.</div></div></body></html>");

        return (subject, body.ToString());
    }

    private static void Row(StringBuilder body, string label, string value) =>
        body.Append("<tr><td style=\"padding:4px 12px 4px 0;color:#6b7280\">")
            .Append(Html(label))
            .Append("</td><td style=\"padding:4px 0\">")
            .Append(Html(value))
            .Append("</td></tr>");

    private static string Html(string text) => WebUtility.HtmlEncode(text);
}
