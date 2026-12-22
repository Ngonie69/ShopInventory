namespace ShopInventory.Web.Features.Approvals;

/// <param name="Plural">How a message names what the source holds, in the middle of a sentence.</param>
/// <param name="Roles">Who can decide there; the same constant the source's own page is gated on.</param>
/// <param name="ReadsSap">Its queue is read live from SAP, which is slower and goes away when SAP does.</param>
/// <param name="HasApprovedLane">Approved requests wait in SAP to be added.</param>
/// <param name="FullPage">The page that shows everything about one, and does what the inbox does not.</param>
public sealed record ApprovalSourceInfo(
    ApprovalSourceKind Kind,
    ApprovalCategory Category,
    string Plural,
    string Roles,
    bool ReadsSap,
    bool HasApprovedLane,
    string FullPage,
    string FullPageName);
