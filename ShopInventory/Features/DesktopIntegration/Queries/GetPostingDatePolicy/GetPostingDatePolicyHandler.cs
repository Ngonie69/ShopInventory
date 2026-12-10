using ErrorOr;
using MediatR;
using Microsoft.EntityFrameworkCore;
using ShopInventory.Common.Sales;
using ShopInventory.Data;
using ShopInventory.Services;

namespace ShopInventory.Features.DesktopIntegration.Queries.GetPostingDatePolicy;

public sealed class GetPostingDatePolicyHandler(ApplicationDbContext db)
    : IRequestHandler<GetPostingDatePolicyQuery, ErrorOr<PostingDatePolicy>>
{
    public async Task<ErrorOr<PostingDatePolicy>> Handle(
        GetPostingDatePolicyQuery request, CancellationToken cancellationToken)
    {
        var saved = await PostingDatePolicyKeys.ReadAsync(db, cancellationToken);

        // Only worth a user lookup when the answer depends on who is asking.
        var cardCode = saved.On && !saved.CoversEveryBusinessPartner && request.CallerUserId is { } userId
            ? await SellingPartnerOfAsync(userId, cancellationToken)
            : null;

        return For(saved, saved.Allows(cardCode));
    }

    /// <summary>The policy as a till that <paramref name="allowed"/> says may or may not choose reads it.</summary>
    internal static PostingDatePolicy For(PostingDateSwitch saved, bool allowed) =>
        new(
            allowed,
            AuditService.ToCAT(DateTime.UtcNow).Date,
            saved.UpdatedAtUtc,
            saved.UpdatedBy,
            saved.On,
            saved.BusinessPartnerCodes);

    /// <summary>
    /// The business partner the account sells as, read the way a sale reads it, so the picker a till shows
    /// and the date the platform accepts cannot disagree. Null for an account that cannot sell.
    /// </summary>
    private async Task<string?> SellingPartnerOfAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users
            .AsNoTracking()
            .Include(u => u.Shop)
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        var account = SellingAccountResolver.Resolve(user);
        return account.IsError ? null : account.Value.CardCode;
    }
}
