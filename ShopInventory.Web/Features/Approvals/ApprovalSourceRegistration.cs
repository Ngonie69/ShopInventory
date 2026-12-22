using ShopInventory.Web.Features.Approvals.Sources;

namespace ShopInventory.Web.Features.Approvals;

public static class ApprovalSourceRegistration
{
    /// <summary>Registers every source the inbox reads; <see cref="ApprovalSources"/> says who each is for.</summary>
    public static IServiceCollection AddApprovalSources(this IServiceCollection services) => services
        .AddScoped<IApprovalSource, PendingTransferSource>()
        .AddScoped<IApprovalSource, TransferRequestChangeSource>()
        .AddScoped<IApprovalSource, TransferRequestSource>()
        .AddScoped<IApprovalSource, WriteOffApprovalSource>()
        .AddScoped<IApprovalSource, BreakageApprovalSource>()
        .AddScoped<IApprovalSource, TillCreditSource>()
        .AddScoped<IApprovalSource, PurchaseOrderApprovalSource>()
        .AddScoped<IApprovalSource, CashUpApprovalSource>()
        .AddScoped<IApprovalSource, PortalAccessSource>()
        .AddScoped<IApprovalSource, CreditNoteApprovalSource>()
        .AddScoped<IApprovalSource, HeldTransferSource>();
}
