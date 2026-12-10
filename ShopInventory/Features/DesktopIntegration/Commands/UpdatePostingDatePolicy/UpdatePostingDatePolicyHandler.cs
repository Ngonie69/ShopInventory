using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;
using ShopInventory.Hubs;
using ShopInventory.Models;
using ShopInventory.Services;
using static ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy.PostingDatePolicyKeys;

namespace ShopInventory.Features.DesktopIntegration.Commands.UpdatePostingDatePolicy;

public sealed class UpdatePostingDatePolicyHandler(
    ApplicationDbContext db,
    IMediator mediator,
    IAuditService auditService,
    IHubContext<NotificationHub> hub,
    ILogger<UpdatePostingDatePolicyHandler> logger)
    : IRequestHandler<UpdatePostingDatePolicyCommand, ErrorOr<PostingDatePolicy>>
{
    /// <summary>
    /// What an open till hears when the switch changes. The payload is the same policy
    /// <c>GET sales/posting-date-policy</c> answers that till, so the till reads both with one model.
    /// </summary>
    public const string ChangedMethodName = "PostingDatePolicyChanged";

    public async Task<ErrorOr<PostingDatePolicy>> Handle(
        UpdatePostingDatePolicyCommand request, CancellationToken cancellationToken)
    {
        var who = string.IsNullOrWhiteSpace(request.CallerName) ? request.CallerUserId.ToString() : request.CallerName;

        // Restaged even when only the partners changed, so "last changed" and "by" on Settings follow
        // every save rather than only the switch.
        var allow = request.AllowCustomPostingDate ?? await IsSwitchedOnAsync(cancellationToken);

        await StageAsync(db, AllowCustomPostingDate, "bool", allow ? "true" : "false",
            "Whether a till may choose the date its sale is posted to SAP under (posting, due and document date). Off posts on the day of sale.",
            cancellationToken);
        await StageAsync(db, ChangedBy, "string", who,
            "The admin who last changed custom posting dates.", cancellationToken);

        if (request.BusinessPartnerCodes is not null)
        {
            await StageAsync(db, CoveredBusinessPartners, "json", Serialise(Normalise(request.BusinessPartnerCodes)),
                "The business partners whose tills may choose a posting date while the switch is on. Empty means every partner.",
                cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);

        var saved = await ReadAsync(db, cancellationToken);
        var change = Describe(request.AllowCustomPostingDate, allow, saved);

        logger.LogInformation("{Change} by {User}", change, who);

        try
        {
            await auditService.LogAsync(
                AuditActions.UpdatePostingDatePolicy,
                "DesktopSales",
                null,
                $"{change} by {who}",
                true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not audit the posting date policy change");
        }

        await TellTheTillsAsync(saved);

        return await mediator.Send(new GetPostingDatePolicyQuery(request.CallerUserId), cancellationToken);
    }

    /// <summary>The audit line, short of who made the change.</summary>
    internal static string Describe(bool? requested, bool allow, PostingDateSwitch saved)
    {
        var scope = saved.CoversEveryBusinessPartner
            ? "every business partner"
            : $"business partner{(saved.BusinessPartnerCodes.Count == 1 ? "" : "s")} {string.Join(", ", saved.BusinessPartnerCodes)}";

        return requested is null
            ? $"Custom SAP posting dates for till sales ({(allow ? "on" : "off")}) now cover {scope}"
            : $"Custom SAP posting dates for till sales switched {(allow ? "on" : "off")} for {scope}";
    }

    /// <summary>The switch as stored, read raw: a partner list that cannot be read does not turn it off here.</summary>
    private async Task<bool> IsSwitchedOnAsync(CancellationToken cancellationToken)
    {
        var value = await db.SystemConfigs
            .AsNoTracking()
            .Where(config => config.Key == AllowCustomPostingDate)
            .Select(config => config.Value)
            .FirstOrDefaultAsync(cancellationToken);

        return bool.TryParse(value, out var on) && on;
    }

    /// <summary>
    /// Pushes the new policy to every connected till, so a sale screen already open unlocks or locks its
    /// date picker at once instead of on its next sale.
    /// </summary>
    /// <remarks>
    /// Each till is told its own answer, so it goes to each selling account's own group rather than to
    /// <c>all</c>: a till left out of the list must hear "off" while one in it hears "on". Accounts are read
    /// the way a sale reads them, so the push and the platform's check agree on who is covered. Never fails
    /// the save: the platform refuses a date a till is not allowed whatever the till believes, and a till
    /// that misses the push reads the policy again when a sale screen opens.
    /// </remarks>
    private async Task TellTheTillsAsync(PostingDateSwitch saved)
    {
        try
        {
            var sellers = await db.Users
                .AsNoTracking()
                .Include(user => user.Shop)
                .Where(user => user.IsActive && (user.ShopId != null || user.AssignedBusinessPartnerCode != null))
                .ToListAsync(CancellationToken.None);

            var allowed = new List<string>();
            var refused = new List<string>();

            foreach (var user in sellers)
            {
                var account = SellingAccountResolver.Resolve(user);
                if (account.IsError)
                {
                    continue;
                }

                (saved.Allows(account.Value.CardCode) ? allowed : refused).Add($"user:{user.Username}");
            }

            if (allowed.Count > 0)
            {
                await hub.Clients.Groups(allowed).SendAsync(
                    ChangedMethodName, GetPostingDatePolicyHandler.For(saved, allowed: true), CancellationToken.None);
            }

            if (refused.Count > 0)
            {
                await hub.Clients.Groups(refused).SendAsync(
                    ChangedMethodName, GetPostingDatePolicyHandler.For(saved, allowed: false), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not push the posting date policy change to the tills");
        }
    }
}
