using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShopInventory.DTOs;
using ShopInventory.Models.Entities;
using ShopInventory.Services;

namespace ShopInventory.Features.InventoryTransfers;

/// <summary>
/// Converts between the held transfer payload and the DTOs the API exposes.
/// </summary>
public static class PendingInventoryTransferMapper
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    public static string SerializePayload(CreateInventoryTransferRequest request)
        => JsonSerializer.Serialize(request, PayloadOptions);

    /// <summary>
    /// Rehydrates the original transfer payload. Throws <see cref="InvalidOperationException"/>
    /// if the stored JSON cannot be read, which would otherwise post an empty transfer.
    /// </summary>
    public static CreateInventoryTransferRequest DeserializePayload(PendingInventoryTransferEntity pending)
    {
        CreateInventoryTransferRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<CreateInventoryTransferRequest>(pending.PayloadJson, PayloadOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"The stored payload for pending transfer {pending.Id} could not be read: {exception.Message}", exception);
        }

        if (payload?.Lines is null || payload.Lines.Count == 0)
            throw new InvalidOperationException($"The stored payload for pending transfer {pending.Id} has no transfer lines.");

        return payload;
    }

    /// <summary>
    /// Identifies the payload a held transfer carries now. Two transfers with the same lines and header
    /// share one; any line change gives a new one.
    /// </summary>
    public static string LinesVersion(PendingInventoryTransferEntity pending)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pending.PayloadJson)))[..16];

    /// <summary>
    /// Whether <paramref name="version"/> is the payload the transfer carries now. A caller that sent
    /// none is taken to mean whatever is there.
    /// </summary>
    public static bool IsLinesVersion(PendingInventoryTransferEntity pending, string? version)
        => string.IsNullOrWhiteSpace(version) ||
           string.Equals(version.Trim(), LinesVersion(pending), StringComparison.OrdinalIgnoreCase);

    /// <summary>A copy of the payload carrying only <paramref name="lines"/>; every header field is kept.</summary>
    public static CreateInventoryTransferRequest WithLines(
        CreateInventoryTransferRequest payload,
        List<CreateInventoryTransferLineRequest> lines) => new()
    {
        FromWarehouse = payload.FromWarehouse,
        ToWarehouse = payload.ToWarehouse,
        ClientRequestId = payload.ClientRequestId,
        DocDate = payload.DocDate,
        DueDate = payload.DueDate,
        Comments = payload.Comments,
        Lines = lines
    };

    public static PendingInventoryTransferDto ToDto(PendingInventoryTransferEntity pending, bool includeLines = true)
    {
        var dto = new PendingInventoryTransferDto
        {
            Id = pending.Id,
            DraftNumber = pending.DraftNumber,
            FromWarehouse = pending.FromWarehouse,
            ToWarehouse = pending.ToWarehouse,
            Status = pending.Status,
            CreatedByName = pending.CreatedByName,
            CreatedByRole = pending.CreatedByRole,
            CreatedByUserId = pending.CreatedByUserId,
            CreatedAtUtc = pending.CreatedAtUtc,
            DecidedAtUtc = pending.DecidedAtUtc,
            LineCount = pending.LineCount,
            TotalQuantity = pending.TotalQuantity,
            Comments = pending.Comments,
            DocDate = pending.DocDate,
            DueDate = pending.DueDate,
            SapDocEntry = pending.SapDocEntry,
            SapDocNum = pending.SapDocNum,
            PostedAtUtc = pending.PostedAtUtc,
            LastAttemptedAtUtc = pending.LastAttemptedAtUtc,
            LastError = pending.LastError,
            ApprovalRequestId = pending.ApprovalRequestId,
            TransferType = TransferTypes.IsFactory(pending.TransferType) ? TransferTypes.Factory : TransferTypes.Depot,
            SapDraftDocEntry = pending.SapDraftDocEntry,
            SapDraftDocNum = pending.SapDraftDocNum,
            SapApprovalState = pending.SapApprovalState,
            SapApprovalTemplates = pending.SapApprovalTemplates,
            SapCheckedAtUtc = pending.SapCheckedAtUtc,
            LinesVersion = LinesVersion(pending),
            FromWarehouses = [pending.FromWarehouse],
            ToWarehouses = [pending.ToWarehouse]
        };

        CreateInventoryTransferRequest payload;
        try
        {
            payload = DeserializePayload(pending);
        }
        catch (InvalidOperationException)
        {
            // A summary without lines is still useful; the post itself will surface the problem.
            return dto;
        }

        // Like the item codes, these come off the payload already in hand, so the list endpoint can
        // show a several-warehouse route without its lines.
        dto.FromWarehouses = DistinctCodes(payload.Lines!.Select(line => line.FromWarehouseCode), pending.FromWarehouse);
        dto.ToWarehouses = DistinctCodes(payload.Lines!.Select(line => line.ToWarehouseCode), pending.ToWarehouse);

        // Codes travel even when the lines do not: they are what a caller filters a list by,
        // and the payload has already been read to get here.
        dto.ItemCodes = payload.Lines!
            .Select(line => line.ItemCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!includeLines)
            return dto;

        dto.Lines = payload.Lines!
            .Select((line, index) => new PendingInventoryTransferLineDto
            {
                LineNum = index,
                ItemCode = line.ItemCode,
                Quantity = line.Quantity,
                UoMCode = line.UoMCode,
                FromWarehouseCode = line.FromWarehouseCode ?? payload.FromWarehouse,
                ToWarehouseCode = line.ToWarehouseCode ?? payload.ToWarehouse
            })
            .ToList();

        return dto;
    }

    /// <summary>Each line's code, or the header's for a line that names none, without repeats and in line order.</summary>
    private static List<string> DistinctCodes(IEnumerable<string?> lineCodes, string headerCode)
        => lineCodes
            .Select(code => string.IsNullOrWhiteSpace(code) ? headerCode : code.Trim())
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
