namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>
/// Tells the administrators when sending customer documents needs them — at most once per condition
/// per cooldown, never once per document.
/// </summary>
public interface ICustomerDocumentAlerts
{
    /// <summary>Raises the alert unless the same condition was raised within the cooldown. Never throws.</summary>
    Task RaiseAsync(string condition, string title, string message, CancellationToken cancellationToken);

    /// <summary>
    /// Acts on one reading of the documents session: the in-app SessionDown alert while it is down, an
    /// email once it has been down past <c>SessionDownEmailAfterMinutes</c> and each day after, and an
    /// email when it is back. A reading that says nothing about the session (no gateway on this node,
    /// sending stopped) is ignored. Never throws.
    /// </summary>
    Task ObserveSessionAsync(DocumentsSessionSnapshot snapshot, CancellationToken cancellationToken);
}
