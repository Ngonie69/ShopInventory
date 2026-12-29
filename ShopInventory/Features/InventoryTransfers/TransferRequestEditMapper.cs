using System.Globalization;
using System.Text.Json;
using ShopInventory.DTOs;
using ShopInventory.Models;
using ShopInventory.Models.Entities;

namespace ShopInventory.Features.InventoryTransfers;

/// <summary>
/// Converts between an SAP transfer request's lines, the held-edit payload and the DTOs.
/// </summary>
public static class TransferRequestEditMapper
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    public static string Serialize(IEnumerable<TransferRequestEditLineDto> lines)
        => JsonSerializer.Serialize(lines, PayloadOptions);

    public static List<TransferRequestEditLineDto> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<TransferRequestEditLineDto>>(json, PayloadOptions) ?? [];
        }
        catch (JsonException)
        {
            // A held edit whose payload cannot be read must not be applied; the caller checks
            // for an empty list and refuses rather than writing a partial document to SAP.
            return [];
        }
    }

    public static List<TransferRequestEditLineDto> FromDocument(InventoryTransferRequest document)
        => (document.StockTransferLines ?? [])
            .Select(line => new TransferRequestEditLineDto
            {
                LineNum = line.LineNum,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                Quantity = line.Quantity,
                UoMCode = line.UoMCode
            })
            .ToList();

    /// <summary>
    /// Applies the requested quantities to the document's lines, dropping any line the edit
    /// leaves out and appending the lines it adds. Returns an error when the edit does not describe
    /// a change SAP could accept.
    /// </summary>
    public static (List<TransferRequestEditLineDto>? Lines, string? Error) BuildProposedLines(
        InventoryTransferRequest document,
        IReadOnlyList<EditTransferRequestLineDto> requestedLines)
    {
        var existing = FromDocument(document);
        if (existing.Count == 0)
            return (null, "The transfer request has no lines to change.");

        if (requestedLines.Count == 0)
            return (null, "At least one line must be kept.");

        var duplicates = requestedLines
            .Where(line => line.LineNum.HasValue)
            .GroupBy(line => line.LineNum!.Value)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        if (duplicates.Count > 0)
            return (null, $"Line {string.Join(", ", duplicates)} appears more than once.");

        var proposed = new List<TransferRequestEditLineDto>();
        foreach (var requested in requestedLines.Where(line => line.LineNum.HasValue))
        {
            var line = existing.FirstOrDefault(item => item.LineNum == requested.LineNum);
            if (line is null)
                return (null, $"Line {requested.LineNum} is not on transfer request {document.DocEntry}.");

            if (requested.Quantity <= 0)
                return (null, $"Line {requested.LineNum} must keep a quantity greater than zero. Remove the line instead.");

            proposed.Add(new TransferRequestEditLineDto
            {
                LineNum = line.LineNum,
                ItemCode = line.ItemCode,
                ItemDescription = line.ItemDescription,
                Quantity = requested.Quantity,
                UoMCode = line.UoMCode
            });
        }
        proposed = proposed.OrderBy(line => line.LineNum).ToList();

        // A new line for an item the request keeps would post as two lines of one item; the kept
        // line's quantity is the place to ask for more.
        foreach (var requested in requestedLines.Where(line => !line.LineNum.HasValue))
        {
            var itemCode = requested.ItemCode?.Trim();
            if (string.IsNullOrEmpty(itemCode))
                return (null, "A line being added must name its item.");

            if (requested.Quantity <= 0)
                return (null, $"{itemCode} needs a quantity greater than zero.");

            var already = proposed.FirstOrDefault(line =>
                string.Equals(line.ItemCode?.Trim(), itemCode, StringComparison.OrdinalIgnoreCase));
            if (already is not null)
            {
                return (null, already.LineNum is { } lineNum
                    ? $"{itemCode} is already on line {lineNum}. Change that line's quantity instead."
                    : $"{itemCode} is being added more than once.");
            }

            proposed.Add(new TransferRequestEditLineDto
            {
                LineNum = null,
                ItemCode = itemCode,
                Quantity = requested.Quantity
            });
        }

        return (proposed, null);
    }

    /// <summary>
    /// A warehouse reassignment on a transfer request. Each side is <c>null</c> when the edit
    /// leaves that end of the transfer as the document already has it.
    /// </summary>
    public readonly record struct WarehouseChange(string? FromWarehouse, string? ToWarehouse)
    {
        public bool ChangesAnything => FromWarehouse is not null || ToWarehouse is not null;

        /// <summary>Every warehouse the edit names, for scope checking.</summary>
        public IEnumerable<string> NamedWarehouses
        {
            get
            {
                if (FromWarehouse is not null) yield return FromWarehouse;
                if (ToWarehouse is not null) yield return ToWarehouse;
            }
        }
    }

    /// <summary>
    /// Works out which warehouses the edit actually moves. A blank value, or one the request
    /// already carries, is not a change — only a different code is.
    /// </summary>
    public static (WarehouseChange Change, string? Error) BuildWarehouseChange(
        InventoryTransferRequest document,
        string? requestedFromWarehouse,
        string? requestedToWarehouse)
    {
        var from = ResolveChange(document.FromWarehouse, requestedFromWarehouse);
        var to = ResolveChange(document.ToWarehouse, requestedToWarehouse);

        // Compare what the request would end up with, not just what was sent: moving the source
        // onto the existing destination is as invalid as sending the same code for both.
        var effectiveFrom = from ?? document.FromWarehouse?.Trim();
        var effectiveTo = to ?? document.ToWarehouse?.Trim();
        if (!string.IsNullOrWhiteSpace(effectiveFrom) &&
            string.Equals(effectiveFrom, effectiveTo, StringComparison.OrdinalIgnoreCase))
        {
            return (default, $"A transfer request cannot move stock from {effectiveFrom} to itself.");
        }

        return (new WarehouseChange(from, to), null);
    }

    private static string? ResolveChange(string? current, string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;

        var trimmed = requested.Trim();
        return string.Equals(trimmed, current?.Trim(), StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    /// <summary>
    /// A change to a request's due date or comments. Each is <c>null</c> when the edit leaves it as the
    /// document has it; an empty <see cref="CommentText"/> clears the comments.
    /// </summary>
    public readonly record struct HeaderChange(DateOnly? DueDate, string? CommentText)
    {
        public bool ChangesAnything => DueDate is not null || CommentText is not null;

        /// <summary>
        /// The comments to write to SAP: the new text beside the requester details
        /// <paramref name="document"/> carries now, or <c>null</c> to leave them.
        /// </summary>
        public string? CommentsFor(InventoryTransferRequest document) =>
            CommentText is null ? null : TransferRequestComments.WithText(document.Comments, CommentText);
    }

    /// <summary>
    /// Works out whether the edit changes the due date or the comments. A value the request already
    /// carries is not a change, and neither is one that was not sent.
    /// </summary>
    public static (HeaderChange Change, string? Error) BuildHeaderChange(
        InventoryTransferRequest document,
        string? requestedDueDate,
        string? requestedComments)
    {
        DateOnly? dueDate = null;
        if (!string.IsNullOrWhiteSpace(requestedDueDate))
        {
            // Exactly this form: a looser read takes 01/02/2027 as 2 January without saying so.
            if (!DateOnly.TryParseExact(requestedDueDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var requested))
                return (default, "The due date could not be read. Send it as yyyy-MM-dd.");

            if (requested != ParseSapDate(document.DueDate))
            {
                if (ParseSapDate(document.DocDate) is { } raised && requested < raised)
                {
                    return (default,
                        $"The due date cannot be before {FormatDate(raised)}, the day the request was raised.");
                }

                dueDate = requested;
            }
        }

        string? commentText = null;
        if (requestedComments is not null)
        {
            var requested = requestedComments.Trim();
            if (requested != TransferRequestComments.TextOf(document.Comments))
            {
                if (TransferRequestComments.WhyNotAllowed(document.Comments, requested) is { } notAllowed)
                    return (default, notAllowed);

                commentText = requested;
            }
        }

        return (new HeaderChange(dueDate, commentText), null);
    }

    public static string FormatDate(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>A date as SAP answers with it: a plain date, or one with a time on the end.</summary>
    private static DateOnly? ParseSapDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? DateOnly.FromDateTime(timestamp.DateTime)
            : null;

    /// <summary>True when the proposal leaves every line exactly as it already is.</summary>
    public static bool IsNoOp(
        IReadOnlyList<TransferRequestEditLineDto> original,
        IReadOnlyList<TransferRequestEditLineDto> proposed)
        => original.Count == proposed.Count &&
           original.All(line => proposed.Any(item => item.LineNum == line.LineNum && item.Quantity == line.Quantity));

    /// <summary>
    /// The lines to write. A new line is given the warehouses the request will have once the change
    /// is applied, since it has no warehouses of its own to keep.
    /// </summary>
    public static IReadOnlyList<TransferRequestLineChange> ToSapLines(
        IEnumerable<TransferRequestEditLineDto> lines,
        string? fromWarehouse,
        string? toWarehouse)
        => lines
            .Select(line => line.LineNum is { } lineNum
                ? new TransferRequestLineChange(lineNum, line.ItemCode, line.Quantity)
                : new TransferRequestLineChange(null, line.ItemCode, line.Quantity, fromWarehouse, toWarehouse))
            .ToList();

    public static PendingTransferRequestEditDto ToDto(PendingTransferRequestEditEntity edit) => new()
    {
        Id = edit.Id,
        RequestDocEntry = edit.RequestDocEntry,
        RequestDocNum = edit.RequestDocNum,
        FromWarehouse = edit.FromWarehouse,
        ToWarehouse = edit.ToWarehouse,
        ProposedFromWarehouse = edit.ProposedFromWarehouse,
        ProposedToWarehouse = edit.ProposedToWarehouse,
        ProposedDueDate = edit.ProposedDueDate,
        ProposedComments = edit.ProposedComments,
        Status = edit.Status,
        CreatedByName = edit.CreatedByName,
        CreatedByRole = edit.CreatedByRole,
        CreatedByUserId = edit.CreatedByUserId,
        CreatedAtUtc = edit.CreatedAtUtc,
        DecidedAtUtc = edit.DecidedAtUtc,
        AppliedAtUtc = edit.AppliedAtUtc,
        Reason = edit.Reason,
        LastError = edit.LastError,
        ApprovalRequestId = edit.ApprovalRequestId,
        OriginalLines = Deserialize(edit.OriginalLinesJson),
        ProposedLines = Deserialize(edit.ProposedLinesJson)
    };
}
