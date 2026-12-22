namespace ShopInventory.Web.Features.Approvals;

/// <summary>One row of the inbox, whatever it is a request for.</summary>
/// <remarks>
/// <see cref="Key"/> is the source's own identifier and means nothing outside it. <see cref="RaisedOn"/> is
/// Central Africa Time; SAP gives a day without a time, which <see cref="RaisedTimeKnown"/> says.
/// </remarks>
public sealed record ApprovalItem
{
    public required ApprovalSourceKind Source { get; init; }
    public required ApprovalCategory Category { get; init; }
    public required string Key { get; init; }

    /// <summary>What it is, as a person says it: "Credit note", "Transfer".</summary>
    public required string Kind { get; init; }

    /// <summary>The number or name it is known by where it came from.</summary>
    public required string Reference { get; init; }

    public required string Name { get; init; }

    /// <summary>The amount or quantity at stake, formatted; empty when the request has none.</summary>
    public string Figure { get; init; } = string.Empty;

    public string? Reason { get; init; }
    public string? RaisedBy { get; init; }
    public DateTime? RaisedOn { get; init; }
    public bool RaisedTimeKnown { get; init; }

    /// <summary>The source already knows of something to look at before deciding.</summary>
    public bool CheckFirst { get; init; }

    public string Id => $"{Source}:{Key}";

    /// <summary>Whole days since it was raised, or null when its source gave no date.</summary>
    public int? DaysWaiting(DateTime today) =>
        RaisedOn is DateTime raised ? Math.Max(0, (today.Date - raised.Date).Days) : null;
}
