using ErrorOr;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Web.Common.Errors;
using ShopInventory.Web.Data;

namespace ShopInventory.Web.Features.Approvals.Sources;

/// <summary>
/// Customers who signed themselves up on the portal. Turning one down suspends the account, as Customer Portal
/// does: it cannot sign in, and staff can restore it.
/// </summary>
public sealed class PortalAccessSource(IDbContextFactory<WebAppDbContext> dbContextFactory, ILogger<PortalAccessSource> logger) : IApprovalSource
{
    private const int MaxRows = 200;

    public ApprovalSourceKind Kind => ApprovalSourceKind.PortalAccess;

    public async Task<ErrorOr<ApprovalQueue>> LoadAsync(ApprovalLane lane, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var accounts = await db.Set<CustomerPortalUser>()
                .AsNoTracking()
                .Where(account => !account.IsActive && account.Status == CustomerPortalUser.PendingStatus)
                .OrderBy(account => account.CreatedAt)
                .Take(MaxRows + 1)
                .ToListAsync(cancellationToken);
            return new ApprovalQueue(accounts.Take(MaxRows).Select(ToItem).ToList(), accounts.Count > MaxRows);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not read the portal access requests");
            return Errors.Approval.LoadFailed("The portal access requests could not be read.");
        }
    }

    public async Task<ErrorOr<ApprovalDetail>> LoadDetailAsync(ApprovalItem item, ApprovalCaller caller, CancellationToken cancellationToken)
    {
        try
        {
            var id = int.Parse(item.Key);
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.Set<CustomerPortalUser>().AsNoTracking().FirstOrDefaultAsync(user => user.Id == id, cancellationToken);
            if (account is null || !account.IsAwaitingApproval)
            {
                return Errors.Approval.NoLongerWaiting("This access request");
            }

            var partner = await db.CachedBusinessPartners
                .AsNoTracking()
                .FirstOrDefaultAsync(bp => bp.CardCode == account.CardCode, cancellationToken);
            return ToDetail(account, partner is not null, partner?.Email);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not read portal access request {Id}", item.Key);
            return Errors.Approval.LoadFailed("This access request could not be read.");
        }
    }

    public async Task<ErrorOr<ApprovalOutcome>> DecideAsync(ApprovalItem item, ApprovalDecision decision, CancellationToken cancellationToken)
    {
        try
        {
            var id = int.Parse(item.Key);
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var account = await db.Set<CustomerPortalUser>().FirstOrDefaultAsync(user => user.Id == id, cancellationToken);
            if (account is null || !account.IsAwaitingApproval)
            {
                return Errors.Approval.NoLongerWaiting("This access request");
            }

            account.IsActive = decision.Approve;
            account.Status = decision.Approve ? account.SettledStatus : "Suspended";
            account.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return new ApprovalOutcome(decision.Approve
                ? $"Portal access approved for {account.CardCode}."
                : $"Portal access turned down for {account.CardCode}. The account is suspended.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "The approvals inbox could not decide portal access request {Id}", item.Key);
            return Errors.Approval.DecisionFailed("The decision could not be saved. Try again.");
        }
    }

    internal static ApprovalItem ToItem(CustomerPortalUser account) => new()
    {
        Source = ApprovalSourceKind.PortalAccess,
        Category = ApprovalCategory.PortalAccess,
        Key = account.Id.ToString(),
        Kind = "Portal access",
        Reference = account.CardCode,
        Name = ApprovalText.Or(account.CardName, account.CardCode),
        Figure = "New account",
        Reason = "Asked to see their account on the customer portal",
        RaisedBy = "the customer",
        RaisedOn = ApprovalText.Cat(account.CreatedAt),
        RaisedTimeKnown = true
    };

    internal static ApprovalDetail ToDetail(CustomerPortalUser account, bool knownCustomer, string? sapEmail)
    {
        var given = ApprovalText.Clean(account.Email);
        var held = ApprovalText.Clean(sapEmail);
        var matches = given is not null && string.Equals(given, held, StringComparison.OrdinalIgnoreCase);
        return new ApprovalDetail
        {
            Reason = "Asked to see their account on the customer portal",
            Warnings = matches
                ? []
                : [new ApprovalWarning(
                    held is null ? "SAP has no email to check this against" : "The email given is not the one in SAP",
                    "Confirm with the customer that this is their person before approving. Approving shows them the account's invoices and statements.")],
            Facts =
            [
                new("Customer code", account.CardCode),
                new("Email given", given ?? "None"),
                new("Email in SAP", held ?? (knownCustomer ? "None" : "Customer not found"))
            ],
            Path =
            [
                new(ApprovalText.Or(account.CardName, account.CardCode), "asked for access"),
                new("Administrator", "needs one approval", Waiting: true)
            ],
            CanApprove = true,
            CanTurnDown = true,
            ApproveLabel = "Approve access",
            ApproveNote = "Turning it down suspends the account."
        };
    }
}
