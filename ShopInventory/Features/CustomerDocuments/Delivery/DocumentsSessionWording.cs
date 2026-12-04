namespace ShopInventory.Features.CustomerDocuments.Delivery;

/// <summary>
/// The words for a documents session that cannot send, shared by the health check, the in-app alert
/// and the administrators' email so all three say the same thing.
/// </summary>
public static class DocumentsSessionWording
{
    /// <summary>What stops while the session is down.</summary>
    public const string Consequence =
        "Customer invoices and the morning daily sales report cannot be sent on WhatsApp until it is fixed.";

    /// <summary>What is wrong, in one sentence without a full stop.</summary>
    public static string Problem(DocumentsSessionSnapshot snapshot)
    {
        var name = snapshot.DisplayName;
        return snapshot.Condition switch
        {
            DocumentsSessionCondition.Unreachable =>
                "The WhatsApp gateway (OpenWA) could not be reached"
                + (string.IsNullOrWhiteSpace(snapshot.Error) ? string.Empty : $": {snapshot.Error.TrimEnd('.')}"),
            DocumentsSessionCondition.NotReady when IsStatus(snapshot, "missing") =>
                $"WhatsApp session '{name}' is chosen to send customer documents, but the gateway no longer has it",
            DocumentsSessionCondition.NotReady when IsStatus(snapshot, "qr_ready") =>
                $"WhatsApp session '{name}' is logged out and waiting for its QR code to be scanned (status qr_ready)",
            DocumentsSessionCondition.NotReady =>
                $"WhatsApp session '{name}' is '{snapshot.Status}', not ready",
            DocumentsSessionCondition.NoneReady when name is not null && IsStatus(snapshot, "qr_ready") =>
                $"No WhatsApp session is ready to send customer documents: '{name}' is logged out and waiting for its QR code to be scanned (status qr_ready)",
            DocumentsSessionCondition.NoneReady when name is not null =>
                $"No WhatsApp session is ready to send customer documents: '{name}' is '{snapshot.Status}'",
            DocumentsSessionCondition.NoneReady =>
                "No WhatsApp session is ready to send customer documents, and the gateway has none to offer",
            DocumentsSessionCondition.SeveralReady =>
                "Several WhatsApp sessions are ready and none is chosen to send customer documents",
            _ => $"WhatsApp session '{name}' is '{snapshot.Status}'"
        };
    }

    /// <summary>What a person should do about it.</summary>
    public static string Fix(DocumentsSessionSnapshot snapshot) => snapshot.Condition switch
    {
        DocumentsSessionCondition.Unreachable =>
            "Check that OpenWA is running on its host: the ShopInventory-OpenWA scheduled task, and "
            + "http://127.0.0.1:2785/api/health from that host. See \"When it breaks\" in "
            + "docs/operations/whatsapp-production.md.",
        DocumentsSessionCondition.NotReady when IsStatus(snapshot, "missing") =>
            "Choose the number that sends documents under Send documents from on WhatsApp Deliveries.",
        DocumentsSessionCondition.SeveralReady =>
            "Choose the number that sends documents under Send documents from on WhatsApp Deliveries.",
        DocumentsSessionCondition.NoneReady when snapshot.DisplayName is null =>
            "Pair the business number on the WhatsApp Inbox: New, then Create + start, then scan the QR code.",
        _ when IsStatus(snapshot, "qr_ready") =>
            "On the WhatsApp Inbox, select the session and scan its QR code with the business phone "
            + "(WhatsApp, Linked devices, Link a device).",
        _ =>
            "On the WhatsApp Inbox, select the session and start it again. If it then shows a QR code, "
            + "scan it with the business phone (WhatsApp, Linked devices, Link a device)."
    };

    /// <summary>A length of time the way a person says it: 12 min, 3 h 5 min, 12 d 13 h.</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        if (span.TotalDays >= 1)
        {
            return $"{(int)span.TotalDays} d {span.Hours} h";
        }

        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours} h {span.Minutes} min"
            : $"{(int)span.TotalMinutes} min";
    }

    private static bool IsStatus(DocumentsSessionSnapshot snapshot, string status) =>
        string.Equals(snapshot.Status, status, StringComparison.OrdinalIgnoreCase);
}
