namespace ShopInventory.Web.Features.Approvals;

/// <summary>Everything the details pane shows about one request, and what the caller may do with it.</summary>
public sealed record ApprovalDetail
{
    public string? Reason { get; init; }
    public IReadOnlyList<ApprovalWarning> Warnings { get; init; } = [];
    public IReadOnlyList<ApprovalFact> Facts { get; init; } = [];
    public IReadOnlyList<ApprovalLine> Lines { get; init; } = [];

    /// <summary>The headings of the lines table's first two columns.</summary>
    public (string Item, string Quantity) FirstColumns { get; init; } = ("Item", "Quantity");

    /// <summary>The heading of the lines table's last column; null when the lines have no third figure.</summary>
    public string? LastColumn { get; init; }

    public IReadOnlyList<ApprovalStep> Path { get; init; } = [];

    public bool CanApprove { get; init; }
    public bool CanTurnDown { get; init; }
    public bool CanAdd { get; init; }

    /// <summary>Why an action the caller would expect is missing.</summary>
    public string? BlockedNote { get; init; }

    public string ApproveLabel { get; init; } = "Approve";

    /// <summary>What approving does beyond recording the approval; said beside the buttons.</summary>
    public string? ApproveNote { get; init; }

    /// <summary>Approving does something that cannot be taken back, so the page asks once more.</summary>
    public bool ConfirmApprove { get; init; }

    public string? AddLabel { get; init; }
    public string? AddNote { get; init; }

    /// <summary>
    /// What the decision must be made against: the SAP request code, the approval stage or the cash-up's
    /// revision that this detail describes. Sent back with the decision so it lands on what was read.
    /// </summary>
    public string? Token { get; init; }
}
