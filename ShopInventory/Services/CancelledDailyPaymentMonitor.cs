using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShopInventory.Common.Sap;
using ShopInventory.Configuration;
using ShopInventory.Data;
using ShopInventory.DTOs;
using ShopInventory.Features.Notifications;
using ShopInventory.Models.Entities;

namespace ShopInventory.Services;

/// <summary>
/// Notices when a daily incoming payment this app posted is cancelled in SAP, and tells people.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> Cancelling a payment in SAP leaves its invoices unpaid, and nothing here looked at a
/// payment again once it had posted. The Factory shop's payments for 7, 8 and 9 December 2026 were cancelled
/// on the 17th, and 12,382.17 sat on CIS006 until someone queried the balance a week later.</para>
///
/// <para><b>It only tells.</b> The payment goes on claiming its invoices and is never sent again: why it was
/// cancelled, and whether finance has entered it another way, is not something this app can see.</para>
///
/// <para>Each payment is marked first and alerted second, so a notification that fails is tried again on the
/// next pass and one that worked is never repeated.</para>
/// </remarks>
public sealed class CancelledDailyPaymentMonitor(
    ApplicationDbContext context,
    ISAPServiceLayerClient sapClient,
    SapCircuitBreakerState circuitState,
    INotificationService notificationService,
    IEmailService emailService,
    IOptions<DesktopSalePostingSettings> settings,
    IOptions<SystemHealthAlertSettings> healthAlertSettings,
    ILogger<CancelledDailyPaymentMonitor> logger)
{
    /// <summary>How many payments the notification names. The page it links to has them all.</summary>
    private const int NamedPayments = 5;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <returns>How many cancelled payments people were told about.</returns>
    public async Task<int> CheckAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        if (circuitState.ShouldHoldBackWork(out var reason))
        {
            logger.LogInformation("Skipping the check for cancelled daily payments: {Reason}.", reason);
        }
        else
        {
            await MarkCancelledAsync(utcNow, cancellationToken);
        }

        return await AlertAsync(utcNow, cancellationToken);
    }

    private async Task MarkCancelledAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), QuartzConfiguration.CatTimeZone).Date;
        var since = DateTime.SpecifyKind(
            today.AddDays(-Math.Max(1, settings.Value.CancelledPaymentCheckDays)), DateTimeKind.Unspecified);

        var standing = await context.DailyIncomingPayments
            .Where(payment => payment.Status == DailyIncomingPaymentStatus.Posted
                              && payment.SapDocEntry != null
                              && payment.CancelledSeenAtUtc == null
                              && payment.PaymentDate >= since)
            .ToListAsync(cancellationToken);

        if (standing.Count == 0)
        {
            return;
        }

        var cancelled = (await sapClient.GetCancelledIncomingPaymentDocEntriesAsync(
                standing.Select(payment => payment.CardCode),
                standing.Min(payment => payment.PaymentDate),
                standing.Max(payment => payment.PaymentDate),
                cancellationToken))
            .ToHashSet();

        foreach (var payment in standing.Where(payment => cancelled.Contains(payment.SapDocEntry!.Value)))
        {
            payment.CancelledSeenAtUtc = utcNow;
            logger.LogWarning(
                "Daily payment {Reference} (SAP payment {DocNum}) has been cancelled in SAP.",
                payment.Reference, payment.SapDocNum);
        }

        await context.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<int> AlertAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        var payments = await context.DailyIncomingPayments
            .Include(payment => payment.Lines)
            .Where(payment => payment.CancelledSeenAtUtc != null && payment.CancelledAlertedAtUtc == null)
            .OrderBy(payment => payment.PaymentDate)
            .ThenBy(payment => payment.CardCode)
            .ToListAsync(cancellationToken);

        if (payments.Count == 0)
        {
            return 0;
        }

        var title = payments.Count == 1
            ? $"Daily payment cancelled in SAP: {Partner(payments[0])}, {Day(payments[0])}, {Money(Total(payments[0]))}"
            : $"{payments.Count} daily payments cancelled in SAP, {Money(payments.Sum(Total))} in total";

        var named = string.Join(" ", payments.Take(NamedPayments).Select(Describe));
        var more = payments.Count > NamedPayments ? $" And {payments.Count - NamedPayments} more." : string.Empty;

        // The page opens on the last week, and a payment is usually cancelled later than that.
        var url = string.Create(Invariant,
            $"/reports/desktop-sales/payments?from={payments[0].PaymentDate:yyyy-MM-dd}&to={payments[^1].PaymentDate:yyyy-MM-dd}&status=Cancelled");

        try
        {
            await notificationService.CreateNotificationAsync(
                ModuleNotificationFactory.CreateBroadcastNotification(
                    title,
                    $"{named}{more} {Advice}",
                    "Error",
                    "IncomingPayment",
                    "DailyIncomingPayment",
                    payments[0].Id.ToString(Invariant),
                    url),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not raise the alert for {Count} cancelled daily payment(s); the next pass tries again.", payments.Count);
            return 0;
        }

        foreach (var payment in payments)
        {
            payment.CancelledAlertedAtUtc = utcNow;
        }

        await context.SaveChangesAsync(CancellationToken.None);
        await QueueEmailAsync(title, payments, cancellationToken);
        return payments.Count;
    }

    private async Task QueueEmailAsync(
        string title,
        IReadOnlyList<DailyIncomingPaymentEntity> payments,
        CancellationToken cancellationToken)
    {
        var own = settings.Value.CancelledPaymentAlertRecipients;
        var recipients = (own.Count == 0 ? healthAlertSettings.Value.AlertRecipients : own)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (recipients.Count == 0)
        {
            return;
        }

        var html = new StringBuilder()
            .Append("<p><strong>").Append(WebUtility.HtmlEncode(title)).Append("</strong></p><ul>");
        foreach (var payment in payments)
        {
            html.Append("<li>").Append(WebUtility.HtmlEncode(Describe(payment))).Append("</li>");
        }

        html.Append("</ul><p>").Append(WebUtility.HtmlEncode(Advice))
            .Append("</p><p>They are on the Daily incoming payments page in Shop Inventory, under the status Cancelled in SAP.</p>");

        try
        {
            await emailService.QueueEmailAsync(new SendEmailRequest
            {
                To = recipients,
                Subject = title,
                Body = html.ToString(),
                IsHtml = true
            }, "CancelledDailyPayment", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The bell has it; an email that could not be queued is logged, not retried.
            logger.LogError(ex, "Could not queue the cancelled daily payment email \"{Title}\".", title);
        }
    }

    private const string Advice =
        "Unless finance has already entered it again, the money is missing from the cash accounts and the invoices "
        + "are unpaid. Shop Inventory will not pay them again by itself.";

    private static string Describe(DailyIncomingPaymentEntity payment) =>
        $"{Partner(payment)}, {Day(payment)}: SAP payment {payment.SapDocNum?.ToString(Invariant) ?? "-"} for "
        + $"{Money(Total(payment))}, {payment.Lines.Count} invoice{(payment.Lines.Count == 1 ? string.Empty : "s")}.";

    /// <summary>The partner, and which of its day's payments this is: "CIS006 Ecocash".</summary>
    private static string Partner(DailyIncomingPaymentEntity payment) =>
        $"{payment.CardCode} {payment.Method}".TrimEnd();

    private static decimal Total(DailyIncomingPaymentEntity payment) =>
        payment.CashSum + payment.TransferSum + payment.CreditSum;

    private static string Day(DailyIncomingPaymentEntity payment) => payment.PaymentDate.ToString("d MMM yyyy", Invariant);

    private static string Money(decimal value) => value.ToString("N2", Invariant);
}
